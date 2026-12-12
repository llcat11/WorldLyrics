using System.Diagnostics;
using WorldLyrics.Media;

internal static class NeteaseElogTests
{
    private const long Now = 1_000_000;
    private const long Uptime = 20_000;
    private const string SongJson =
        """{"track":{"id":77,"name":"Song","duration":200000,"artists":[{"name":"A"},{"name":"B"}],"album":{"name":"Album"}}}""";
    private const string QueuedJson =
        """{"id":88,"name":"Queued","duration":60000,"artists":[{"name":"Q"}],"album":{"name":"W"}}""";

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    internal static void Run()
    {
        DecodeRoundTrip();
        EventsAndState();
        RestartAndHints();
        RealLogLines();
        TrackMetadata();
        IncrementalRead();
        Console.WriteLine("PASS  NetEase cloudmusic.elog decoding, playback state, seek, pause and track metadata");
    }

    private static void DecodeRoundTrip()
    {
        const string text = "世界歌词\nStarlight 123";
        byte[] encoded = NeteaseElogParser.Encode(text);
        Check(NeteaseElogParser.Decode(encoded) == text, "elog decode round trip");
        Check(NeteaseElogParser.EncodedNewline != (byte)'\n', "elog newline is substituted");
    }

    private static void EventsAndState()
    {
        var ev = NeteaseElogParser.Parse(
            "[42:7:0101/000000:19000:INFO:app.cpp(1)] 【playing】,\"playOneTrackInPlayingList\"," + SongJson,
            Now, Uptime);
        Check(ev is { Kind: NeteaseEventKind.PlayOne, Pid: 42 }, "play event parsed");
        Check(NeteaseElogParser.ReadTrack(ev!.Value.Data) == new Track("cloudmusic.exe", "Song", "A/B", "Album", "77"),
            "track metadata");

        var state = new NeteaseElogState();
        state.Apply(ev.Value);
        var playing = state.Snapshot(ev.Value.EventMs + 5000);
        Check(playing.Track == new Track("cloudmusic.exe", "Song", "A/B", "Album", "77"), "snapshot track");
        Check(playing is { Playing: true, Rate: 1 } && Math.Abs(playing.Duration - 200) < 0.001 &&
              Math.Abs(playing.Base - 5) < 0.01, "playing position advances");

        state.Apply(new(NeteaseEventKind.Status, ev.Value.EventMs + 8000, 42, Status: 2));
        var paused = state.Snapshot(ev.Value.EventMs + 20000);
        Check(!paused.Playing && Math.Abs(paused.Base - 8) < 0.01, "pause freezes position");

        state.Apply(new(NeteaseEventKind.Status, ev.Value.EventMs + 9000, 42, Status: 1));
        state.Apply(new(NeteaseEventKind.Seek, ev.Value.EventMs + 10000, 42, Position: 42));
        var sought = state.Snapshot(ev.Value.EventMs + 12000);
        Check(sought.Playing && Math.Abs(sought.Base - 44) < 0.01, "seek re-anchors position");

        state.Apply(new(NeteaseEventKind.Exit, ev.Value.EventMs + 13000, 42, ExitedPid: 42));
        Check(state.Track == null && !state.HasSong, "exiting the player clears the session");
    }

    private static void RestartAndHints()
    {
        var state = new NeteaseElogState();
        var select = NeteaseElogParser.Parse(LineText("\"playOneTrackInPlayingList\"," + SongJson), Now, Uptime)!.Value;
        state.Apply(select);
        Check(Math.Abs(state.Snapshot(select.EventMs + 30_000).Base - 30) < 0.01, "selection starts at zero");
        long revision = state.Revision;

        var again = NeteaseElogParser.Parse(LineText("\"playOneTrackInPlayingList\"," + SongJson), Now, Uptime)!.Value;
        state.Apply(again);
        Check(Math.Abs(state.Snapshot(again.EventMs).Base) < 0.01 && state.Revision > revision,
            "selecting the same song restarts it");

        state.Apply(NeteaseElogParser.Parse(LineText("\"checkPlayPrivilege\"," + QueuedJson), Now, Uptime)!.Value);
        Check(state.Track?.Id == "77", "privilege preload does not switch the visible track");
        state.Apply(new(NeteaseEventKind.NativeLoad, again.EventMs + 2_000, 42, SongId: "88"));
        Check(state.Track == new Track("cloudmusic.exe", "Queued", "Q", "W", "88"),
            "native load uses the privilege metadata");
    }

