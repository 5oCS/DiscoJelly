using System.Security.Cryptography;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Jellyfin.Plugin.DiscoJelly.Authentication;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Jellyfin ↔ Discord account linking (M6.1, issue #54).
/// Replaces the M2 stopgap (Discord <c>/admin-link</c> → dashboard redeem)
/// with the real flow: a Jellyfin user is ISSUED a short-lived one-time
/// code (stored hashed), the Discord user CLAIMS it, and either side can
/// UNLINK — which cascades: presence grant cleared, role grants re-evaluated,
/// audit row written. Every op records an audit row (M6.6/#59).
/// </summary>
public sealed class AccountLinkService
{
    /// <summary>Link-code lifetime (issue #54: 10 minutes).</summary>
    /// <summary>Link-code lifetime, config-driven (LinkCodeTtlMinutes,
    /// M6.7). Was a 10-minute const.</summary>
    public TimeSpan CodeTtl => TimeSpan.FromMinutes(_config.Current.LinkCodeTtlMinutes);

    // Crockford-style alphabet minus ambiguous I, L, O, U, 0, 1.
    private const string CodeAlphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeLength = 8;

    private const string ErrInvalidOrExpired =
        "That link code is invalid or expired.";

    private readonly DiscoJellyDatabase _db;
    private readonly ILinkStore _links;
    private readonly IPresenceLinkStore _presence;
    private readonly IRoleSyncService _roles;
    private readonly IUserManager _users;
    private readonly AuditLog _audit;
    private readonly RateLimiting.OperationRateLimiter _limiter;
    private readonly IPluginConfigProvider _config;
    private readonly TimeProvider _clock;
    private readonly ILogger<AccountLinkService> _logger;

    /// <summary>Initializes a new instance of the <see cref="AccountLinkService"/> class.</summary>
    public AccountLinkService(
        DiscoJellyDatabase db,
        ILinkStore links,
        IPresenceLinkStore presence,
        IRoleSyncService roles,
        IUserManager users,
        AuditLog audit,
        IPluginConfigProvider config,
        TimeProvider? clock = null,
        ILogger<AccountLinkService>? logger = null,
        RateLimiting.OperationRateLimiter? limiter = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(presence);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(config);
        _db = db;
        _links = links;
        _presence = presence;
        _roles = roles;
        _users = users;
        _audit = audit;
        _config = config;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AccountLinkService>.Instance;
        _limiter = limiter ?? new RateLimiting.OperationRateLimiter(config, clock);
    }

    /// <summary>
    /// Issues a one-time link code for <paramref name="jellyfinUserId"/>.
    /// The plaintext code is returned exactly once; only its SHA-256 hash is
    /// stored. Codes expire after <see cref="CodeTtl"/>.
    /// </summary>
    /// <returns>The plaintext code (share with the Discord user).</returns>
    public async Task<string> IssueAsync(
        Guid jellyfinUserId,
        string actor,
        string? issuedTo = null,
        CancellationToken cancellationToken = default)
    {
        var user = _users.GetUserById(jellyfinUserId)
            ?? throw new ArgumentException("Jellyfin user no longer exists.", nameof(jellyfinUserId));

        var existing = await _links.FindByJellyfinUserAsync(jellyfinUserId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            throw new InvalidOperationException(
                "That Jellyfin user is already linked to a Discord account.");
        }

        await PruneExpiredAsync(cancellationToken).ConfigureAwait(false);

        var code = GenerateCode();
        var now = _clock.GetUtcNow();
        await using (var connection = _db.Open())
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO link_codes
                    (token_hash, jellyfin_user_id, issued_to, expires_at, created_at)
                VALUES ($hash, $jid, $to, $exp, $at);
                """;
            command.Parameters.AddWithValue("$hash", Hash(code));
            command.Parameters.AddWithValue("$jid", jellyfinUserId.ToString());
            command.Parameters.AddWithValue("$to", (object?)issuedTo ?? DBNull.Value);
            command.Parameters.AddWithValue("$exp", now.Add(CodeTtl).ToString("O"));
            command.Parameters.AddWithValue("$at", now.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await _audit.RecordAsync(
            "link_code_issued",
            actor,
            jellyfinUserId.ToString(),
            new { username = user.Username, expires_at = now.Add(CodeTtl).ToString("O"), issued_to = issuedTo },
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Link code issued for {User} by {Actor}.",
            user.Username,
            actor);
        return code;
    }

    /// <summary>
    /// Claims a link code on behalf of a Discord identity. The code is
    /// consumed atomically (single-use) before the link is written.
    /// </summary>
    /// <returns>The stored link.</returns>
    /// <exception cref="KeyNotFoundException">Invalid, expired, or used code.</exception>
    /// <exception cref="InvalidOperationException">Uniqueness or state conflict.</exception>
    public async Task<LinkEntry> ClaimAsync(
        string code,
        string discordId,
        string discordUsername,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(discordId);

        // M6.5: 3 claims / 10 min per Discord user (anti-brute-force).
        var (allowed, retryAfter) = _limiter.TryAcquire("link_claim", discordId);
        if (!allowed)
        {
            throw new InvalidOperationException(
                "Too many link attempts — try again in " +
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)) +
                " second(s).");
        }

        var normalized = code.Trim().ToUpperInvariant();
        var hash = Hash(normalized);

        string jellyfinUserIdRaw;
        DateTimeOffset expiresAt;
        await using (var connection = _db.Open())
        {
            await using var select = connection.CreateCommand();
            select.CommandText =
                """
                SELECT jellyfin_user_id, expires_at
                FROM link_codes WHERE token_hash = $hash;
                """;
            select.Parameters.AddWithValue("$hash", hash);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException(ErrInvalidOrExpired);
            }

            jellyfinUserIdRaw = reader.GetString(0);
            expiresAt = DateTimeOffset.Parse(reader.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind);
        }

        // Uniform outcome for unknown/expired/used: never leak which.
        if (expiresAt <= _clock.GetUtcNow())
        {
            await DeleteCodeAsync(hash, cancellationToken).ConfigureAwait(false);
            throw new KeyNotFoundException(ErrInvalidOrExpired);
        }

        var jellyfinUserId = Guid.Parse(jellyfinUserIdRaw);
        var user = _users.GetUserById(jellyfinUserId);
        if (user is null)
        {
            await DeleteCodeAsync(hash, cancellationToken).ConfigureAwait(false);
            throw new KeyNotFoundException(ErrInvalidOrExpired);
        }

        var discordExisting = await _links.FindByDiscordUserAsync(discordId, cancellationToken)
            .ConfigureAwait(false);
        if (discordExisting is not null && discordExisting.JellyfinUserId != jellyfinUserId)
        {
            throw new InvalidOperationException(
                "That Discord account is already linked to a different Jellyfin user.");
        }

        var jellyfinExisting = await _links.FindByJellyfinUserAsync(jellyfinUserId, cancellationToken)
            .ConfigureAwait(false);
        if (jellyfinExisting is not null && jellyfinExisting.DiscordId != discordId)
        {
            throw new InvalidOperationException(
                "That Jellyfin user is already linked to a different Discord account.");
        }

        // Atomic single-use consume: only one claimant can delete the row.
        var consumed = await DeleteCodeAsync(hash, cancellationToken).ConfigureAwait(false);
        if (consumed == 0)
        {
            throw new KeyNotFoundException(ErrInvalidOrExpired);
        }

        return await LinkUserAsync(
                jellyfinUserId,
                user,
                discordId,
                discordUsername,
                "discord:" + discordId,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Admin-side direct link (issue #101): binds an existing Jellyfin user
    /// to a Discord identity with no claim code — same conflict checks,
    /// SSO-only takeover, and audit trail as <see cref="ClaimAsync"/>.
    /// </summary>
    /// <param name="jellyfinUserId">The Jellyfin user to bind.</param>
    /// <param name="discordId">Discord user snowflake (17–20 digits).</param>
    /// <param name="discordUsername">Optional Discord username (cosmetic).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored link entry.</returns>
    /// <exception cref="KeyNotFoundException">Unknown Jellyfin user.</exception>
    /// <exception cref="ArgumentException">Malformed Discord snowflake.</exception>
    /// <exception cref="InvalidOperationException">Either side already linked elsewhere.</exception>
    public async Task<LinkEntry> AdminLinkAsync(
        Guid jellyfinUserId,
        string discordId,
        string? discordUsername,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        if (discordId.Length is < 17 or > 20 ||
            !discordId.All(char.IsDigit))
        {
            throw new ArgumentException(
                "Discord user ID must be a 17–20 digit snowflake.",
                nameof(discordId));
        }

        var user = _users.GetUserById(jellyfinUserId)
            ?? throw new KeyNotFoundException("No such Jellyfin user.");

        var discordExisting = await _links.FindByDiscordUserAsync(discordId, cancellationToken)
            .ConfigureAwait(false);
        if (discordExisting is not null && discordExisting.JellyfinUserId != jellyfinUserId)
        {
            throw new InvalidOperationException(
                "That Discord account is already linked to a different Jellyfin user.");
        }

        var jellyfinExisting = await _links.FindByJellyfinUserAsync(jellyfinUserId, cancellationToken)
            .ConfigureAwait(false);
        if (jellyfinExisting is not null && jellyfinExisting.DiscordId != discordId)
        {
            throw new InvalidOperationException(
                "That Jellyfin user is already linked to a different Discord account.");
        }

        return await LinkUserAsync(
                jellyfinUserId,
                user,
                discordId,
                string.IsNullOrWhiteSpace(discordUsername) ? string.Empty : discordUsername.Trim(),
                "admin",
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Shared tail of every link flow: the store write, SSO-only provider
    /// takeover, and the audit record. Conflict checks belong to the
    /// callers and must run BEFORE a single-use claim code is consumed.
    /// </summary>
    private async Task<LinkEntry> LinkUserAsync(
        Guid jellyfinUserId,
        User user,
        string discordId,
        string discordUsername,
        string actor,
        CancellationToken cancellationToken)
    {
        var entry = await _links.LinkAsync(
            jellyfinUserId,
            discordId,
            discordUsername,
            user.AuthenticationProviderId,
            cancellationToken).ConfigureAwait(false);

        // SSO-only takeover, mirroring the M2 stopgap endpoint (issue #27).
        if (_config.Current.SsoOnlyForLinked &&
            !string.Equals(user.AuthenticationProviderId, DiscoJellyAuthenticationProvider.ProviderId, StringComparison.Ordinal))
        {
            user.AuthenticationProviderId = DiscoJellyAuthenticationProvider.ProviderId;
            await _users.UpdateUserAsync(user).ConfigureAwait(false);
        }

        await _audit.RecordAsync(
            "linked",
            actor,
            jellyfinUserId.ToString(),
            new { discord_username = discordUsername, username = user.Username },
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Linked {User} to Discord {DiscordId}.",
            user.Username,
            discordId);
        return entry;
    }

    /// <summary>
    /// Unlinks a Jellyfin user: removes the link, clears the M3.7 presence
    /// grant, and re-runes role grants as if the user had zero Discord
    /// roles (honouring <c>RevokeOnRoleLoss</c>). Returns whether a link
    /// existed.
    /// </summary>
    /// <summary>Link lookup for command surfaces (self-service flows).</summary>
    public Task<LinkEntry?> FindByDiscordUserAsync(
        string discordId, CancellationToken cancellationToken = default)
        => _links.FindByDiscordUserAsync(discordId, cancellationToken);

    /// <summary>All links (admin surface, issue #101 #2).</summary>
    public Task<IReadOnlyList<LinkEntry>> GetAllAsync(
        CancellationToken cancellationToken = default)
        => _links.GetAllAsync(cancellationToken);

    public async Task<bool> UnlinkAsync(
        Guid jellyfinUserId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var link = await _links.FindByJellyfinUserAsync(jellyfinUserId, cancellationToken)
            .ConfigureAwait(false);
        if (link is null)
        {
            return false;
        }

        try
        {
            await _presence.DeleteAsync(jellyfinUserId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Presence grant clear after unlink failed for {UserId}.",
                jellyfinUserId);
        }

        var user = _users.GetUserById(jellyfinUserId);
        if (user is not null)
        {
            try
            {
                // knownRoles = empty: no Discord round-trip; the reconciler
                // computes grants for "user has no roles" (M6.1 re-sync).
                await _roles.SyncAsync(user, link.DiscordId, Array.Empty<string>(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Role re-sync after unlink failed for {UserId}.",
                    jellyfinUserId);
            }
        }

        await _links.UnlinkAsync(jellyfinUserId, cancellationToken).ConfigureAwait(false);

        await _audit.RecordAsync(
            "unlinked",
            actor,
            jellyfinUserId.ToString(),
            new { discord_id = link.DiscordId, discord_username = link.DiscordUsername },
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Unlinked {UserId} (actor {Actor}).", jellyfinUserId, actor);
        return true;
    }

    private static string GenerateCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(CodeLength);
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++)
        {
            chars[i] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
        }

        return new string(chars);
    }

    private static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code))).ToLowerInvariant();

    private async Task<int> DeleteCodeAsync(string hash, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM link_codes WHERE token_hash = $hash;";
        command.Parameters.AddWithValue("$hash", hash);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task PruneExpiredAsync(CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM link_codes WHERE expires_at <= $now;";
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToString("O"));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
