using System.Text;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Onboarding;

/// <summary>Stored onboarding request states (M6.3, issue #56).</summary>
public enum RequestState
{
    Pending,
    Approved,
    Rejected,
    Expired
}

/// <summary>Outcome of a /request-access attempt.</summary>
public enum RequestStatus
{
    Pending,
    AlreadyPending,
    OnCooldown,
    ReviewUnavailable,
    RateLimited
}

/// <summary>Outcome of an Approve/Reject decision.</summary>
public enum DecideStatus
{
    Approved,
    Rejected,
    NotAuthorized,
    AlreadyDecided,
    NotFound,
    Failed
}

/// <summary>Result record for <see cref="OnboardingService.RequestAsync"/>.</summary>
public sealed record RequestOutcome(
    RequestStatus Status,
    DateTimeOffset? CooldownUntil = null,
    TimeSpan? RetryAfter = null);

/// <summary>Result record for <see cref="OnboardingService.DecideAsync"/>.</summary>
public sealed record DecideOutcome(
    DecideStatus Status, string? Username = null);

/// <summary>One persisted onboarding request.</summary>
public sealed record OnboardingRequest(
    Guid RequestId,
    string DiscordId,
    string DiscordUsername,
    string? GuildId,
    RequestState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    string? Reason,
    DateTimeOffset? CooldownUntil);

/// <summary>Result of delivering the review message to the owners.</summary>
/// <param name="Delivered">True when at least one review message landed.</param>
/// <param name="UsedFallback">True when the configured channel was used
/// instead of (or after) owner DMs.</param>
/// <param name="MessageIds">Discord message ids that carry the buttons —
/// the routing key back to the request.</param>
public sealed record ReviewDelivery(
    bool Delivered, bool UsedFallback, IReadOnlyList<string> MessageIds);

/// <summary>
/// Discord-side delivery seam for onboarding (M6.3, #56): keeps all
/// Discord I/O out of the state machine so the matrix runs offline.
/// </summary>
public interface IOnboardingDelivery
{
    /// <summary>Sends the review embed with Approve/Reject buttons.</summary>
    Task<ReviewDelivery> SendReviewAsync(
        OnboardingRequest request, string? guildId, CancellationToken ct);

    /// <summary>DMs the requester (decision notices, expiry). False when
    /// the DM could not be delivered.</summary>
    Task<bool> NotifyRequesterAsync(
        string discordId, string message, CancellationToken ct);
}

/// <summary>
/// Discord-native onboarding (M6.3, issue #56): a persisted state machine
/// (Pending → Approved | Rejected → cooldown → re-request), owner-role
/// spoof-guarded button decisions with idempotent takes, auto-expiry,
/// collision-suffixed user creation with direct M6.1 binding and M6.2
/// password setup, and an audit row for every transition.
///
/// Delivery goes to the configured owner roles by DM with a channel
/// fallback; a total delivery failure rolls the request back so the user
/// can retry (documented deviation from leaving a stuck Pending row).
/// </summary>
public sealed class OnboardingService
{
    private readonly DiscoJellyDatabase _db;
    private readonly IUserManager _users;
    private readonly ILinkStore _links;
    private readonly IRoleSyncService _roles;
    private readonly PasswordTicketService _passwords;
    private readonly AuditLog _audit;
    private readonly IPluginConfigProvider _config;
    private readonly IOnboardingDelivery _delivery;
    private readonly TimeProvider _clock;
    private readonly RateLimiting.OperationRateLimiter _limiter;
    private readonly ILogger<OnboardingService> _logger;

