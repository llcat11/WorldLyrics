namespace WorldLyrics.Media;

internal sealed record Track(string App, string Title, string Artist, string Album, string Id = "");
internal sealed record Playback(Track? Track, bool Playing, double Base, double Duration,
                                double Rate, long Stamp, string Status, long Revision)
{
    public static Playback Idle(string status) => new(null, false, 0, 0, 1, 0, status, 0);
    public double Position => Math.Clamp(Base + (Playing ? Stopwatch.GetElapsedTime(Stamp).TotalSeconds * Rate : 0),
                                         0, Duration > 0 ? Duration : double.MaxValue);
}
