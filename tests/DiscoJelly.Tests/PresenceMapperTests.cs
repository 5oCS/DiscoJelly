using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>
/// Payload mapping — prior-art shapes, timestamps, padding, truncation (#35).
/// </summary>
public sealed class PresenceMapperTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static PresenceState State(
        MediaKind kind = MediaKind.Episode,
        PresencePhase phase = PresencePhase.Playing,
        string title = "Pilot",
        string? series = "Breaking Bad",
        int? season = 1,
        int? episode = 1,
        string? artist = null,
        string? album = null,
        long positionTicks = 0,
        long durationTicks = 0,
        int? year = null)
        => new(
            SessionId: "s",
            JellyfinUserId: Guid.NewGuid(),
            ItemId: Guid.NewGuid(),
            DiscordUserId: "1",
            Phase: phase,
            Kind: kind,
            Title: title,
            Series: series,
            Season: season,
            Episode: episode,
            Artist: artist,
            Album: album,
            PositionTicks: positionTicks,
            DurationTicks: durationTicks,
            Year: year,
            StartedAt: Now);

    [Fact]
    public void Episode_MapsSeriesAsDetails_AndEpisodeLineAsState()
    {
        var payload = PresenceMapper.ToActivity(State(), poster: null, Now);

        Assert.Equal("Breaking Bad", payload["details"]);
        Assert.Equal("S01E01 · Pilot", payload["state"]);
        Assert.Equal(PresenceMapper.TypeWatching, payload["type"]);
        Assert.Equal(PresenceMapper.StatusDisplayDetails, payload["status_display_type"]);
    }

    [Fact]
    public void Movie_MapsTitleWithYear_NoState()
    {
        var payload = PresenceMapper.ToActivity(State(
            kind: MediaKind.Movie, title: "Blade Runner 2049", series: null,
            season: null, episode: null, year: 2017), null, Now);

        Assert.Equal("Blade Runner 2049 (2017)", payload["details"]);
        Assert.False(payload.ContainsKey("state"));
        Assert.Equal(PresenceMapper.TypeWatching, payload["type"]);
    }

    [Fact]
    public void Song_MapsArtistAndAlbum_Listening()
    {
        var payload = PresenceMapper.ToActivity(State(
            kind: MediaKind.Song, title: "Ignition", series: null,
            season: null, episode: null, artist: "R. Kelly", album: "TP-2.com"),
            null, Now);

        Assert.Equal("R. Kelly", payload["details"]);
        Assert.Equal("TP-2.com", payload["state"]);
        Assert.Equal(PresenceMapper.TypeListening, payload["type"]);
    }

    [Fact]
    public void Timestamps_DeriveFromPosition_WhilePlaying()
    {
        var oneHour = TimeSpan.FromHours(1).Ticks;
        var payload = PresenceMapper.ToActivity(State(
            positionTicks: TimeSpan.FromMinutes(10).Ticks,
            durationTicks: oneHour), null, Now);

        var ts = Assert.IsType<Dictionary<string, object?>>(payload["timestamps"]);
        var startMs = Assert.IsType<long>(ts["start"]);
        var endMs = Assert.IsType<long>(ts["end"]);

        Assert.Equal(Now.AddMinutes(-10).ToUnixTimeMilliseconds(), startMs);
        Assert.Equal(startMs + (int)TimeSpan.FromHours(1).TotalMilliseconds, endMs);
    }

    [Fact]
    public void Paused_DropsTimestamps_AndAppendsMarker()
    {
        var payload = PresenceMapper.ToActivity(State(
            phase: PresencePhase.Paused,
            durationTicks: TimeSpan.FromMinutes(90).Ticks), null, Now);

        Assert.False(payload.ContainsKey("timestamps"));
        Assert.Equal("S01E01 · Pilot (paused)", payload["state"]);
    }

    [Fact]
    public void Paused_Movie_AppendsMarkerToDetails()
    {
        var payload = PresenceMapper.ToActivity(State(
            kind: MediaKind.Movie, phase: PresencePhase.Paused,
            title: "Arrival", series: null, season: null, episode: null), null, Now);

        Assert.Equal("Arrival (paused)", payload["details"]);
        Assert.False(payload.ContainsKey("state"));
    }

    [Fact]
    public void ShortStrings_PadToThreeChars()
    {
        Assert.Equal("AB.", PresenceMapper.Pad("AB"));
        Assert.Equal("ABC", PresenceMapper.Pad("ABC"));
        Assert.Equal("...", PresenceMapper.Pad(null));
    }

    [Fact]
    public void LongStrings_TruncateToDiscordCap()
    {
        var payload = PresenceMapper.ToActivity(State(
            kind: MediaKind.Movie, title: new string('x', 500),
            series: null, season: null, episode: null), null, Now);

        var details = Assert.IsType<string>(payload["details"]);
        Assert.Equal(PresenceMapper.MaxTextLength, details.Length);
    }

    [Fact]
    public void Assets_IncludePoster_WhenProvided()
    {
        var poster = new Uri("https://media.example.org/Items/abc/Images/Primary?fillHeight=512");
        var payload = PresenceMapper.ToActivity(State(), poster, Now);

        var assets = Assert.IsType<Dictionary<string, object?>>(payload["assets"]);
        Assert.Equal(poster.ToString(), assets["large_image"]);
        Assert.Equal("Pilot", assets["large_text"]);
    }

    [Fact]
    public void Assets_Omitted_WhenPosterUrlTooLong()
    {
        var poster = new Uri("https://media.example.org/" + new string('a', 400));
        var payload = PresenceMapper.ToActivity(State(), poster, Now);

        Assert.False(payload.ContainsKey("assets"));
    }

    [Fact]
    public void Assets_Omitted_WhenNoPoster()
    {
        var payload = PresenceMapper.ToActivity(State(), poster: null, Now);

        Assert.False(payload.ContainsKey("assets"));
    }

    [Fact]
    public void Snapshot_EpisodePayload_IsStableJson()
    {
        var state = State(positionTicks: TimeSpan.FromMinutes(5).Ticks,
            durationTicks: TimeSpan.FromMinutes(45).Ticks);
        var payload = PrivacyFilter.Apply(
            PresenceMapper.ToActivity(state, poster: null, Now));

        var json = PresenceMapper.Serialize(payload);

        Assert.Equal(
            "{\"details\":\"Breaking Bad\",\"type\":3,\"status_display_type\":2," +
            "\"state\":\"S01E01 \\u00B7 Pilot\",\"timestamps\":{\"start\":1799999700000,\"end\":1800002400000}}",
            json);
    }

    [Fact]
    public void UnknownKind_FallsBackToTitle_NoState()
    {
        var payload = PresenceMapper.ToActivity(State(
            kind: MediaKind.Unknown, title: "Mystery", series: null,
            season: null, episode: null), null, Now);

        Assert.Equal("Mystery", payload["details"]);
        Assert.False(payload.ContainsKey("state"));
    }

    [Fact]
    public void RoundTrip_SerializesCleanJson()
    {
        var payload = PrivacyFilter.Apply(PresenceMapper.ToActivity(
            State(durationTicks: TimeSpan.FromMinutes(30).Ticks),
            new Uri("https://m.example/i.jpg"), Now));

        var json = PresenceMapper.Serialize(payload);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }
}