    /// <summary>Initializes a new instance of the <see cref="OnboardingService"/> class.</summary>
    public OnboardingService(
        DiscoJellyDatabase db,
        IUserManager users,
        ILinkStore links,
        IRoleSyncService roles,
        PasswordTicketService passwords,
        AuditLog audit,
        IPluginConfigProvider config,
        IOnboardingDelivery delivery,
        TimeProvider? clock = null,
        ILogger<OnboardingService>? logger = null,
        RateLimiting.OperationRateLimiter? limiter = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(passwords);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(delivery);
        _db = db;
        _users = users;
        _links = links;
        _roles = roles;
        _passwords = passwords;
        _audit = audit;
        _config = config;
        _delivery = delivery;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<OnboardingService>.Instance;
        _limiter = limiter ?? new RateLimiting.OperationRateLimiter(config, clock);
    }

    /// <summary>
    /// Starts (or re-requests) onboarding for a Discord user. One pending
    /// request per user; a rejection starts the configured cooldown.
    /// </summary>
    public async Task<RequestOutcome> RequestAsync(
        string discordId,
        string discordUsername,
        string? guildId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        var now = _clock.GetUtcNow();

        // M6.5: 5 requests / h per Discord user (belt and braces behind
        // the duplicate-pending and rejection-cooldown checks).
        var (allowed, retryAfter) = _limiter.TryAcquire(
            "onboarding_request", discordId);
        if (!allowed)
        {
            return new RequestOutcome(RequestStatus.RateLimited, null, retryAfter);
        }

        await ExpireStaleAsync(now, cancellationToken).ConfigureAwait(false);

        var existing = await FindByDiscordAsync(discordId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is { State: RequestState.Pending })
        {
            return new RequestOutcome(RequestStatus.AlreadyPending);
        }

        if (existing is { State: RequestState.Rejected, CooldownUntil: { } until }
            && now < until)
        {
            return new RequestOutcome(RequestStatus.OnCooldown, until);
        }

        var request = new OnboardingRequest(
            Guid.NewGuid(), discordId,
            string.IsNullOrWhiteSpace(discordUsername) ? "unknown" : discordUsername,
            guildId,
            RequestState.Pending, now, null, null, null, null);
        await InsertAsync(request, cancellationToken).ConfigureAwait(false);

        var delivery = await _delivery.SendReviewAsync(request, guildId, cancellationToken)
            .ConfigureAwait(false);
        if (!delivery.Delivered)
        {
            // Roll back so the user can retry once reviewers are reachable.
            await DeleteAsync(request.RequestId, cancellationToken).ConfigureAwait(false);
            _logger.LogWarning(
                "Onboarding request {RequestId} could not reach any reviewer; rolled back.",
                request.RequestId);
            return new RequestOutcome(RequestStatus.ReviewUnavailable);
        }

        foreach (var messageId in delivery.MessageIds)
        {
            await RecordReviewMessageAsync(
                messageId, request.RequestId, cancellationToken).ConfigureAwait(false);
        }

        await _audit.RecordAsync(
            "onboarding_requested", "discord:" + discordId, discordId,
            new Dictionary<string, object?>
            {
                ["username"] = request.DiscordUsername,
                ["request_id"] = request.RequestId
            }, cancellationToken).ConfigureAwait(false);

        return new RequestOutcome(RequestStatus.Pending);
    }