    private static void IncrementalRead()
    {
        string dir = Path.Combine(Path.GetTempPath(), "wl-elog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "cloudmusic.elog");
        try
        {
            // Real logs start with months-old events, so a reader that fails to seek to its
            // saved offset replays an ancient session instead of the appended track.
            File.WriteAllBytes(path, Line("【app】,{\"actionId\":\"exitApp\"},{}"));
            using var log = new NeteaseElog(() => true, path, () => true);
            Thread.Sleep(900);
            Check(log.Current.Track == null, "the initial log content yields no track");

            using (var append = new FileStream(path, FileMode.Append, FileAccess.Write,
                       FileShare.ReadWrite | FileShare.Delete))
                append.Write(Line("【playing】,\"playOneTrackInPlayingList\"," + SongJson));

            var after = WaitFor(log, p => p.Track?.Id == "77");
            Check(after.Track == new Track("cloudmusic.exe", "Song", "A/B", "Album", "77"),
                "the appended track is read through the incremental path");
            Check(after.Playing && after.Base < 3, "the appended track starts near zero");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static Playback WaitFor(NeteaseElog log, Func<Playback, bool> until)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 6000)
        {
            var current = log.Current;
            if (until(current)) return current;
            Thread.Sleep(50);
        }
        return log.Current;
    }

    private static string LineText(string body) =>
        $"[42:7:1212/214426:{Uptime - 1000}:INFO:app.cpp(1231)] {body}";

    private static byte[] Line(string body) =>
        NeteaseElogParser.Encode(
            $"[42:7:1212/214426:{Environment.TickCount64}:INFO:app.cpp(1231)] {body}\n");

    private static void RealLogLines()
    {
        const string prefix = "[42:7:1212/214426:19987812:INFO:app.cpp(1231)] [2026-12-12 21:44:26] ";

        var state = NeteaseElogParser.Parse(prefix + "【playing】,\"native播放state\",2,\"77_ED6ATA\"", Now, Uptime);
        Check(state is { Kind: NeteaseEventKind.Status, Status: 2, Pid: 42 }, "native state line parsed");

        var seek = NeteaseElogParser.Parse(prefix + "【playing】,\"setPlayingPosition\",155", Now, Uptime);
        Check(seek is { Kind: NeteaseEventKind.Seek } && Math.Abs(seek.Value.Position - 155) < 0.001,
            "setPlayingPosition is seconds");

        var exit = NeteaseElogParser.Parse(prefix + "【app】,{\"actionId\":\"exitApp\"},{\"isMiniMode\":false}", Now, Uptime);
        Check(exit is { Kind: NeteaseEventKind.Exit, ExitedPid: 0 }, "app exit parsed");

        var menu = NeteaseElogParser.Parse(prefix + "PopUpMenu:[{\"menu_id\":\"exitApp\"},{\"menu_id\":null}]", Now, Uptime);
        Check(menu == null, "tray menu mention of exitApp is not an app exit");

        var crashed = NeteaseElogParser.Parse(
            "[2160:30184:1210/230135:50825671:INFO:cloudmusic_crash_server.cpp(470)] Process 14172 exited.", Now, Uptime);
        Check(crashed is { Kind: NeteaseEventKind.Exit, ExitedPid: 14172 }, "process exit carries the exited pid");
        Check(NeteaseElogParser.Parse("not a log line", Now, Uptime) == null, "unrelated lines are ignored");
    }

    private static void TrackMetadata()
    {
        var song = NeteaseElogParser.ReadSong(
            """{"id":"123","name":"Root","duration":1000.5,"artists":[{"name":"X"}],"album":{"name":"Y"}}""");
        Check(song is not null && song.Track == new Track("cloudmusic.exe", "Root", "X", "Y", "123") &&
              Math.Abs(song.Duration - 1.0005) < 0.0001, "root track object");

        var state = new NeteaseElogState();
        state.Apply(new(NeteaseEventKind.NativeLoad, Now, 9, SongId: "99"));
        Check(state.Snapshot(Now).Track == new Track("cloudmusic.exe", "", "", "", "99"), "native load placeholder");
        Check(state.Snapshot(Now).Playing, "native load starts playback");

        state.Apply(new(NeteaseEventKind.SetPlaying, Now + 100, 9,
            """{"id":99,"name":"Late","duration":60000,"artists":[{"name":"Z"}],"album":{"name":"W"}}"""));
        Check(state.Snapshot(Now + 200).Track == new Track("cloudmusic.exe", "Late", "Z", "W", "99"),
            "late metadata fills a placeholder without resetting playback");
        Check(NeteaseElogParser.ReadTrack("""{"track":{}}""") == null, "track without id is ignored");
    }
}
