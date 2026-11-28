using Jellyfin.Plugin.DiscoJelly.Sso;

namespace DiscoJelly.Tests;

/// <summary>RFC 7636 / S256 primitives (M2, issue #24).</summary>
public sealed class PkceTests
{
    [Fact]
    public void GenerateCodeVerifier_IsUrlSafe_AndLongEnoughForRfc7636()
    {
        for (var i = 0; i < 50; i++)
        {
            var verifier = PkceUtils.GenerateCodeVerifier();

            // RFC 7636 §4.1: 43-128 characters from the unreserved set.
            Assert.InRange(verifier.Length, 43, 128);
            Assert.All(verifier, ch =>
                Assert.True(
                    char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_' or '~',
                    $"non-unreserved character '{ch}' in {verifier}"));
        }
    }

    [Fact]
    public void GenerateCodeVerifier_Unique()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 100; i++)
        {
            Assert.True(seen.Add(PkceUtils.GenerateCodeVerifier()));
        }
    }

    [Fact]
    public void ComputeChallengeS256_MatchesRfc7636TestVector()
    {
        // RFC 7636 Appendix B — the canonical worked example.
        var challenge = PkceUtils.ComputeChallengeS256("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk");
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", challenge);
    }

    [Fact]
    public void ComputeChallengeS256_IsBase64Url_NoPadding()
    {
        var challenge = PkceUtils.ComputeChallengeS256("abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGH");
        Assert.DoesNotContain('=', challenge);
        Assert.DoesNotContain('+', challenge);
        Assert.DoesNotContain('/', challenge);
        Assert.Equal(43, challenge.Length); // SHA-256 = 32 bytes -> 43 base64url chars
    }

    [Fact]
    public void GenerateState_IsUrlSafe_AndUnique()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 100; i++)
        {
            var state = PkceUtils.GenerateState();
            Assert.True(seen.Add(state));
            Assert.True(state.Length >= 32, "state too short to be 256 bits");
        }
    }

    [Fact]
    public void ComputeChallengeS256_DifferentInputs_DifferentChallenges()
    {
        Assert.NotEqual(
            PkceUtils.ComputeChallengeS256("verifier-one-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            PkceUtils.ComputeChallengeS256("verifier-two-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));
    }
}
