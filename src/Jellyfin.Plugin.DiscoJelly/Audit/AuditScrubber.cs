using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.DiscoJelly.Audit;

/// <summary>
/// Redaction gate for audit details (issue #59). Every value that reaches
/// <c>audit_log.details</c> passes through here FIRST: secret-shaped
/// strings are replaced wholesale with <c>[redacted]</c>, and any key
/// whose name smells of a credential is redacted regardless of value
/// shape. The regexes are deliberately broad — a false redaction costs
/// nothing, a leaked token costs everything.
/// </summary>
public static partial class AuditScrubber
{
    /// <summary>Replacement written in place of anything suspicious.</summary>
    public const string Redacted = "[redacted]";

    /// <summary>Key names that are redacted on sight (denylist).</summary>
    private static readonly string[] SensitiveKeyMarkers =
    [
        "password", "passwd", "secret", "token", "api_key", "apikey",
        "authorization", "bearer", "credential", "private_key", "privatekey",
        "client_secret", "jwt", "session_key"
    ];

    /// <summary>Value shapes that are always redacted.</summary>
    private static readonly Regex[] SecretValuePatterns =
    [
        // GitHub PATs: ghp_ / gho_ / ghs_ / github_pat_
        GhpPattern(),
        // Authorization headers: Bearer/Basic <token>
        BearerPattern(),
        // config-style assignments: token=..., "password": handled by key
        // denylist, but bare "password: hunter2" prose still matches here
        AssignmentPattern(),
        // JWTs: three base64url segments
        JwtPattern(),
        // Discord tokens: id.timestamp.signature
        DiscordTokenPattern()
    ];

    /// <summary>
    /// Scrubs an arbitrary details object. Round-trips through JSON so
    /// dictionaries, nested objects, arrays and primitives are all walked
    /// identically to what will actually be serialized and stored.
    /// </summary>
    public static JsonNode? Scrub(object? details)
    {
        if (details is null)
        {
            return null;
        }

        var node = details as JsonNode ?? JsonSerializer.SerializeToNode(details);
        return ScrubNode(node);
    }

    /// <summary>Scrubs a JSON string (already serialized details).</summary>
    public static string? ScrubJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        try
        {
            var node = JsonNode.Parse(json);
            return ScrubNode(node)?.ToJsonString() ?? json;
        }
        catch (JsonException)
        {
            // Not JSON (caller stored prose) — scrub it as a plain string
            // so the gate still applies.
            return ScrubRaw(json);
        }
    }

    private static JsonNode? ScrubNode(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (SensitiveKeyMarkers.Any(m =>
                            key.Contains(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        obj[key] = Redacted;
                        continue;
                    }

                    // Only assign when the scrubber produced a NEW node —
                    // re-assigning the same instance throws ("node already
                    // has a parent").
                    var child = ScrubNode(obj[key]);
                    if (!ReferenceEquals(child, obj[key]))
                    {
                        obj[key] = child;
                    }
                }

                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var element = ScrubNode(array[i]);
                    if (!ReferenceEquals(element, array[i]))
                    {
                        array[i] = element;
                    }
                }

                return array;
            case JsonValue jsonValue:
                // Only string values can carry secrets (numbers/bools can
                // never match: no letters, no key context). Scrub the RAW
                // text — never the JSON-escaped form — then rebuild the
                // value so no double-encoding can occur.
                if (jsonValue.TryGetValue<string>(out var text))
                {
                    var scrubbedText = ScrubRaw(text);
                    return scrubbedText == text ? node : JsonValue.Create(scrubbedText);
                }

                return node;
            default:
                return node;
        }
    }

    private static string ScrubRaw(string raw)
    {
        foreach (var pattern in SecretValuePatterns)
        {
            if (pattern.IsMatch(raw))
            {
                return Redacted;
            }
        }

        return raw;
    }

    [GeneratedRegex(@"gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}")]
    private static partial Regex GhpPattern();

    [GeneratedRegex(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9._\-+/=]{20,}")]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?i)\b(token|secret|password|passwd|api[_-]?key|client_secret)\s*[=:]\s*\S{8,}")]
    private static partial Regex AssignmentPattern();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex JwtPattern();

    // Discord: 24-digit id . 6-digit epoch . 27+ url-safe chars
    [GeneratedRegex(@"\b\d{18,20}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{20,}\b")]
    private static partial Regex DiscordTokenPattern();
}
