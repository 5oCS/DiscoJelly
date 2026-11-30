// M4.1 (#39) voice natives + sine-wave spike.
//
// Phase A (no credentials): prove the three native libraries Discord voice
// depends on actually load and that the opus codec can encode a real 48 kHz
// stereo sine. This is the libsodium/opus/libdave risk called out in #39.
//
// Phase B (credentials): if DISCORD_BOT_TOKEN + DISCORD_VOICE_GUILD_ID +
// DISCORD_VOICE_CHANNEL_ID are set, join a real voice channel, stream 5 s of
// 48 kHz s16le sine, and leave. Without a token it reports SKIPPED.
//
// DllImport names, verified from the Discord.Net 3.20.2 assemblies:
//   "libsodium", "opus", "libdave"
// Debian/Ubuntu ship only versioned sonames (libsodium.so.23, libopus.so.0),
// so the loader is pointed at ./native via LD_LIBRARY_PATH (symlinks created
// next to this program by run.sh) — no root required for the spike.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

internal static partial class Native
{
    private const string Sodium = "libsodium";
    private const string Opus = "opus";

    [DllImport(Sodium, EntryPoint = "sodium_init")]
    internal static extern int SodiumInit();

    [DllImport(Opus, EntryPoint = "opus_encoder_create", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr OpusEncoderCreate(int fs, int channels, int application, out int error);

    [DllImport(Opus, EntryPoint = "opus_encoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void OpusEncoderDestroy(IntPtr encoder);

    [DllImport(Opus, EntryPoint = "opus_encode", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int OpusEncode(
        IntPtr encoder, short[] pcm, int frameSize, byte[] data, int maxDataBytes);

    [DllImport(Opus, EntryPoint = "opus_decoder_create", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr OpusDecoderCreate(int fs, int channels, out int error);

    [DllImport(Opus, EntryPoint = "opus_decode", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int OpusDecode(
        IntPtr decoder, byte[] data, int len, short[] pcm, int frameSize, int decodeFec);

    [DllImport(Opus, EntryPoint = "opus_strerror", CharSet = CharSet.Ansi)]
    internal static extern IntPtr Opus_strerror(int error);
}

internal static class Program
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int FrameSize = 960; // 20 ms at 48 kHz — Discord's opus frame

    private static int Main()
    {
        Console.WriteLine("== M4.1 voice natives spike (#39) ==");
        Console.WriteLine($"host: {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"dotnet: {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"cwd: {Directory.GetCurrentDirectory()}");

        var failures = new List<string>();

        // ---- libsodium -------------------------------------------------
        try
        {
            var rc = Native.SodiumInit();
            // sodium_init: 1 = first call, 0 = already initialized, <0 = fail.
            if (rc < 0) failures.Add("sodium_init returned " + rc);
            else Console.WriteLine($"[ok] libsodium loaded, sodium_init() = {rc}");
        }
        catch (DllNotFoundException e)
        {
            failures.Add("libsodium NOT FOUND: " + e.Message);
        }
        catch (EntryPointNotFoundException e)
        {
            failures.Add("libsodium entry point: " + e.Message);
        }

        // ---- opus encode/decode round trip -----------------------------
        try
        {
            var sine = GenerateSine(440, FrameSize, Channels);
            var enc = Native.OpusEncoderCreate(
                SampleRate, Channels, 2049 /* OPUS_APPLICATION_AUDIO */, out var err);
            if (err != 0 || enc == IntPtr.Zero)
                throw new InvalidOperationException(OpusStrerr(err));

            var buf = new byte[4000];
            var encoded = 0;
            var total = 0;
            for (var i = 0; i < 25; i++) // 25 frames × 20 ms = 500 ms of audio
            {
                // sine is continuous across frames: offset into the buffer
                var pcm = GenerateSine(440, FrameSize, Channels, phaseFrames: i);
                encoded = Native.OpusEncode(enc, pcm, FrameSize, buf, buf.Length);
                if (encoded < 0)
                    throw new InvalidOperationException("opus_encode: " + OpusStrerr(encoded));
                total += encoded;
            }
            Native.OpusEncoderDestroy(enc);

            var dec = Native.OpusDecoderCreate(SampleRate, Channels, out err);
            if (err != 0 || dec == IntPtr.Zero)
                throw new InvalidOperationException(OpusStrerr(err));
            var outPcm = new short[FrameSize * Channels];
            var decoded = Native.OpusDecode(dec, buf, encoded, outPcm, FrameSize, 0);
            if (decoded != FrameSize)
                throw new InvalidOperationException($"opus_decode returned {decoded} samples, expected {FrameSize}");

            var peak = outPcm.Max(Math.Abs);
            Console.WriteLine(
                $"[ok] opus: 25 frames encoded ({total} bytes), decode round-trip {decoded} samples/frame, peak |sample| = {peak}");
            if (peak == 0) failures.Add("opus decode produced silence (sine was not transmitted)");
        }
        catch (DllNotFoundException e)
        {
            failures.Add("opus NOT FOUND: " + e.Message);
        }
        catch (Exception e)
        {
            failures.Add("opus failure: " + e.Message);
        }

        // ---- libdave (DAVE encryption, only needed in DAVE guilds) -----
        try
        {
            var handle = NativeLibrary.TryLoad("libdave", out _);
            Console.WriteLine(handle
                ? "[ok] libdave present"
                : "[warn] libdave MISSING — non-DAVE voice still works; DAVE guilds need the lib (see docs/voice-natives.md)");
        }
        catch (Exception e)
        {
            failures.Add("libdave load threw: " + e.Message);
        }

        // ---- Phase B: live channel (credentials optional) --------------
        var token = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN");
        var guild = Environment.GetEnvironmentVariable("DISCORD_VOICE_GUILD_ID");
        var channel = Environment.GetEnvironmentVariable("DISCORD_VOICE_CHANNEL_ID");
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.WriteLine("[skip] DISCORD_BOT_TOKEN not set — live sine-in-channel phase SKIPPED");
        }
        else if (failures.Count > 0)
        {
            Console.WriteLine("[skip] natives failed; refusing live phase");
        }
        else
        {
            try
            {
                RunLiveAsync(token!, guild!, channel!).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                failures.Add("live phase: " + e.Message);
            }
        }

        Console.WriteLine();
        if (failures.Count > 0)
        {
            Console.WriteLine("RESULT: NO-GO");
            foreach (var f in failures) Console.WriteLine("  - " + f);
            return 1;
        }

        Console.WriteLine("RESULT: GO (natives + opus codec verified)");
        return 0;
    }

    private static async Task RunLiveAsync(string token, string guildId, string channelId)
    {
        Console.WriteLine("[live] connecting…");
        using var client = new Discord.WebSocket.DiscordSocketClient(
            new Discord.WebSocket.DiscordSocketConfig
        {
            GatewayIntents = Discord.GatewayIntents.Guilds | Discord.GatewayIntents.GuildVoiceStates
        });

        await client.LoginAsync(Discord.TokenType.Bot, token);
        await client.StartAsync();

        var ready = new TaskCompletionSource();
        client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var guild = client.GetGuild(ulong.Parse(guildId))
            ?? throw new InvalidOperationException($"guild {guildId} not visible to bot");
        var voice = guild.GetVoiceChannel(ulong.Parse(channelId))
            ?? throw new InvalidOperationException($"voice channel {channelId} not found");

        var audio = await voice.ConnectAsync();
        await using var pcm = audio.CreatePCMStream(Discord.Audio.AudioApplication.Music);

        var sine = GenerateSine(440, SampleRate / 10, Channels); // 100 ms chunks
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
            await pcm.WriteAsync(System.Runtime.InteropServices.MemoryMarshal.AsBytes(sine.AsSpan()).ToArray());

        await pcm.FlushAsync();
        await audio.StopAsync();
        await client.StopAsync();
        Console.WriteLine("[live] streamed 5 s sine and left the channel — GO (audible)");
    }

    private static short[] GenerateSine(int hz, int frameSamples, int channels, int phaseFrames = 0)
    {
        var pcm = new short[frameSamples * channels];
        var offset = (long)phaseFrames * frameSamples;
        for (var i = 0; i < frameSamples; i++)
        {
            var t = (offset + i) / (double)SampleRate;
            var v = (short)(Math.Sin(2 * Math.PI * hz * t) * 12000);
            for (var c = 0; c < channels; c++)
                pcm[i * channels + c] = v;
        }
        return pcm;
    }

    private static string OpusStrerr(int code)
    {
        try { return Marshal.PtrToStringAnsi(Native.Opus_strerror(code)) ?? code.ToString(); }
        catch { return code.ToString(); }
    }
}
