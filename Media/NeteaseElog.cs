using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorldLyrics.Media;

internal enum NeteaseEventKind { Exit, SetPlaying, PlayOne, NativeLoad, Seek, Status }

internal readonly record struct NeteaseEvent(
    NeteaseEventKind Kind,
    long EventMs,
    long Pid = 0,
    string Data = "",
    double Position = 0,
    int Status = 0,
    string SongId = "",
    long ExitedPid = 0);

// NetEase Cloud Music 3.x for Windows does not publish a usable SMTC timeline, but it
// appends playback events to %LOCALAPPDATA%\NetEase\CloudMusic\cloudmusic.elog. The file
// uses a byte substitution cipher (adapted from the MIT-licensed projects
// YouRanCoder/netease-cloudmusic-detector-py and 344272586-sketch/dsh-pet-qqmusic).
// We only read the track metadata, song id, playback state and seek position; signed
// music URLs in the log are never parsed, stored or sent anywhere.
internal static class NeteaseElogParser
{
    internal const string AppId = "cloudmusic.exe";

    private static readonly byte[] DecodeTable = BuildDecodeTable();
    private static readonly int[] EncodeTable = BuildEncodeTable();
    internal static readonly byte EncodedNewline = (byte)EncodeTable['\n'];

    private static readonly Regex Header = new(
        @"^\[(\d+):(\d+):(\d{4}/\d{6}):(\d+):[A-Z]+:[\w.\-]+\((\d+)\)\](?:\s+\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\])?",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex ProcessExit = new(
        @"Process\s+(\d+)\s+exited", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex SeekRegex = new(
        @"""setPlayingPosition""\s*,\s*(-?\d+(?:\.\d+)?)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex StatusRegex = new(
        @",""native[^""]*state""\s*,\s*(\d+)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static byte[] BuildDecodeTable()
    {
        var table = new byte[256];
        for (int b = 0; b < 256; b++)
        {
            int high = b >> 4, low = b & 0x0f;
            int nibble = (high ^ ((low + 8) % 16)) % 16;
            table[b] = (byte)((nibble * 16 + (b >> 6) * 4 + ((~high) & 3)) & 0xff);
        }
        return table;
    }

    private static int[] BuildEncodeTable()
    {
        var inverse = new int[256];
        Array.Fill(inverse, -1);
        for (int b = 0; b < 256; b++) inverse[DecodeTable[b]] = b;
        return inverse;
    }

    internal static string Decode(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) return "";
        byte[] plain = new byte[raw.Length];
        for (int i = 0; i < raw.Length; i++) plain[i] = DecodeTable[raw[i]];
        return Encoding.UTF8.GetString(plain);
    }

    internal static byte[] Encode(string text)
    {
        byte[] source = Encoding.UTF8.GetBytes(text);
        byte[] encoded = new byte[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            int raw = EncodeTable[source[i]];
            if (raw < 0) throw new InvalidOperationException("elog byte has no inverse.");
            encoded[i] = (byte)raw;
        }
        return encoded;
    }

    internal static NeteaseEvent? Parse(string line, long nowMs, long uptimeMs)
    {
        if (line.Length == 0 || line.Length > 1024 * 1024) return null;
        var header = Header.Match(line);
        if (!header.Success) return null;
        long pid = ParseLong(header.Groups[1].Value);
        long eventMs = ResolveEventMs(header, nowMs, uptimeMs);

        if (line.Contains("\"actionId\":\"exitApp\"", StringComparison.Ordinal))
            return new(NeteaseEventKind.Exit, eventMs, pid);

        var exited = ProcessExit.Match(line);
        if (exited.Success)
            return new(NeteaseEventKind.Exit, eventMs, pid, ExitedPid: ParseLong(exited.Groups[1].Value));

        if (line.Contains("\"checkPlayPrivilege\"", StringComparison.Ordinal))
            return ExtractJson(line) is { } playing ? new(NeteaseEventKind.SetPlaying, eventMs, pid, playing) : null;

        if (line.Contains("\"playOneTrackInPlayingList\"", StringComparison.Ordinal))
            return ExtractJson(line) is { } one ? new(NeteaseEventKind.PlayOne, eventMs, pid, one) : null;

        if (line.Contains("\"setPlayingPosition\"", StringComparison.Ordinal))
        {
            var seek = SeekRegex.Match(line);
            return seek.Success ? new(NeteaseEventKind.Seek, eventMs, pid, Position: ParseDouble(seek.Groups[1].Value)) : null;
        }

        if (line.Contains("\"native", StringComparison.Ordinal) && line.Contains("\"songId\"", StringComparison.Ordinal))
        {
            string? data = ExtractJson(line);
            if (data == null) return null;
            string id = JsonField(data, "songId");
            return id.Length == 0 ? null : new(NeteaseEventKind.NativeLoad, eventMs, pid, SongId: id);
        }

        var status = StatusRegex.Match(line);
        if (status.Success)
            return new(NeteaseEventKind.Status, eventMs, pid, Status: (int)ParseLong(status.Groups[1].Value));

        return null;
    }

    internal static NeteaseSong? ReadSong(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 1024 * 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var track = root.TryGetProperty("track", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            string id = Id(track);
            if (id.Length == 0) return null;

            string album = track.TryGetProperty("album", out var albumElement) && albumElement.ValueKind == JsonValueKind.Object
                ? Text(albumElement, "name")
                : Text(track, "albumName");
            var artists = new List<string>();
            if (track.TryGetProperty("artists", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var artist in list.EnumerateArray())
                {
                    string name = Text(artist, "name");
                    if (name.Length > 0 && !artists.Contains(name, StringComparer.Ordinal)) artists.Add(name);
                }
            }
            double duration = 0;
            if (track.TryGetProperty("duration", out var durationElement) &&
                durationElement.ValueKind == JsonValueKind.Number &&
                durationElement.TryGetDouble(out double milliseconds) && milliseconds > 0)
                duration = milliseconds / 1000;
            return new(new Track(AppId, Text(track, "name"), string.Join("/", artists), album, id), duration);
        }
        catch (JsonException) { return null; }
    }

    internal static Track? ReadTrack(string json) => ReadSong(json)?.Track;

    private static long ResolveEventMs(Match header, long nowMs, long uptimeMs)
    {
        long fallback = nowMs;
        if (header.Groups[6].Success && DateTimeOffset.TryParseExact(header.Groups[6].Value,
                "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var stamp))
            fallback = stamp.ToUnixTimeMilliseconds();
        long uptime = ParseLong(header.Groups[4].Value);
        if (uptime <= 0) return fallback;
        long mapped = nowMs - Math.Max(0, uptimeMs - uptime);
        return !header.Groups[6].Success || Math.Abs(mapped - fallback) <= 5000 ? mapped : fallback;
    }

    private static string? ExtractJson(string line)
    {
        int start = line.IndexOf('{');
        int end = line.LastIndexOf('}');
        return start < 0 || end <= start ? null : line[start..(end + 1)];
    }

    private static string JsonField(string json, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(field, out var value)) return "";
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                _ => "",
            };
        }
        catch (JsonException) { return ""; }
    }

    private static string Id(JsonElement track)
    {
        if (!track.TryGetProperty("id", out var value)) return "";
        string id = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
        id = id.Trim();
        return id.Length <= 32 && id.All(char.IsAsciiDigit) ? id : "";
    }

    private static string Text(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static long ParseLong(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : 0;

    private static double ParseDouble(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
}

internal sealed record NeteaseSong(Track Track, double Duration);

internal sealed class NeteaseElogState
{
    private NeteaseSong? song;
    private NeteaseSong? hint;
    private bool paused = true;
    private double position;
    private long anchor;
    private long appPid;

    public long Revision { get; private set; }
    public bool HasSong => song != null;
    public Track? Track => song?.Track;

    public void Reset()
    {
        song = null;
        hint = null;
        paused = true;
        position = 0;
        anchor = 0;
        appPid = 0;
        Revision++;
    }

    public void Apply(NeteaseEvent ev)
    {
        if (ev.Kind == NeteaseEventKind.Exit)
        {
            if (ev.ExitedPid != 0 && appPid != 0 && ev.ExitedPid != appPid) return;
            Reset();
            return;
        }
        if (ev.Pid != 0) appPid = ev.Pid;

        switch (ev.Kind)
        {
            case NeteaseEventKind.SetPlaying:
                // checkPlayPrivilege fires right before playback and is also emitted while a
                // queued track is prefetched, so it never switches the visible track by itself.
                if (NeteaseElogParser.ReadSong(ev.Data) is not { } privileged) break;
                if (song == null)
                {
                    song = privileged;
                    paused = true;
                    position = 0;
                    anchor = 0;
                    Revision++;
                }
                else if (song.Track.Id == privileged.Track.Id)
                {
                    if (song.Track.Title.Length == 0 || song.Duration <= 0) song = privileged;
                }
                else hint = privileged;
                break;
            case NeteaseEventKind.PlayOne:
                if (NeteaseElogParser.ReadSong(ev.Data) is { } one) Start(one, ev.EventMs);
                break;
            case NeteaseEventKind.NativeLoad:
                if (ev.SongId.Length == 0) break;
                if (song != null && song.Track.Id == ev.SongId)
                {
                    double current = PositionAt(ev.EventMs);
                    bool restart = song.Duration > 0 && current >= song.Duration - 0.5;
                    paused = false;
                    position = restart ? 0 : current;
                    anchor = ev.EventMs - (long)(position * 1000);
                    break;
                }
                song = hint?.Track.Id == ev.SongId
                    ? hint
                    : new(new Track(NeteaseElogParser.AppId, "", "", "", ev.SongId), 0);
                hint = null;
                paused = false;
                position = 0;
                anchor = ev.EventMs;
                Revision++;
                break;
            case NeteaseEventKind.Seek:
            {
                double target = Math.Max(0, ev.Position);
                if (paused) position = target;
                else anchor = ev.EventMs - (long)(target * 1000);
                Revision++;
                break;
            }
            case NeteaseEventKind.Status:
            {
                double current = PositionAt(ev.EventMs);
                paused = ev.Status == 2;
                position = current;
                if (!paused) anchor = ev.EventMs - (long)(current * 1000);
                break;
            }
        }
    }

    public void Replay(IReadOnlyList<NeteaseEvent> events)
    {
        Reset();
        // Prefer the most recent actual start, then the privilege record, then a load event.
        int index = Last(events, NeteaseEventKind.PlayOne);
        if (index < 0) index = Last(events, NeteaseEventKind.SetPlaying);
        if (index < 0)
        {
            for (int i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].Kind == NeteaseEventKind.NativeLoad && events[i].SongId.Length > 0)
                {
                    index = i;
                    break;
                }
            }
        }
        if (index < 0) return;

        long pid = events[index].Pid;
        for (int i = events.Count - 1; i > index; i--)
        {
            var ev = events[i];
            if (ev.Kind == NeteaseEventKind.Exit && (ev.ExitedPid == 0 || (pid != 0 && ev.ExitedPid == pid)))
            {
                Reset();
                return;
            }
        }
        for (int i = index; i < events.Count; i++) Apply(events[i]);
    }

    private static int Last(IReadOnlyList<NeteaseEvent> events, NeteaseEventKind kind)
    {
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Kind == kind && NeteaseElogParser.ReadTrack(events[i].Data) is { Id.Length: > 0 })
                return i;
        }
        return -1;
    }

    public Playback Snapshot(long nowMs)
    {
        if (song == null) return Playback.Idle("等待网易云播放");
        return new(song.Track, !paused, PositionAt(nowMs), song.Duration, 1, Stopwatch.GetTimestamp(),
            paused ? "Paused" : "Playing", Revision);
    }

    private void Start(NeteaseSong next, long eventMs)
    {
        song = next;
        hint = null;
        paused = false;
        position = 0;
        anchor = eventMs;
        Revision++;
    }

    private double PositionAt(long nowMs)
    {
        double current = paused ? position : (nowMs - anchor) / 1000d;
        if (song is { Duration: > 0 }) current = Math.Min(current, song.Duration);
        return Math.Max(0, current);
    }
}

internal sealed class NeteaseElog : IDisposable
{
    private const int PollMs = 400;
    private const int MaxCarry = 1024 * 1024;
    private const int MaxPreload = 8 * 1024 * 1024;
    private const long ProcessCheckMs = 2_000;

    private readonly Func<bool> enabled;
    private readonly Dalamud.Plugin.Services.IPluginLog? log;
    private readonly Func<bool>? processRunning;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly NeteaseElogState state = new();
    private Playback snapshot = Playback.Idle("等待网易云播放");
    private byte[] carry = [];
    private long offset;
    private bool loaded;
    private long nextProcessCheck;
    private bool running = true;

    public string FilePath { get; }
    public Playback Current => Volatile.Read(ref snapshot);

    public NeteaseElog(Func<bool> enabled, Dalamud.Plugin.Services.IPluginLog? log = null)
        : this(enabled, log, null, null)
    {
    }

    internal NeteaseElog(Func<bool> enabled, string path, Func<bool> processRunning,
        Dalamud.Plugin.Services.IPluginLog? log = null)
        : this(enabled, log, path, processRunning)
    {
    }

    private NeteaseElog(Func<bool> enabled, Dalamud.Plugin.Services.IPluginLog? log, string? path,
        Func<bool>? processRunning)
    {
        this.enabled = enabled;
        this.log = log;
        this.processRunning = processRunning;
        FilePath = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Netease", "CloudMusic", "cloudmusic.elog");
        worker = Task.Run(Run);
    }

    private async Task Run()
    {
        var token = stop.Token;
        while (!token.IsCancellationRequested)
        {
            try { Poll(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { log?.Debug(ex, "NetEase client playback poll failed."); }
            try { await Task.Delay(PollMs, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Poll()
    {
        if (!enabled())
        {
            if (loaded || state.HasSong)
            {
                Forget();
                PublishIdle("网易云客户端读取已关闭");
            }
            return;
        }

        // A closed client leaves its log behind. Check the process before reading so a stale
        // session is never replayed and the log is not repeatedly loaded while it is idle.
        if (!Running())
        {
            if (loaded || state.HasSong)
            {
                Forget();
                PublishIdle("网易云客户端未运行");
            }
            return;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (loaded || state.HasSong)
            {
                Forget();
                PublishIdle("网易云客户端未启动");
            }
            return;
        }

        using (stream)
        {
            long size = stream.Length;
            if (!loaded || size < offset) Preload(stream, size);
            else if (size > offset)
            {
                if (size - offset > MaxPreload) Preload(stream, size);
                else
                {
                    ReadAndIngest(stream, offset, (int)(size - offset));
                    offset = size;
                }
            }
        }
    }

    private bool Running()
    {
        if (processRunning != null) return processRunning();
        long now = Environment.TickCount64;
        if (now < nextProcessCheck) return running;
        nextProcessCheck = now + ProcessCheckMs;
        try
        {
            var processes = Process.GetProcessesByName("cloudmusic");
            running = processes.Length > 0;
            foreach (var process in processes) process.Dispose();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Keep the last known state when the process list is unavailable.
        }
        return running;
    }

    private void Preload(FileStream stream, long size)
    {
        int length = (int)Math.Min(size, MaxPreload);
        stream.Seek(size - length, SeekOrigin.Begin);
        byte[] raw = new byte[length];
        stream.ReadExactly(raw);
        offset = size;
        loaded = true;
        state.Reset();

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long uptime = Environment.TickCount64;
        int first = Array.IndexOf(raw, NeteaseElogParser.EncodedNewline);
        int last = Array.LastIndexOf(raw, NeteaseElogParser.EncodedNewline);
        int start = first >= 0 ? first + 1 : length;
        if (start < last)
        {
            string text = NeteaseElogParser.Decode(raw.AsSpan(start, last + 1 - start));
            var events = new List<NeteaseEvent>();
            foreach (string line in text.Split('\n'))
                if (NeteaseElogParser.Parse(line, now, uptime) is { } ev) events.Add(ev);
            state.Replay(events);
        }

        carry = last >= 0 ? raw[(last + 1)..] : raw;
        if (carry.Length > MaxCarry) carry = carry[^MaxCarry..];
        Publish(state.Snapshot(now));
    }

    private void ReadAndIngest(FileStream stream, long start, int length)
    {
        // Poll opens a fresh handle each time, so the position must be restored before
        // reading the appended bytes; otherwise the oldest part of the log is replayed.
        stream.Seek(start, SeekOrigin.Begin);
        byte[] raw = new byte[length];
        stream.ReadExactly(raw);
        if (carry.Length > 0)
        {
            byte[] joined = new byte[carry.Length + raw.Length];
            carry.CopyTo(joined, 0);
            raw.CopyTo(joined, carry.Length);
            raw = joined;
        }

        int last = Array.LastIndexOf(raw, NeteaseElogParser.EncodedNewline);
        if (last < 0)
        {
            carry = raw.Length > MaxCarry ? raw[^MaxCarry..] : raw;
            return;
        }
        carry = raw[(last + 1)..];
        if (carry.Length > MaxCarry) carry = carry[^MaxCarry..];

        string text = NeteaseElogParser.Decode(raw.AsSpan(0, last + 1));
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long uptime = Environment.TickCount64;
        bool changed = false;
        foreach (string line in text.Split('\n'))
        {
            if (NeteaseElogParser.Parse(line, now, uptime) is not { } ev) continue;
            state.Apply(ev);
            changed = true;
        }
        if (changed) Publish(state.Snapshot(now));
    }

    private void Forget()
    {
        loaded = false;
        offset = 0;
        carry = [];
        state.Reset();
    }

    private void Publish(Playback value) => Volatile.Write(ref snapshot, value);

    private void PublishIdle(string status)
    {
        if (Current.Track != null || Current.Status != status) Publish(Playback.Idle(status));
    }

    public void Dispose()
    {
        stop.Cancel();
        worker.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
