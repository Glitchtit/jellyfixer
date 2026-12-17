using System.Net;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyFixer.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.JellyFixer.Tests;

public sealed class SeerrSyncTests : IDisposable, IMediaCatalog
{
    private readonly TempStore _temp = new();
    private readonly PluginConfiguration _config = new() { DryRun = false, SeerrUrl = "http://seerr", SeerrKey = "SECRET" };
    private readonly List<JsonObject> _issues = [];
    private readonly FakeHttp _http;
    private readonly SeerrSync _sync;
    private HttpStatusCode? _writes;

    public SeerrSyncTests()
    {
        _http = new FakeHttp((request, _) => request.Method == HttpMethod.Get ? new { results = _issues } : _writes is { } code ? code : null);
        _sync = new SeerrSync(_temp.Store, this, new ServiceClients(new HttpClient(_http), () => _config), () => _config, NullLogger<SeerrSync>.Instance);
    }

    private Report Report => Assert.Single(_temp.Store.All());

    public void Dispose() => _temp.Dispose();

    Report? IMediaCatalog.Find(SeerrIssue issue) => issue.MovieTmdb == 404 ? null : new Report
    {
        Key = issue.MovieTmdb is { } id ? $"movie:{id}" : $"episode:{issue.SeriesTvdb}:{issue.Season}:{issue.Episode}", Title = "T", IsMovie = issue.MovieTmdb is not null
    };

    bool IMediaCatalog.IsPlaying(string path) => false;

    void IMediaCatalog.Rescan(params string[] paths)
    {
    }

    Task IMediaCatalog.TellOwnerAsync(Report report, string reason, CancellationToken ct) => Task.CompletedTask;

    private static JsonObject Issue(int id, int type = 3, string media = "movie", int season = 0, int episode = 0, int title = 5) => new()
    {
        ["id"] = id, ["issueType"] = type, ["status"] = 1, ["problemSeason"] = season, ["problemEpisode"] = episode,
        ["media"] = new JsonObject { ["mediaType"] = media, ["tmdbId"] = title, ["tvdbId"] = media == "tv" ? title + 1 : null },
        ["createdBy"] = new JsonObject { ["displayName"] = "eva" },
        ["comments"] = new JsonArray(new JsonObject { ["id"] = 9, ["message"] = "later" }, new JsonObject { ["id"] = 8, ["message"] = " out of sync " })
    };

    private Task Run() => _sync.RunAsync(default);

    private void End(ReportStatus status) => _temp.Store.Update(Report.Id, r => r.Status = status);

    [Fact]
    public async Task Open_issue_becomes_one_report()
    {
        _issues.Add(Issue(1));
        await Run();
        await Run();

        Assert.Equal(("movie:5", ProblemKind.Subtitles, "eva (Seerr)"), (Report.Key, Report.Kind, Report.User));
        Assert.Equal(["out of sync"], Report.Notes);
        Assert.Empty(_http.Writes);
    }

    [Fact]
    public async Task Only_single_files_are_taken()
    {
        _issues.AddRange([Issue(1, type: 4), Issue(2, media: "tv", season: 2), Issue(3, title: 404), Issue(4, media: "tv", season: 2, episode: 3)]);
        await Run();

        Assert.Equal("episode:6:2:3", Report.Key);
    }

    [Theory]
    [InlineData(ReportStatus.Fixed, true)]
    [InlineData(ReportStatus.SubtitlesReplaced, true)]
    [InlineData(ReportStatus.NeedsOwner, false)]
    public async Task Ending_is_told_once_and_resolved_only_when_fixed(ReportStatus status, bool resolved)
    {
        _issues.Add(Issue(1));
        await Run();
        End(status);
        await Run();
        if (resolved)
        {
            _issues.Clear();
        }

        await Run();
        Assert.Equal(resolved ? ["POST /api/v1/issue/1/comment", "POST /api/v1/issue/1/resolved"] : ["POST /api/v1/issue/1/comment"], _http.Writes);
        Assert.Single(_temp.Store.All());
    }

    [Fact]
    public async Task Failed_resolve_is_retried_without_new_comments_or_repairs()
    {
        _issues.Add(Issue(1));
        await Run();
        End(ReportStatus.Fixed);
        _writes = HttpStatusCode.InternalServerError;
        await Run();
        await Run();
        _writes = null;
        await Run();

        Assert.Single(_http.Writes, w => w.EndsWith("comment", StringComparison.Ordinal));
        Assert.Empty(Report.SeerrIssues);
    }

    [Theory]
    [InlineData(ReportStatus.Fixed)]
    [InlineData(ReportStatus.NeedsOwner)]
    public async Task Reopened_issue_is_a_new_report(ReportStatus status)
    {
        _issues.Add(Issue(1));
        await Run();
        End(status);
        await Run();
        _issues.Clear();
        await Run();
        _issues.Add(Issue(1));
        await Run();

        Assert.Equal([status, ReportStatus.Queued], _temp.Store.All().Select(r => r.Status));
    }

    [Theory]
    [InlineData(ReportStatus.Queued, false, ReportStatus.Cancelled)]
    [InlineData(ReportStatus.Downloading, false, ReportStatus.Downloading)]
    [InlineData(ReportStatus.Queued, true, ReportStatus.Queued)]
    public async Task Closed_issue_cancels_only_a_waiting_report_nobody_else_made(ReportStatus before, bool button, ReportStatus after)
    {
        if (button)
        {
            _temp.Store.Add(new Report { Key = "movie:5" });
        }

        _issues.Add(Issue(1));
        await Run();
        End(before);
        _issues.Clear();
        await Run();

        Assert.Equal(after, Report.Status);
    }

    [Fact]
    public async Task Dry_run_writes_nothing_to_seerr()
    {
        _issues.Add(Issue(1));
        await Run();
        End(ReportStatus.Fixed);
        _config.DryRun = true;
        await Run();

        Assert.Empty(_http.Writes);
    }

    [Fact]
    public async Task Full_list_never_cancels()
    {
        _issues.Add(Issue(1));
        await Run();
        _issues.Clear();
        _issues.AddRange(Enumerable.Range(100, 100).Select(i => Issue(i, type: 4)));
        await Run();

        Assert.Equal(ReportStatus.Queued, Report.Status);
    }

    [Fact]
    public async Task Outage_changes_nothing()
    {
        _issues.Add(Issue(1));
        await Run();
        var down = new SeerrSync(_temp.Store, this, new ServiceClients(new HttpClient(new FakeHttp((_, _) => HttpStatusCode.BadGateway)), () => _config), () => _config, NullLogger<SeerrSync>.Instance);
        await down.RunAsync(default);

        Assert.Equal(ReportStatus.Queued, Report.Status);
        Assert.Equal([1], Report.SeerrIssues);
    }
}
