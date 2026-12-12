using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using WorldLyrics.Media;
using static WorldLyrics.Rendering.LocalFiles;

namespace WorldLyrics.Lyrics;

internal sealed record Sources(string Directory, bool Lrclib, bool NetEase, bool QqMusic = false);
internal sealed record Stored(string Original, string? Translation, bool Instrumental);

internal sealed class LyricLibrary : IDisposable
{
    private const int Limit = 1024 * 1024;
    private readonly HttpClient http;
    private readonly SemaphoreSlim requests = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> backoff = [];
    private long lastRequest;
    private readonly string cache;
    private readonly object cacheLock = new();
    private long cacheGeneration;
    public string DefaultDirectory { get; }

    public LyricLibrary(string root, HttpMessageHandler? handler = null)
    {
        DefaultDirectory = Path.Combine(root, "lrc");
        cache = Path.Combine(root, "lyrics-cache");
        http = new(handler ?? new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = Limit };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WorldLyrics/0.1 (Dalamud)");
    }

    public async Task<Sheet> Find(Track track, double duration, Sources sources, CancellationToken token)
    {
        long generation = Volatile.Read(ref cacheGeneration);
        try
        {
            var local = await Local(track, sources.Directory, token).ConfigureAwait(false);
            if (local != null) return local;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }

        string[] providers = IsQqMusicApp(track.App)
            ? ["QQ 音乐", "LRCLIB", "网易云"]
            : IsNeteaseApp(track.App)
                ? ["网易云", "LRCLIB", "QQ 音乐"]
                : ["LRCLIB", "网易云", "QQ 音乐"];
        foreach (string provider in providers)
        {
            bool enabled = provider switch
            {
                "LRCLIB" => sources.Lrclib,
                "网易云" => sources.NetEase,
                _ => sources.QqMusic,
            };
            if (!enabled) continue;
            try
            {
                var key = JsonSerializer.Serialize(new { track.Title, track.Artist, track.Album, Seconds = Math.Round(duration), provider });
                string file = Path.Combine(cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
                Stored? stored = await Cached(file, token).ConfigureAwait(false);
                bool fromCache = stored != null;
                if (stored == null)
                {
                    stored = provider switch
                    {
                        "LRCLIB" => await FromLrclib(track, duration, token).ConfigureAwait(false),
                        "网易云" => await FromNetEase(track, duration, token).ConfigureAwait(false),
                        _ => await FromQqMusic(track, duration, token).ConfigureAwait(false),
                    };
                }
                if (stored == null) continue;
                string label = provider + (fromCache ? " · 缓存" : "");
                var sheet = stored.Instrumental
                    ? new Sheet(label, [], true)
                    : Lrc.Parse(label, stored.Original, stored.Translation, token);
                if (sheet.Lines.Length == 0 && !sheet.Instrumental) continue;
                if (!fromCache) Store(file, stored, generation, token);
                return sheet;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException
                                          or UnauthorizedAccessException or InvalidOperationException or FormatException) { }
        }
        return new("未找到同步歌词", []);
    }

    private async Task<Sheet?> Local(Track track, string directory, CancellationToken token)
    {
        bool useDefault = string.IsNullOrWhiteSpace(directory);
        if (!TryResolveLocalPath(useDefault ? DefaultDirectory : directory, out var fullDirectory)) return null;
        fullDirectory = Path.TrimEndingDirectorySeparator(fullDirectory);
        using var parent = Path.GetDirectoryName(fullDirectory) is { } parentPath ? new DirectoryChain(parentPath) : null;
        if (useDefault) Directory.CreateDirectory(fullDirectory);
        using var dir = OpenEntry(fullDirectory, directory: true);
        if (!IsPlain(dir, directory: true)) return null;
        string[] stems = [$"{track.Artist} - {track.Title}", track.Title];
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var stem in stems)
        {
            string safe = string.Concat(stem.Select(c => invalid.Contains(c) ? '_' : c)).TrimEnd('.', ' ');
            if (safe.Length == 0 || safe.Length > 240) continue;
            string path = Path.Combine(fullDirectory, safe + ".lrc");
            string? original = await TryReadBoundedTextAsync(path, token).ConfigureAwait(false);
            if (original == null) continue;
            string zh = Path.Combine(fullDirectory, safe + ".zh.lrc");
            string? translated = await TryReadBoundedTextAsync(zh, token).ConfigureAwait(false);
            var sheet = Lrc.Parse("本地 LRC", original, translated, token);
            if (sheet.Lines.Length != 0 || sheet.Instrumental) return sheet;
        }
        return null;
    }

