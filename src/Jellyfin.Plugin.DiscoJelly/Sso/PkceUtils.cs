using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// RFC 7636 PKCE primitives for the Discord authorization-code flow
/// (M2, issue #24). All outputs are unpadded base64url, which is what
/// Discord expects for both <c>code_verifier</c> and
/// <c>code_challenge</c>.
/// </summary>
public static class PkceUtils
{
    /// <summary>Minimum verifier length mandated by RFC 7636 §4.1.</summary>
    public const int MinVerifierLength = 43;

    /// <summary>Maximum verifier length mandated by RFC 7636 §4.1.</summary>
    public const int MaxVerifierLength = 128;

    /// <summary>
    /// Generates a cryptographically random code verifier
    /// (43–128 base64url characters).
    /// </summary>
    public static string GenerateCodeVerifier()
    {
        // 64 bytes -> 86 base64url chars, comfortably inside the window.
        Span<byte> bytes = stackalloc byte[64];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url(bytes);
    }

    /// <summary>
    /// Generates a cryptographically random <c>state</c> value
    /// (base64url of 32 bytes).
    /// </summary>
    public static string GenerateState()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url(bytes);
    }

    /// <summary>
    /// Computes the S256 code challenge for a verifier:
    /// <c>BASE64URL(SHA256(verifier))</c> (RFC 7636 §4.2).
    /// </summary>
    public static string ComputeChallengeS256(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeVerifier);
        if (codeVerifier.Length is < MinVerifierLength or > MaxVerifierLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(codeVerifier),
                $"Code verifier must be {MinVerifierLength}..{MaxVerifierLength} characters.");
        }

        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64Url(hash);
    }

    /// <summary>Unpadded base64url encoding of a byte sequence.</summary>
    public static string Base64Url(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// Constant-time comparison of two strings of equal length; used for
    /// state validation so response timing cannot leak a valid state.
    /// </summary>
    public static bool FixedTimeEquals(string a, string b)
    {
        if (a is null || b is null || a.Length != b.Length)
        {
            return false;
        }

        var diff = 0;
        for (var i = 0; i < a.Length; i++)
        {
            diff |= a[i] ^ b[i];
        }

        return diff == 0;
    }
}
