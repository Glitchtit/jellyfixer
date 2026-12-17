namespace Jellyfin.Plugin.JellyFixer.Tests;

public class MediaProbeTests
{
    private static MediaFacts File(double minutes = 100, string?[]? audio = null, string?[]? subtitles = null, string? error = null, string[]? decode = null, string[]? files = null) => new(
        error, minutes * 60, "h264", [.. (audio ?? ["en"]).Select(T)], [.. (subtitles ?? []).Select(T)], [.. files ?? []], [.. decode ?? []]);

    private static Track T(string? language) => new("x", language, null, 2, false, false);

    private static string? Verify(MediaFacts file, string[]? audio = null, string[]? subtitles = null, double expected = 100) =>
        MediaProbe.Verify(file, [expected * 60, 0], audio ?? ["en"], subtitles ?? []);

    [Theory]
    [InlineData(91, true)]
    [InlineData(109, true)]
    [InlineData(80, false)]
    public void Runtime_within_10_percent_passes(double minutes, bool ok) => Assert.Equal(ok, Verify(File(minutes)) is null);

    [Fact]
    public void Runtime_like_the_old_file_passes_when_metadata_is_off() =>
        Assert.Null(MediaProbe.Verify(File(50), [60 * 60, 51 * 60], ["en"], []));

    [Fact]
    public void Unknown_runtime_passes() => Assert.Null(Verify(File(80), expected: 0));

    [Fact]
    public void Missing_required_language_fails()
    {
        Assert.NotNull(Verify(File(audio: ["de"])));
        Assert.NotNull(Verify(File(), subtitles: ["sv"]));
        Assert.Null(Verify(File(files: ["Film.sv.srt"]), subtitles: ["sv"]));
    }

    [Fact]
    public void Untagged_tracks_do_not_fail() => Assert.Null(Verify(File(audio: [null], subtitles: [null]), subtitles: ["sv"]));

    [Fact]
    public void Unreadable_broken_and_silent_files_fail()
    {
        Assert.NotNull(Verify(File(error: "moov atom not found")));
        Assert.NotNull(Verify(File(decode: ["at 10 s: broken"])));
        Assert.NotNull(Verify(File(audio: []), audio: []));
    }
}