    internal static async Task<string?> TryReadBoundedTextAsync(string path, CancellationToken token, int maxBytes = Limit)
    {
        try
        {
            using var handle = OpenEntry(path, directory: false);
            if (!IsPlain(handle, directory: false)) return null;
            return await TryReadBoundedTextAsync(handle, token, maxBytes).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task<string?> TryReadBoundedTextAsync(SafeFileHandle handle, CancellationToken token, int maxBytes)
    {
        long length = RandomAccess.GetLength(handle);
        if (length > maxBytes) return null;
        using var stream = new FileStream(handle, FileAccess.Read);
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        using var buffer = new MemoryStream(bytes);
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    internal static bool IsCacheFile(string name, bool includeTemp = false)
    {
        if (name.Length == 69 && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return AllHex(name.AsSpan(0, 64));
        if (includeTemp && name.Length == 106 &&
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
            name.AsSpan(64, 6).Equals(".json.", StringComparison.OrdinalIgnoreCase))
            return AllHex(name.AsSpan(0, 64)) && AllHex(name.AsSpan(70, 32));
        return false;

        static bool AllHex(ReadOnlySpan<char> span)
        {
            foreach (char c in span)
                if (!char.IsAsciiHexDigit(c)) return false;
            return true;
        }
    }

    private async Task<Stored?> Cached(string file, CancellationToken token)
    {
        try
        {
            if (!IsCacheFile(Path.GetFileName(file)) || !Directory.Exists(cache)) return null;
            using var chain = new DirectoryChain(cache);
            using var handle = OpenEntry(file, directory: false);
            if (!IsPlain(handle, directory: false)) return null;
            if (RandomAccess.GetLength(handle) > Limit || File.GetLastWriteTimeUtc(handle) <= DateTime.UtcNow.AddDays(-30))
                return null;
            using var stream = new FileStream(handle, FileAccess.Read);
            var stored = await JsonSerializer.DeserializeAsync<Stored>(stream, cancellationToken: token).ConfigureAwait(false);
            return stored is { Original: not null } ? stored : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    // Disk writes and manual cleanup run on workers. A lookup started before a clear
    // may still supply the current line, but must not put the old entry back on disk.
    internal void Store(string file, Stored value, long generation, CancellationToken token)
    {
        lock (cacheLock)
        {
            token.ThrowIfCancellationRequested();
            if (generation != cacheGeneration || !IsCacheFile(Path.GetFileName(file))) return;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            if (bytes.Length > Limit) return;
            string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool tmpCreated = false;
            try
            {
                using var parent = new DirectoryChain(Path.GetDirectoryName(cache)!);
                Directory.CreateDirectory(cache);
                using var directory = OpenEntry(cache, directory: true);
                if (!IsPlain(directory, directory: true)) throw new IOException("缓存目录指向其他位置");
                if (File.Exists(file))
                {
                    using var existing = OpenEntry(file, directory: false);
                    if (!IsPlain(existing, directory: false)) throw new IOException("缓存文件指向其他位置");
                }
                File.WriteAllBytes(tmp, bytes);
                tmpCreated = true;
                File.Move(tmp, file, true);
                tmpCreated = false;
                foreach (var old in new DirectoryInfo(cache).EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                    .Where(f => IsCacheFile(f.Name) && (f.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(256))
                    old.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally
            {
                if (tmpCreated)
                    try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    public int ClearCache()
    {
        lock (cacheLock)
        {
            Interlocked.Increment(ref cacheGeneration);
            int count = 0;
            try
            {
                _ = File.GetAttributes(cache);
                using var chain = new DirectoryChain(cache);
                foreach (var file in new DirectoryInfo(cache).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                {
                    if (!IsCacheFile(file.Name, includeTemp: true)) continue;
                    if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                    file.Delete();
                    count++;
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            return count;
        }
    }

    internal static bool IsQqMusicApp(string? app) =>
        !string.IsNullOrEmpty(app) && app.Contains("QQMusic", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNeteaseApp(string? app) =>
        !string.IsNullOrEmpty(app) &&
        (app.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) ||
         app.Contains("netease", StringComparison.OrdinalIgnoreCase));

    private async Task<JsonDocument?> Fetch(string url, CancellationToken token, string? postJson = null, string? referer = null)
    {
        var uri = new Uri(url);
        await requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (backoff.TryGetValue(uri.Host, out var until) && DateTimeOffset.UtcNow < until) return null;
            var delay = TimeSpan.FromMilliseconds(650) - Stopwatch.GetElapsedTime(lastRequest);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
            lastRequest = Stopwatch.GetTimestamp();
            using var request = new HttpRequestMessage(postJson == null ? HttpMethod.Get : HttpMethod.Post, uri);
            if (referer != null) request.Headers.Referrer = new Uri(referer);
            if (postJson != null) request.Content = new StringContent(postJson, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            if ((int)response.StatusCode == 429)
            {
                var retry = response.Headers.RetryAfter;
                backoff[uri.Host] = retry?.Date ?? DateTimeOffset.UtcNow + (retry?.Delta ?? TimeSpan.FromMinutes(1));
            }
            if (!response.IsSuccessStatusCode) return null;
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        }
        finally { requests.Release(); }
    }

    private static string Text(JsonElement obj, string field) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool Match(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string BaseTitle(string raw)
    {
        string s = raw.Trim();
        int cut = s.IndexOfAny(['〜', '～', '(', '（', '【', '[']);
        if (cut > 0) s = s[..cut].TrimEnd();
        int dash = s.LastIndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 && PureRemasterTag.IsMatch(s[(dash + 3)..].Trim()) ? s[..dash].TrimEnd() : s;
    }

    private sealed class ArtistNames
    {
        public string Primary { get; private set; } = "";
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Annotated { get; private set; }

        public ArtistNames(string raw)
        {
            var parents = new Stack<(char Closing, StringBuilder Text)>();
            var text = new StringBuilder();
            void FinishName()
            {
                string name = text.ToString().Trim();
                text.Clear();
                if (name.Length == 0) return;
                Names.Add(name);
                if (parents.Count == 0 && Primary.Length == 0) Primary = name;
            }

            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                char closing = c switch { '(' => ')', '（' => '）', '[' => ']', '【' => '】', _ => '\0' };
                if (closing != '\0')
                {
                    Annotated = true;
                    parents.Push((closing, text));
                    text = new();
                }
                else if (parents.TryPeek(out var parent) && c == parent.Closing)
                {
                    FinishName();
                    text = parents.Pop().Text;
                }
                else if (c is '/' or '／' or '、' or ',' or '，' or '&' or '＆')
                    FinishName();
                else if ((text.Length == 0 || char.IsWhiteSpace(raw[i - 1])) &&
                         (raw.AsSpan(i).StartsWith("feat.", StringComparison.OrdinalIgnoreCase) ||
                          raw.AsSpan(i).StartsWith("ft.", StringComparison.OrdinalIgnoreCase)))
                {
                    FinishName();
                    i = raw.IndexOf('.', i);
                }
                else text.Append(c);
            }
            // Truncated or malformed metadata can still be queried literally.
            if (parents.Count != 0)
            {
                Names.Clear();
                Primary = raw.Trim();
                Names.Add(Primary);
            }
            else FinishName();
        }
    }

    private static IEnumerable<(string Title, string Artist)> Searches(Track track, ArtistNames artist, bool lrclib)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) yield break;
        yield return (track.Title, track.Artist);
        string title = BaseTitle(track.Title);
        bool hasSubtitle = !Match(title, track.Title);
        if (artist.Primary.Length == 0 || (!lrclib && !artist.Annotated && !hasSubtitle)) yield break;
        if (!Match(track.Artist, artist.Primary)) yield return (track.Title, artist.Primary);
        if (hasSubtitle) yield return (title, artist.Primary);
    }

    private static readonly char[] SuffixSeparators =
        ['(', ')', '（', '）', '[', ']', '【', '】', '|', '｜', '│', '丨', '〜', '～'];

    private static readonly Regex PureRemasterTag = new(
        @"^(?:[12][0-9]{3}\s+)?(?:digital\s+)?remaster(?:ed)?(?:\s+[12][0-9]{3}|\s+ver(?:sion)?)?$",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsFeatTag(string token) =>
        (token.StartsWith("feat.", StringComparison.Ordinal) ||
         token.StartsWith("ft.", StringComparison.Ordinal) ||
         token.StartsWith("feat ", StringComparison.Ordinal) ||
         token.StartsWith("ft ", StringComparison.Ordinal) ||
         token.StartsWith("featuring ", StringComparison.Ordinal)) && !VersionQualifier.IsMatch(token);

    private static bool IsIgnorableTitleTag(string token) => token is
        "典藏" or "典藏版" or "臻品母带" or "臻品音质" or "臻品全景声" or
        "母带" or "母带版" or "数字母带" or "全景声" or "杜比全景声" or "dolby atmos" or
        "hi-res" or "hires" or "sq" or "hq" or "无损"
        || IsFeatTag(token) || PureRemasterTag.IsMatch(token);

    private static string NormalizeSuffixToken(ReadOnlySpan<char> raw)
    {
        raw = raw.Trim();
        if (raw.IsEmpty) return "";
        var sb = new StringBuilder(raw.Length);
        bool space = false;
        foreach (char c in raw)
        {
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) space = true;
                continue;
            }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(char.ToLowerInvariant(c));
        }
        string token = sb.ToString();
        if (token.EndsWith("ver.", StringComparison.Ordinal)) token = token[..^1];
        if (token is "live版" or "live 版") token = "live";
        return IsIgnorableTitleTag(token) ? "" : token;
    }

    private static string CanonicalSuffix(string raw, string baseTitle)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length <= baseTitle.Length) return "";
        string tail = trimmed[baseTitle.Length..].TrimStart();
        if (tail.StartsWith("- ", StringComparison.Ordinal)) tail = tail[2..];
        var parts = tail.Split(SuffixSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        var tokens = new List<string>(Math.Min(parts.Length, 16));
        foreach (string part in parts)
        {
            string norm = NormalizeSuffixToken(part);
            if (norm.Length > 0 && !tokens.Contains(norm, StringComparer.Ordinal))
                tokens.Add(norm);
            if (tokens.Count >= 16) break;
        }
        return tokens.Count == 0 ? "" : string.Join("|", tokens);
    }

    private static bool EquivalentTitle(string a, string b)
    {
        if (a.Length > 512 || b.Length > 512) return false;
        if (Match(a, b)) return true;
        string baseA = BaseTitle(a);
        if (!Match(baseA, BaseTitle(b))) return false;
        return CanonicalSuffix(a, baseA) == CanonicalSuffix(b, BaseTitle(b));
    }

    // A base-title search can return several recordings with identical durations.
    // Use it to find candidates, then check the original SMTC title.
    internal static bool CompatibleTitle(string requested, string candidate)
    {
        if (requested.Length > 512 || candidate.Length > 512) return false;
        if (Match(requested, candidate)) return true;
        string baseReq = BaseTitle(requested);
        string baseCand = BaseTitle(candidate);
        if (!Match(baseReq, baseCand)) return false;
        string reqSuffix = CanonicalSuffix(requested, baseReq);
        string candSuffix = CanonicalSuffix(candidate, baseCand);
        if (reqSuffix == candSuffix) return true;
        if (reqSuffix.Length != 0 && candSuffix.Length != 0) return false;
        string annotated = reqSuffix.Length != 0 ? reqSuffix : candSuffix;
        return !VersionQualifier.IsMatch(annotated);
    }

    private static readonly Regex VersionQualifier = new(
        @"\b(ver(sion)?|chinese|korean|japanese|english|mandarin|cantonese|chn?|cn|kr|kor|jp|jpn|en|eng|live|remix|mix|edit|acoustic|instrumental|inst|remaster(ed)?|demo|karaoke)\b|[版語语]|버전|バージョン",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string LrclibQuery(string title, string artist) => "track_name=" + Uri.EscapeDataString(title) +
        (string.IsNullOrWhiteSpace(artist) ? "" : "&artist_name=" + Uri.EscapeDataString(artist));

    private async Task<Stored?> FromLrclib(Track track, double duration, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) return null;
        if (track.Album.Length != 0 && duration > 0 && !string.IsNullOrWhiteSpace(track.Artist))
        {
            string query = LrclibQuery(track.Title, track.Artist);
            using var exact = await Fetch($"https://lrclib.net/api/get?{query}&album_name={Uri.EscapeDataString(track.Album)}&duration={(int)Math.Round(duration)}", token).ConfigureAwait(false);
            if (exact != null && Match(Text(exact.RootElement, "trackName"), track.Title) &&
                Match(Text(exact.RootElement, "artistName"), track.Artist) && LrclibEntry(exact.RootElement) is { } hit) return hit;
        }
        foreach (var (title, artist) in Searches(track, new(track.Artist), lrclib: true))
        {
            using var list = await Fetch("https://lrclib.net/api/search?" + LrclibQuery(title, artist), token).ConfigureAwait(false);
            if (list?.RootElement.ValueKind != JsonValueKind.Array) return null;
            if (SelectLrclib(list.RootElement, track, duration, artist, !Match(title, track.Title)) is { } hit) return hit;
        }
        return null;
    }

    internal static Stored? SelectLrclib(JsonElement songs, Track track, double duration,
                                          string? queryArtist = null, bool allowBase = false)
    {
        string artist = queryArtist ?? track.Artist;
        bool hasArtist = !string.IsNullOrWhiteSpace(artist);
        var wantedArtists = hasArtist ? new ArtistNames(artist) : null;
        bool MatchesLrclibArtist(string candidateArtist) =>
            !hasArtist || Match(candidateArtist, artist) ||
            (wantedArtists!.Names.Count > 0 && wantedArtists.Names.Overlaps(new ArtistNames(candidateArtist).Names));
        var candidates = songs.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.Object && MatchesLrclibArtist(Text(x, "artistName")))
            .Select(x =>
            {
                string name = Text(x, "trackName");
                bool exact = Match(name, track.Title);
                return (Song: x, Exact: exact, Equivalent: exact || EquivalentTitle(name, track.Title),
                    ExactArtist: !hasArtist || Match(Text(x, "artistName"), artist), Delta: DurationDelta(x, duration, 1));
            })
            .Where(c => (c.Equivalent || (allowBase && CompatibleTitle(track.Title, Text(c.Song, "trackName")))) &&
                        (c.Delta <= 4 || (c.Equivalent && hasArtist && c.Delta <= 15)))
            .OrderBy(c => c.Delta <= 4 ? 0 : c.Delta)
            .ThenByDescending(c => c.Exact)
            .ThenByDescending(c => c.Equivalent)
            .ThenByDescending(c => c.ExactArtist)
            .ThenByDescending(c => Match(Text(c.Song, "albumName"), track.Album));
        return candidates.Select(c => LrclibEntry(c.Song)).FirstOrDefault(hit => hit != null);
    }

    private static double DurationDelta(JsonElement song, double duration, double unitsPerSecond, string field = "duration")
    {
        if (duration <= 0) return 0;
        return song.TryGetProperty(field, out var d) && d.ValueKind == JsonValueKind.Number &&
               d.TryGetDouble(out var value) && value > 0
            ? Math.Abs(value / unitsPerSecond - duration) : double.PositiveInfinity;
    }

    private static Stored? LrclibEntry(JsonElement item)
    {
        bool instrumental = item.TryGetProperty("instrumental", out var i) && i.ValueKind == JsonValueKind.True;
        string lyrics = Text(item, "syncedLyrics");
        return lyrics.Length > 0 || instrumental ? new(lyrics, null, instrumental) : null;
    }

    private static bool HasUsableLyrics(Stored stored, CancellationToken token) =>
        stored.Instrumental || Lrc.Parse("", stored.Original, null, token) is { Lines.Length: > 0 } or { Instrumental: true };

    private async Task<Stored?> FromNetEase(Track track, double duration, CancellationToken token)
    {
        if (long.TryParse(track.Id, NumberStyles.None, CultureInfo.InvariantCulture, out long exactId) && exactId > 0)
        {
            var direct = await FetchNetEaseLyric(exactId, token).ConfigureAwait(false);
            if (direct != null && HasUsableLyrics(direct, token)) return direct;
        }
        var names = new ArtistNames(track.Artist);
        foreach (var (title, artist) in Searches(track, names, lrclib: false))
        {
            string query = Uri.EscapeDataString((title + " " + artist).Trim());
            using var search = await Fetch($"https://music.163.com/api/search/get/web?type=1&limit={NetEaseLimit}&s=" + query, token).ConfigureAwait(false);
            if (search?.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!search.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("songs", out var songs) ||
                songs.ValueKind != JsonValueKind.Array) continue;
            var ids = NetEaseCandidates(songs, track, duration, names).Distinct().ToArray();
            if (ids.Length == 0) continue;
            foreach (long id in ids)
            {
                var fetched = await FetchNetEaseLyric(id, token).ConfigureAwait(false);
                if (fetched != null && HasUsableLyrics(fetched, token)) return fetched;
            }
            break;
        }
        return null;
    }

    private const int NetEaseLimit = 12;

    private static bool ArtistMatches(JsonElement artist, ArtistNames wanted)
    {
        bool Matches(string value) => wanted.Names.Contains(value.Trim()) ||
                                      wanted.Names.Overlaps(new ArtistNames(value).Names);
        if (artist.ValueKind != JsonValueKind.Object) return false;
        if (Matches(Text(artist, "name"))) return true;
        foreach (var field in new[] { "alias", "trans" })
        {
            if (!artist.TryGetProperty(field, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String && Matches(value.GetString()!)) return true;
            if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(
                    x => x.ValueKind == JsonValueKind.String && Matches(x.GetString()!))) return true;
        }
        return false;
    }

    internal static IEnumerable<long> NetEaseCandidates(JsonElement songs, Track track, double duration) =>
        NetEaseCandidates(songs, track, duration, new ArtistNames(track.Artist));

    private static IEnumerable<long> NetEaseCandidates(JsonElement songs, Track track, double duration, ArtistNames wanted)
    {
        long? closest = null;
        double best = double.PositiveInfinity;
        bool hasArtist = !string.IsNullOrWhiteSpace(track.Artist);
        var equivalentMatches = new List<long>();
        var baseMatches = new List<long>();
        foreach (var song in songs.EnumerateArray().Take(NetEaseLimit))
        {
            string name = Text(song, "name");
            if (name.Length == 0 || !CompatibleTitle(track.Title, name)) continue;
            if (!song.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array) continue;
            if (hasArtist && !artists.EnumerateArray().Any(a => ArtistMatches(a, wanted))) continue;
            if (!song.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long songId)) continue;
            double delta = DurationDelta(song, duration, 1000);
            bool exact = Match(name, track.Title);
            bool equivalent = exact || EquivalentTitle(name, track.Title);
            if (delta <= 5)
            {
                if (exact) yield return songId;
                else if (equivalent) equivalentMatches.Add(songId);
                else baseMatches.Add(songId);
            }
            else if (hasArtist && equivalent && delta <= 15 && delta < best)
            {
                best = delta;
                closest = songId;
            }
        }
        foreach (long id in equivalentMatches) yield return id;
        foreach (long id in baseMatches) yield return id;
        if (closest.HasValue) yield return closest.Value;
    }

    private async Task<Stored?> FetchNetEaseLyric(long songId, CancellationToken token)
    {
        using var doc = await Fetch($"https://music.163.com/api/song/lyric?id={songId}&lv=-1&tv=-1", token).ConfigureAwait(false);
        if (doc == null) return null;
        var root = doc.RootElement;
        if (root.TryGetProperty("nolyric", out var none) && none.ValueKind == JsonValueKind.True)
            return new("", null, true);
        if (root.TryGetProperty("lrc", out var lrc) && Text(lrc, "lyric") is { Length: > 0 } lyric)
            return new(lyric, root.TryGetProperty("tlyric", out var zh) ? Text(zh, "lyric") : null, false);
        return null;
    }

    private const string QqMusicReferer = "https://y.qq.com/";

    private async Task<Stored?> FromQqMusic(Track track, double duration, CancellationToken token)
    {
        var names = new ArtistNames(track.Artist);
        foreach (var (title, artist) in Searches(track, names, lrclib: false))
        {
            string payload = JsonSerializer.Serialize(new
            {
                req = new
                {
                    module = "music.search.SearchCgiService",
                    method = "DoSearchForQQMusicDesktop",
                    param = new { num_per_page = NetEaseLimit, page_num = 1, query = (title + " " + artist).Trim(), search_type = 0 },
                },
            });
            using var search = await Fetch("https://u.y.qq.com/cgi-bin/musicu.fcg", token, payload, QqMusicReferer).ConfigureAwait(false);
            if (search?.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!search.RootElement.TryGetProperty("req", out var req) || req.ValueKind != JsonValueKind.Object ||
                !req.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object ||
                !body.TryGetProperty("song", out var songObj) || songObj.ValueKind != JsonValueKind.Object ||
                !songObj.TryGetProperty("list", out var songs) || songs.ValueKind != JsonValueKind.Array) continue;
            var mids = QqMusicCandidates(songs, track, duration, names).Distinct(StringComparer.Ordinal).ToArray();
            if (mids.Length == 0) continue;
            foreach (string mid in mids)
            {
                var fetched = await FetchQqMusicLyric(mid, token).ConfigureAwait(false);
                if (fetched != null && HasUsableLyrics(fetched, token)) return fetched;
            }
            break;
        }
        return null;
    }

    private static bool ValidMid(string mid) =>
        mid.Length is > 0 and <= 32 && mid.All(char.IsAsciiLetterOrDigit);

    internal static IEnumerable<string> QqMusicCandidates(JsonElement songs, Track track, double duration) =>
        QqMusicCandidates(songs, track, duration, new ArtistNames(track.Artist));

    private static IEnumerable<string> QqMusicCandidates(JsonElement songs, Track track, double duration, ArtistNames wanted)
    {
        string? closest = null;
        double best = double.PositiveInfinity;
        bool hasArtist = !string.IsNullOrWhiteSpace(track.Artist);
        var equivalentMatches = new List<string>();
        var baseMatches = new List<string>();
        foreach (var song in songs.EnumerateArray().Take(NetEaseLimit))
        {
            string name = Text(song, "title");
            if (name.Length == 0) name = Text(song, "name");
            if (name.Length == 0 || !CompatibleTitle(track.Title, name)) continue;
            if (!song.TryGetProperty("singer", out var singers) || singers.ValueKind != JsonValueKind.Array) continue;
            if (hasArtist && !singers.EnumerateArray().Any(a => ArtistMatches(a, wanted))) continue;
            string mid = Text(song, "mid");
            if (!ValidMid(mid)) continue;
            double delta = DurationDelta(song, duration, 1, "interval");
            bool exact = Match(name, track.Title);
            bool equivalent = exact || EquivalentTitle(name, track.Title);
            if (delta <= 5)
            {
                if (exact) yield return mid;
                else if (equivalent) equivalentMatches.Add(mid);
                else baseMatches.Add(mid);
            }
            else if (hasArtist && equivalent && delta <= 15 && delta < best)
            {
                best = delta;
                closest = mid;
            }
        }
        foreach (string mid in equivalentMatches) yield return mid;
        foreach (string mid in baseMatches) yield return mid;
        if (closest != null) yield return closest;
    }

    private static string DecodeBase64Utf8(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > Limit * 4 / 3 + 16) return "";
        byte[] bytes = new byte[(encoded.Length * 3 + 3) / 4];
        return Convert.TryFromBase64String(encoded, bytes, out int written)
            ? Encoding.UTF8.GetString(bytes, 0, written)
            : "";
    }

    private async Task<Stored?> FetchQqMusicLyric(string mid, CancellationToken token)
    {
        using var doc = await Fetch($"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={mid}&format=json&g_tk=5381",
            token, referer: QqMusicReferer).ConfigureAwait(false);
        if (doc == null) return null;
        var root = doc.RootElement;
        if (root.TryGetProperty("retcode", out var ret) && ret.ValueKind == JsonValueKind.Number &&
            ret.TryGetInt32(out int code) && code != 0) return null;
        string lyric = DecodeBase64Utf8(Text(root, "lyric"));
        if (lyric.Length == 0) return null;
        string trans = DecodeBase64Utf8(Text(root, "trans"));
        return new(lyric, string.IsNullOrWhiteSpace(trans) ? null : trans, false);
    }

    public void Dispose() { http.Dispose(); requests.Dispose(); }
}