    /// <summary>
    /// Approves or rejects a pending request. The caller supplies the
    /// approver's Discord role ids; the owner-role check runs here so a
    /// spoofed button click can never slip past (fail closed when no owner
    /// roles are configured). The Pending→decided take is atomic, making
    /// double clicks idempotent.
    /// </summary>
    public async Task<DecideOutcome> DecideAsync(
        Guid requestId,
        string approverDiscordId,
        IReadOnlyList<string>? approverRoleIds,
        bool approve,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var owners = _config.Current.OnboardingOwnerRoleIds;
        var authorized = owners.Count > 0
                         && approverRoleIds is not null
                         && approverRoleIds.Any(r => owners.Contains(r));
        if (!authorized)
        {
            _logger.LogWarning(
                "Onboarding decision by {Approver} refused: not in OnboardingOwnerRoleIds.",
                approverDiscordId);
            return new DecideOutcome(DecideStatus.NotAuthorized);
        }

        var now = _clock.GetUtcNow();
        var cooldownUntil = approve
            ? (DateTimeOffset?)null
            : now.AddHours(_config.Current.OnboardingCooldownHours);

        var taken = await TakeAsync(
            requestId, approve ? RequestState.Approved : RequestState.Rejected,
            now, approverDiscordId, reason, cooldownUntil, cancellationToken)
            .ConfigureAwait(false);
        if (taken is null)
        {
            var row = await FindByIdAsync(requestId, cancellationToken)
                .ConfigureAwait(false);
            return new DecideOutcome(
                row is null ? DecideStatus.NotFound : DecideStatus.AlreadyDecided);
        }

        if (!approve)
        {
            var cooldownNote = _config.Current.OnboardingCooldownHours > 0
                ? $" You can request again in {_config.Current.OnboardingCooldownHours} hours."
                : string.Empty;
            await SafeNotifyAsync(
                taken.DiscordId,
                "Your onboarding request was rejected." +
                (string.IsNullOrWhiteSpace(reason) ? string.Empty : $" Reason: {reason}") +
                cooldownNote,
                cancellationToken).ConfigureAwait(false);

            await _audit.RecordAsync(
                "onboarding_rejected", "discord:" + approverDiscordId, taken.DiscordId,
                new Dictionary<string, object?>
                {
                    ["reason"] = reason,
                    ["request_id"] = taken.RequestId,
                    ["cooldown_until"] = cooldownUntil
                }, cancellationToken).ConfigureAwait(false);

            return new DecideOutcome(DecideStatus.Rejected);
        }

        try
        {
            return await ApproveAsync(taken, approverDiscordId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The claim already happened: put the request back so a human
            // can retry instead of stranding it in Approved-without-user.
            _logger.LogError(
                ex, "Onboarding approval for {RequestId} failed; reverting to Pending.",
                requestId);
            await RevertToPendingAsync(requestId, cancellationToken)
                .ConfigureAwait(false);
            return new DecideOutcome(DecideStatus.Failed);
        }
    }

    /// <summary>Loads a request by id (the command layer needs its guild
    /// to resolve a DM clicker's roles).</summary>
    public Task<OnboardingRequest?> GetRequestAsync(
        Guid requestId, CancellationToken cancellationToken = default)
        => FindByIdAsync(requestId, cancellationToken);

    /// <summary>
    /// Resolves a review message id (from a button click) back to its
    /// request. Buttons use fixed custom ids, so the message is the key.
    /// </summary>
    public async Task<Guid?> GetRequestIdByMessageIdAsync(
        string messageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(messageId))
        {
            return null;
        }

        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT request_id FROM onboarding_review_messages WHERE message_id = $m;";
        command.Parameters.AddWithValue("$m", messageId);
        var result = await command.ExecuteScalarAsync(cancellationToken)
            .ConfigureAwait(false);
        return result is string raw && Guid.TryParse(raw, out var id) ? id : null;
    }

    // --- internals --------------------------------------------------------

