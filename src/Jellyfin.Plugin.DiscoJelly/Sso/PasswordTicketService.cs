using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// The ticket presented at the embedded set-password page (M6.2, #55).
/// </summary>
/// <param name="UserId">Jellyfin user the ticket was issued for.</param>
/// <param name="RevokeSessions">Whether applying the password must revoke
/// the user's other sessions/tokens.</param>
public sealed record PasswordTicket(Guid UserId, bool RevokeSessions);

/// <summary>
/// One-time password tickets (M6.2, issue #55): 32 random bytes shown
/// once, stored as SHA-256, valid 30 minutes, consumed with an atomic
/// DELETE..RETURNING so a ticket can never be redeemed twice.
///
/// Failure modes (unknown / expired / locked / already consumed) all
/// surface the SAME message so a caller cannot enumerate valid tickets.
/// Five failed attempts against a live ticket lock it for 15 minutes.
/// </summary>
public sealed class PasswordTicketService
{
    /// <summary>Uniform rejection message for every ticket failure.</summary>
    public const string InvalidTicketMessage =
        "That password link is invalid or expired.";

    // Ticket lifetime is config-driven (PasswordTicketTtlMinutes, M6.7);
    // was a 30-minute const.
    private TimeSpan TicketTtl =>
        TimeSpan.FromMinutes(_config.Current.PasswordTicketTtlMinutes);
    private static readonly TimeSpan LockoutWindow = TimeSpan.FromMinutes(15);
    private const int MaxAttempts = 5;

    private readonly DiscoJellyDatabase _db;
    private readonly IPluginConfigProvider _config;
    private readonly IUserManager _users;
    private readonly ISessionManager _sessions;
    private readonly AuditLog _audit;
    private readonly RateLimiting.OperationRateLimiter _limiter;
    private readonly TimeProvider _clock;
    private readonly ILogger<PasswordTicketService> _logger;

    /// <summary>Initializes a new instance of the <see cref="PasswordTicketService"/> class.</summary>
    public PasswordTicketService(
        DiscoJellyDatabase db,
        IPluginConfigProvider config,
        IUserManager users,
        ISessionManager sessions,
        AuditLog audit,
        TimeProvider? clock = null,
        ILogger<PasswordTicketService>? logger = null,
        RateLimiting.OperationRateLimiter? limiter = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(audit);
        _db = db;
        _config = config;
        _users = users;
        _sessions = sessions;
        _audit = audit;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<PasswordTicketService>.Instance;
        _limiter = limiter ?? new RateLimiting.OperationRateLimiter(config: null, clock);
    }

