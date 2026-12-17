using System.Net;

namespace Jellyfin.Plugin.JellyFixer.Tests;

public class ArrClientTests
{
    private static readonly HashSet<string> None = [];
    private readonly World _world = new();

    private static ArrMatch Film { get; } = new(1, [], 1, "/data/media/Films/Film (2020)/Film (2020).mkv", 100, "English", "ORIGINAL");

    private static object EpisodeRelease(string title, int[] episodes, bool pack = false, int series = 7) => new
    {
        guid = title, indexerId = 1, title, fullSeason = pack, mappedSeriesId = series, mappedEpisodeInfo = episodes.Select(id => new { id }), rejections = Array.Empty<string>()
    };

    [Fact]
    public async Task Match_needs_same_file_name()
    {
        Assert.Equal(1, (await _world.Clients.Arr(true).MatchAsync("5", World.MoviePath, default))!.FileId);
        Assert.Null(await _world.Clients.Arr(true).MatchAsync("5", "/data/movies/Film (2020)/Other.mkv", default));
        Assert.Null(await _world.Clients.Arr(true).MatchAsync("5", "/data/movies/Elsewhere/Film (2020).mkv", default));
    }

    [Fact]
    public async Task Match_finds_every_episode_in_the_file()
    {
        var match = await _world.Clients.Arr(false).MatchAsync("9", "/data/tvshows/Show/S01/Show - S01E02-E03.mkv", default);

        Assert.Equal([12, 13], match!.EpisodeIds);
        Assert.Equal(80, match.RuntimeMinutes);
    }

    [Fact]
    public async Task Releases_drop_packs_other_titles_and_real_rejections()
    {
        _world.Releases =
        [
            World.Release("ok", ["Existing file meets cutoff: WEBDL-1080p"]), World.Release("cam", ["CAM is not wanted in profile"]), World.Release("other movie", movie: 2),
            World.Release("both", ["Existing file meets cutoff: WEBDL-1080p", "Contains these ignored terms: GERMAN"]), World.Release("TRIED")
        ];
        Assert.Equal("ok", Assert.Single(await _world.Clients.Arr(true).ReleasesAsync(Film, new HashSet<string> { "TRIED" }, 40, default)).Title);
    }

    [Fact]
    public async Task Releases_must_cover_every_episode_in_the_file()
    {
        _world.Releases = [EpisodeRelease("one", [12]), EpisodeRelease("both", [12, 13]), EpisodeRelease("three", [12, 13, 14]), EpisodeRelease("pack", [12, 13], pack: true), EpisodeRelease("other show", [12, 13], series: 8)];
        var releases = await _world.Clients.Arr(false).ReleasesAsync(new ArrMatch(7, [12, 13], 22, "/x", 80, null, null), None, 40, default);

        Assert.Equal("both", Assert.Single(releases).Title);
    }

    [Theory]
    [InlineData("Not an upgrade for existing movie file", null)]
    [InlineData("Not a Custom Format upgrade for existing movie file", null)]
    [InlineData("Movie title mismatch", "Movie title mismatch")]
    public async Task Import_only_when_every_refusal_is_not_an_upgrade(string refusal, string? expected)
    {
        _world.Preview = [World.Previewed(refusal), World.Previewed("Sample")];

        Assert.Equal(expected, await _world.Clients.Arr(true).ImportAsync(Film, "D1", false, default));
        Assert.Equal(expected is null ? 1 : 0, _world.Http.Writes.Count());
    }

    [Fact]
    public async Task Import_refuses_files_for_another_title()
    {
        _world.Preview = [World.Previewed("Not an upgrade for existing movie file", movie: 2)];

        Assert.NotNull(await _world.Clients.Arr(true).ImportAsync(Film, "D1", true, default));
        Assert.Empty(_world.Http.Writes);
    }

    [Fact]
    public async Task Accepted_files_are_left_to_the_normal_import_at_first()
    {
        _world.Preview = [World.Previewed(null)];

        Assert.NotNull(await _world.Clients.Arr(true).ImportAsync(Film, "D1", false, default));
        Assert.Null(await _world.Clients.Arr(true).ImportAsync(Film, "D1", true, default));
    }

    [Fact]
    public async Task Remove_blocklists_without_research()
    {
        await _world.Clients.Arr(true).RemoveAsync([new QueueEntry(5, "D", "t", false, string.Empty)], default);
        var (call, body) = Assert.Single(_world.Http.Calls);

        Assert.Equal("DELETE /api/v3/queue/bulk?removeFromClient=true&blocklist=true&skipRedownload=true", call);
        Assert.Equal("{\"ids\":[5]}", body);
    }

    [Theory]
    [InlineData(11, 21, false)] // came with episode 14 in a pack
    [InlineData(12, 22, true)] // exactly the two reported episodes
    public async Task Pack_releases_are_not_marked_failed(int episode, int file, bool marked)
    {
        var match = new ArrMatch(7, file == 22 ? [12, 13] : [episode], file, "/x", 40, null, null);

        Assert.Equal(marked, await _world.Clients.Arr(false).MarkFailedAsync(match, file, default));
        Assert.Equal(marked ? ["POST /api/v3/history/failed/89"] : [], _world.Http.Writes);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, Failure.Refused)]
    [InlineData(HttpStatusCode.BadGateway, Failure.Broken)]
    public async Task Errors_never_contain_the_key(HttpStatusCode code, Failure failure)
    {
        _world.Override = _ => code;
        var error = await Assert.ThrowsAsync<ServiceException>(() => _world.Clients.Arr(true).VersionAsync(default));

        Assert.Equal(failure, error.Failure);
        Assert.DoesNotContain("SECRET", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("http://", error.Message, StringComparison.Ordinal);
    }
}