    private async Task<DecideOutcome> ApproveAsync(
        OnboardingRequest request,
        string approverDiscordId,
        CancellationToken cancellationToken)
    {
        var cfg = _config.Current;

        // Username from Discord with a collision suffix.
        var baseName = Sanitize(request.DiscordUsername);
        var name = baseName;
        for (var i = 2; i <= 50 && _users.GetUserByName(name) is not null; i++)
        {
            name = $"{baseName}_{i}";
        }

        if (_users.GetUserByName(name) is not null)
        {
            name = $"{baseName}_{Guid.NewGuid().ToString("N")[..8]}";
        }

        var user = await _users.CreateUserAsync(name).ConfigureAwait(false);

        // Non-admin, always: onboarding never inherits elevation.
        user.SetPermission(PermissionKind.IsAdministrator, false);

        // Direct M6.1 bind — no code round trip.
        await _links.LinkAsync(
            user.Id, request.DiscordId, request.DiscordUsername,
            user.AuthenticationProviderId, cancellationToken).ConfigureAwait(false);

        // M2.6 mapping from the requester's real Discord roles.
        await _roles.SyncAsync(user, request.DiscordId, null, cancellationToken)
            .ConfigureAwait(false);

        // Belt and braces: a mapped admin role must not survive onboarding.
        if (user.HasPermission(PermissionKind.IsAdministrator))
        {
            user.SetPermission(PermissionKind.IsAdministrator, false);
        }

        // Config-default libraries when the mapping granted none.
        if (cfg.DefaultLibraryIds.Count > 0
            && !user.HasPermission(PermissionKind.EnableAllFolders)
            && user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders).Length == 0)
        {
            RoleSyncService.ApplyLibraries(user, cfg.DefaultLibraryIds);
        }

        await _users.UpdateUserAsync(user).ConfigureAwait(false);

        // M6.2 password setup link, DM'd to the requester.
        var token = await _passwords.IssueAsync(
            user.Id, "discord:" + approverDiscordId, revokeSessions: true,
            cancellationToken).ConfigureAwait(false);
        var path = "/DiscordAuth/PasswordPage?token=" + Uri.EscapeDataString(token);
        var baseUrl = (cfg.PublicBaseUrl ?? string.Empty).TrimEnd('/');
        var url = baseUrl.Length > 0 ? baseUrl + path : path;
        await SafeNotifyAsync(
            request.DiscordId,
            $"✅ Welcome to Jellyfin, **{user.Username}**! Your account is ready.\n" +
            $"Set your password here (valid 30 minutes): {url}\n" +
            "Your other sessions were signed out for safety.",
            cancellationToken).ConfigureAwait(false);

        await _audit.RecordAsync(
            "onboarding_approved", "discord:" + approverDiscordId, user.Id.ToString(),
            new Dictionary<string, object?>
            {
                ["username"] = user.Username,
                ["discord_id"] = request.DiscordId,
                ["request_id"] = request.RequestId
            }, cancellationToken).ConfigureAwait(false);