    /// <summary>
    /// Issues a fresh ticket and returns the plaintext token exactly once —
    /// only its SHA-256 is persisted.
    /// </summary>
    public async Task<string> IssueAsync(
        Guid userId,
        string actor,
        bool revokeSessions,
        CancellationToken cancellationToken = default)
    {
        // M6.5: 5 tickets / h per Jellyfin user.
        var (allowed, retryAfter) = _limiter.TryAcquire(
            "password_issue", userId.ToString());
        if (!allowed)
        {
            throw new InvalidOperationException(
                "Too many password links requested — try again in " +
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)) +
                " second(s).");
        }

        var raw = RandomNumberGenerator.GetBytes(32);
        var token = Base64Url(raw);
        var hash = Sha256Hex(token);
        var now = _clock.GetUtcNow();
        var expires = now.Add(TicketTtl);

        // Sweep this user's expired tickets so the table stays bounded.
        await using (var connection = _db.Open())
        {
            await using var sweep = connection.CreateCommand();
            sweep.CommandText =
                "DELETE FROM password_tickets WHERE user_id = $uid AND expires_at < $now;";
            sweep.Parameters.AddWithValue("$uid", userId.ToString());
            sweep.Parameters.AddWithValue("$now", now.ToString("O"));
            await sweep.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var connection = _db.Open())
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO password_tickets
                    (token_hash, user_id, revoke_sessions, expires_at, attempts, created_at)
                VALUES ($hash, $uid, $revoke, $exp, 0, $now);
                """;
            cmd.Parameters.AddWithValue("$hash", hash);
            cmd.Parameters.AddWithValue("$uid", userId.ToString());
            cmd.Parameters.AddWithValue("$revoke", revokeSessions ? 1 : 0);
            cmd.Parameters.AddWithValue("$exp", expires.ToString("O"));
            cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await _audit.RecordAsync(
            "password_issued", actor, userId.ToString(),
            new Dictionary<string, object?>
            {
                ["revoke_sessions"] = revokeSessions,
                ["expires_at"] = expires
            }, cancellationToken).ConfigureAwait(false);

        _logger.LogDebug(
            "Issued password ticket for user {UserId} (revoke_sessions={Revoke}).",
            userId, revokeSessions);
        return token;
    }

    /// <summary>
    /// Validates a ticket WITHOUT consuming it (used by the page GET so a
    /// refresh does not burn the link). Throws the uniform message for
    /// unknown, expired, or locked tickets.
    /// </summary>
    public async Task<PasswordTicket> PeekAsync(
        string token, CancellationToken cancellationToken = default)
    {
        var row = await FindAsync(token, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException(InvalidTicketMessage);
        EnsureUsable(row);
        return new PasswordTicket(
            Guid.Parse(row.UserId), row.RevokeSessions);
    }

    /// <summary>
    /// Records a failed attempt (e.g. a rejected password) against a live
    /// ticket; the fifth failure locks the ticket for 15 minutes.
    /// Returns true when the ticket just became locked.
    /// </summary>
    public async Task<bool> RecordAttemptAsync(
        string token, CancellationToken cancellationToken = default)
    {
        var hash = Sha256Hex(Normalize(token));
        var now = _clock.GetUtcNow();
        int attempts;
        string expiresRaw;
        string? lockedRaw;
        string uid;

        await using (var connection = _db.Open())
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                UPDATE password_tickets
                   SET attempts = attempts + 1
                 WHERE token_hash = $hash
                RETURNING attempts, expires_at, locked_until, user_id;
                """;
            cmd.Parameters.AddWithValue("$hash", hash);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException(InvalidTicketMessage);
            }

            attempts = reader.GetInt32(0);
            expiresRaw = reader.GetString(1);
            lockedRaw = reader.IsDBNull(2) ? null : reader.GetString(2);
            uid = reader.GetString(3);
        }

        EnsureUsable((uid, bool.Parse("False"), expiresRaw, lockedRaw, 0));

        if (attempts < MaxAttempts)
        {
            return false;
        }

        var lockUntil = now.Add(LockoutWindow);
        await using (var connection = _db.Open())
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "UPDATE password_tickets SET locked_until = $lock WHERE token_hash = $hash;";
            cmd.Parameters.AddWithValue("$lock", lockUntil.ToString("O"));
            cmd.Parameters.AddWithValue("$hash", hash);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _logger.LogWarning(
            "Password ticket for user {UserId} locked after {Attempts} failed attempts.",
            uid, attempts);
        return true;
    }

    /// <summary>
    /// Consumes the ticket atomically and applies the password. The
    /// DELETE..RETURNING guarantees exactly-once even under concurrency:
    /// a lost race surfaces the uniform invalid message.
    /// </summary>
    public async Task SetPasswordAsync(
        string token,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        PasswordTicket ticket;
        await using (var connection = _db.Open())
        {
            await using var check = connection.CreateCommand();
            check.CommandText =
                """
                SELECT user_id, revoke_sessions, expires_at, locked_until
                  FROM password_tickets
                 WHERE token_hash = $hash;
                """;
            check.Parameters.AddWithValue("$hash", Sha256Hex(Normalize(token)));
            await using var reader = await check.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException(InvalidTicketMessage);
            }

            var uid = reader.GetString(0);
            var revoke = reader.GetInt32(1) != 0;
            var expires = reader.GetString(2);
            var locked = reader.IsDBNull(3) ? null : reader.GetString(3);
            EnsureUsable((uid, revoke, expires, locked, 0));
            ticket = new PasswordTicket(Guid.Parse(uid), revoke);
        }

        // Atomic single-use: the second consumer finds no row.
        await using (var connection = _db.Open())
        {
            await using var consume = connection.CreateCommand();
            consume.CommandText =
                """
                DELETE FROM password_tickets
                 WHERE token_hash = $hash
                RETURNING user_id;
                """;
            consume.Parameters.AddWithValue("$hash", Sha256Hex(Normalize(token)));
            await using var reader = await consume.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException(InvalidTicketMessage);
            }
        }

        await _users.ChangePassword(ticket.UserId, newPassword).ConfigureAwait(false);

        if (ticket.RevokeSessions)
        {
            try
            {
                await _sessions.RevokeUserTokens(ticket.UserId, null)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The password IS changed; a revocation failure must not
                // roll that back — log loudly instead.
                _logger.LogWarning(
                    ex, "Could not revoke sessions for user {UserId} after password reset.",
                    ticket.UserId);
            }
        }

        await _audit.RecordAsync(
            "password_reset", "system", ticket.UserId.ToString(),
            new Dictionary<string, object?>
            {
                ["revoke_sessions"] = ticket.RevokeSessions
            }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops every outstanding ticket for a user (account removed,
    /// password changed elsewhere). Returns how many were revoked.
    /// </summary>
    public async Task<int> RevokeAllAsync(
        Guid userId, string actor, CancellationToken cancellationToken = default)
    {
        int revoked;
        await using (var connection = _db.Open())
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM password_tickets WHERE user_id = $uid;";
            cmd.Parameters.AddWithValue("$uid", userId.ToString());
            revoked = await cmd.ExecuteNonQueryAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (revoked > 0)
        {
            await _audit.RecordAsync(
                "password_tickets_revoked", actor, userId.ToString(),
                new Dictionary<string, object?> { ["count"] = revoked },
                cancellationToken).ConfigureAwait(false);
        }

        return revoked;
    }

    // --- helpers ----------------------------------------------------------

    private sealed record Row(
        string UserId, bool RevokeSessions, string ExpiresAt, string? LockedUntil, int Attempts);

    private async Task<Row?> FindAsync(string token, CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT user_id, revoke_sessions, expires_at, locked_until, attempts
              FROM password_tickets
             WHERE token_hash = $hash;
            """;
        cmd.Parameters.AddWithValue("$hash", Sha256Hex(Normalize(token)));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new Row(
            reader.GetString(0),
            reader.GetInt32(1) != 0,
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt32(4));
    }

    private void EnsureUsable(Row row)
    {
        var now = _clock.GetUtcNow();
        if (row.LockedUntil is not null &&
            DateTimeOffset.Parse(row.LockedUntil) > now)
        {
            throw new KeyNotFoundException(InvalidTicketMessage);
        }

        if (DateTimeOffset.Parse(row.ExpiresAt) <= now)
        {
            throw new KeyNotFoundException(InvalidTicketMessage);
        }
    }

    // Overload used by RecordAttempt before the row shape is fully known.
    private void EnsureUsable(
        (string UserId, bool Revoke, string ExpiresAt, string? LockedUntil, int Attempts) row)
        => EnsureUsable(new Row(
            row.UserId, row.Revoke, row.ExpiresAt, row.LockedUntil, row.Attempts));

    private static string Normalize(string token) =>
        (token ?? string.Empty).Trim();

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Base64Url(byte[] raw) =>
        Convert.ToBase64String(raw)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