        return new DecideOutcome(DecideStatus.Approved, user.Username);
    }

    private async Task ExpireStaleAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now.AddHours(-_config.Current.RequestExpiryHours);
        var stale = new List<OnboardingRequest>();
        await using (var connection = _db.Open())
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT request_id, discord_id, discord_username, guild_id, state,
                       created_at, decided_at, decided_by, reason, cooldown_until
                  FROM onboarding_requests
                 WHERE state = 'Pending' AND created_at < $cutoff;
                """;
            command.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stale.Add(ReadRow(reader));
            }
        }

        foreach (var request in stale)
        {
            var expired = await TakeAsync(
                request.RequestId, RequestState.Expired, now, "system",
                "expired", null, cancellationToken).ConfigureAwait(false);
            if (expired is null)
            {
                continue;
            }

            await _audit.RecordAsync(
                "onboarding_expired", "system", request.DiscordId,
                new Dictionary<string, object?>
                {
                    ["request_id"] = request.RequestId,
                    ["username"] = request.DiscordUsername
                }, cancellationToken).ConfigureAwait(false);
            await SafeNotifyAsync(
                request.DiscordId,
                "Your onboarding request expired before it was reviewed. " +
                "Run `/discojelly-request-access` again if you still want in.",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static OnboardingRequest ReadRow(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        Enum.Parse<RequestState>(reader.GetString(4)),
        DateTimeOffset.Parse(reader.GetString(5)),
        reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6)),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9)));

    private const string SelectColumns =
        "request_id, discord_id, discord_username, guild_id, state, created_at, " +
        "decided_at, decided_by, reason, cooldown_until";

    private async Task<OnboardingRequest?> FindByDiscordAsync(
        string discordId, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {SelectColumns} FROM onboarding_requests WHERE discord_id = $d " +
            "ORDER BY created_at DESC LIMIT 1;";
        command.Parameters.AddWithValue("$d", discordId);
        await using var reader = await command.ExecuteReaderAsync(ct)
            .ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadRow(reader)
            : null;
    }

    private async Task<OnboardingRequest?> FindByIdAsync(
        Guid requestId, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {SelectColumns} FROM onboarding_requests WHERE request_id = $r;";
        command.Parameters.AddWithValue("$r", requestId.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct)
            .ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadRow(reader)
            : null;
    }

    private async Task InsertAsync(OnboardingRequest request, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO onboarding_requests
                (request_id, discord_id, discord_username, guild_id, state, created_at)
            VALUES ($r, $d, $u, $g, $s, $t);
            """;
        command.Parameters.AddWithValue("$r", request.RequestId.ToString());
        command.Parameters.AddWithValue("$d", request.DiscordId);
        command.Parameters.AddWithValue("$u", request.DiscordUsername);
        command.Parameters.AddWithValue(
            "$g", (object?)request.GuildId ?? DBNull.Value);
        command.Parameters.AddWithValue("$s", request.State.ToString());
        command.Parameters.AddWithValue("$t", request.CreatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomic Pending→decided transition: returns null when the request
    /// was not Pending (already decided / expired / gone), which is what
    /// makes double clicks idempotent.
    /// </summary>
    private async Task<OnboardingRequest?> TakeAsync(
        Guid requestId,
        RequestState target,
        DateTimeOffset now,
        string actor,
        string? reason,
        DateTimeOffset? cooldownUntil,
        CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE onboarding_requests
               SET state = $target,
                   decided_at = $now,
                   decided_by = $actor,
                   reason = $reason,
                   cooldown_until = $cool
             WHERE request_id = $r AND state = 'Pending'
            RETURNING request_id, discord_id, discord_username, guild_id, state,
                      created_at, decided_at, decided_by, reason, cooldown_until;
            """;
        command.Parameters.AddWithValue("$target", target.ToString());
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$actor", actor);
        command.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$cool", cooldownUntil is { } c ? c.ToString("O") : (object)DBNull.Value);
        command.Parameters.AddWithValue("$r", requestId.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct)
            .ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadRow(reader)
            : null;
    }

    private async Task RevertToPendingAsync(Guid requestId, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE onboarding_requests
               SET state = 'Pending',
                   decided_at = NULL,
                   decided_by = NULL,
                   reason = NULL,
                   cooldown_until = NULL
             WHERE request_id = $r AND state = 'Approved';
            """;
        command.Parameters.AddWithValue("$r", requestId.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task DeleteAsync(Guid requestId, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM onboarding_requests WHERE request_id = $r;";
        command.Parameters.AddWithValue("$r", requestId.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task RecordReviewMessageAsync(
        string messageId, Guid requestId, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO onboarding_review_messages (message_id, request_id)
            VALUES ($m, $r)
            ON CONFLICT(message_id) DO UPDATE SET request_id = excluded.request_id;
            """;
        command.Parameters.AddWithValue("$m", messageId);
        command.Parameters.AddWithValue("$r", requestId.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task SafeNotifyAsync(
        string discordId, string message, CancellationToken ct)
    {
        try
        {
            await _delivery.NotifyRequesterAsync(discordId, message, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Notices are best-effort: a closed DM must never fail a
            // state transition that already committed.
            _logger.LogWarning(
                ex, "Could not DM onboarding notice to {DiscordId}.", discordId);
        }
    }

    private static string Sanitize(string raw)
    {
        var builder = new StringBuilder(Math.Min(raw.Length, 50));
        foreach (var ch in raw)
        {
            if (builder.Length >= 50)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'
                ? ch
                : '_');
        }

        var result = builder.ToString().Trim('.', '_', '-');
        return result.Length > 0 ? result : "user";
    }
}
