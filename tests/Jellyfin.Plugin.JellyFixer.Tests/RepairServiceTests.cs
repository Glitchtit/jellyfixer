using System.Net;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.JellyFixer.Tests;

public sealed class RepairServiceTests : IDisposable, IMediaCatalog, IMediaProbe, IRepairAgent
{
    private static readonly MediaFacts Healthy = new(null, 6000, "h264", [new Track("aac", "en", null, 2, true, false)], [], [], []);
    private readonly World _world = new();
    private readonly TempStore _temp = new();
    private readonly List<string> _told = [];
    private readonly List<string> _offered = [];
    private readonly Dictionary<string, MediaFacts> _files = [];
    private bool _playing;
    private bool _subtitleWritten;
    private int _decisions;

    /// <summary>Gets or sets what the agent does; by default it takes the first release.</summary>
    private Func<AgentRequest, List<Release>, Decision?> Choose { get; set; } = (_, r) => r.Count > 0 ? new Decision("because", Grab: r[0], Audio: ["en"]) : new Decision("nothing left");

    private Report Report => _temp.Store.All()[0];

    public void Dispose() => _temp.Dispose();

    Report? IMediaCatalog.Find(SeerrIssue issue) => null;

    bool IMediaCatalog.IsPlaying(string path) => _playing;

    void IMediaCatalog.Rescan(params string[] paths)
    {
    }

    Task IMediaCatalog.TellOwnerAsync(Report report, string reason, CancellationToken ct)
    {
        _told.Add($"{report.OriginalFile}: {reason}");
        return Task.CompletedTask;
    }

    Task<MediaFacts> IMediaProbe.InspectAsync(string path, CancellationToken ct) => Task.FromResult(_files.GetValueOrDefault(Path.GetFileName(path), Healthy));

    bool IMediaProbe.SubtitleWrittenSince(string videoPath, DateTime sinceUtc) => _subtitleWritten;

    async Task<Decision?> IRepairAgent.DecideAsync(AgentRequest request, CancellationToken ct)
    {
        _decisions++;
        var releases = await request.Releases(ct);
        _offered.Clear();
        _offered.AddRange(releases.Select(r => r.Title));
        return Choose(request, releases);
    }

    private void Add(string key = "movie:5", ProblemKind kind = ProblemKind.Audio) =>
        _temp.Store.Add(new Report { Key = key, Title = "Film", IsMovie = true, ProviderId = "5", Path = World.MoviePath, Kind = kind, User = "eva" });

    private Task Tick(double minutes = 1)
    {
        _world.Clock.Time += TimeSpan.FromMinutes(minutes);
        return new RepairService(_temp.Store, this, this, this, _world.Clients, null!, () => _world.Config, _world.Clock, NullLogger<RepairService>.Instance).TickAsync(default);
    }

    private async Task ImportNew(int id, string name, MediaFacts? facts = null, string download = "D5")
    {
        _world.Import(id, download);
        _files[name] = facts ?? Healthy;
        _world.MovieFile = (id, name);
        _world.Queue = [];
        await Tick();
    }

    [Fact]
    public async Task Grabs_then_verifies_then_fixed()
    {
        Add();
        await Tick();
        Assert.Equal(ReportStatus.Downloading, Report.Status);
        Assert.Equal("POST /api/v3/release", Assert.Single(_world.Http.Writes));

        _world.Queue = [World.Queued("GOOD")];
        await Tick();
        Assert.Equal(ReportStatus.Downloading, Report.Status);

        await ImportNew(2, "Film (2020) v2.mkv");
        Assert.Equal(ReportStatus.Fixed, Report.Status);
        Assert.Equal("/data/movies/Film (2020)/Film (2020) v2.mkv", Report.Path);
        Assert.Equal("POST /api/v3/history/failed/69", _world.Http.Writes.Last());
        Assert.Empty(_told);
    }

    [Fact]
    public async Task Dry_run_changes_nothing()
    {
        _world.Config.DryRun = true;
        Add();
        await Tick();
        await Tick();

        Assert.Empty(_world.Http.Writes);
        Assert.Equal(1, _decisions);
        Assert.Equal(ReportStatus.Queued, Report.Status);
        Assert.Contains("GOOD", Report.Steps[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_recycle_bin_forces_dry_run()
    {
        _world.RecycleBin = string.Empty;
        Add();
        await Tick();

        Assert.Empty(_world.Http.Writes);
        Assert.True(Report.DryRunDone);
    }

    [Fact]
    public async Task Dry_run_reports_run_once_live()
    {
        _world.Config.DryRun = true;
        Add();
        await Tick();
        _world.Config.DryRun = false;
        await Tick();

        Assert.Equal(ReportStatus.Downloading, Report.Status);
    }

    [Fact]
    public async Task Waits_while_playing()
    {
        _playing = true;
        Add();
        await Tick();
        Assert.Equal(0, _decisions);
        Assert.Null(Report.Started);

        _playing = false;
        await Tick();
        Assert.Equal(ReportStatus.Downloading, Report.Status);
    }

    [Fact]
    public async Task Eleventh_report_waits_for_tomorrow()
    {
        Choose = (_, _) => new Decision("can't");
        for (var i = 0; i < 11; i++)
        {
            Add($"movie:{i}");
        }

        await Tick();
        Assert.Equal(10, _decisions);

        await Tick(24 * 60);
        Assert.Equal(11, _decisions);
    }

    [Fact]
    public async Task Failed_check_leads_to_another_attempt()
    {
        Add();
        await Tick();
        await ImportNew(2, "short.mkv", Healthy with { Seconds = 600 });
        Assert.Equal(ReportStatus.Queued, Report.Status);

        await Tick();
        Assert.Equal(["BETTER"], _offered);
        Assert.Equal(ReportStatus.Downloading, Report.Status);

        await ImportNew(3, "fine.mkv");
        Assert.Equal(ReportStatus.Fixed, Report.Status);
        Assert.Equal([1, 2], Report.BadFileIds);
    }

    [Fact]
    public async Task Third_failure_goes_to_owner_and_names_old_file()
    {
        _world.Releases = [World.Release("A"), World.Release("B"), World.Release("C"), World.Release("D")];
        Add();
        for (var i = 2; i <= 4; i++)
        {
            await Tick();
            await ImportNew(i, $"bad{i}.mkv", Healthy with { Error = "broken" });
        }

        Assert.Equal(ReportStatus.NeedsOwner, Report.Status);
        Assert.Contains("Film (2020).mkv", Assert.Single(_told), StringComparison.Ordinal);
        await Tick();
        Assert.Equal(3, _world.Http.Writes.Count(w => w == "POST /api/v3/release"));
    }

    [Fact]
    public async Task Outage_does_not_use_an_attempt()
    {
        Add();
        _world.Override = c => c.Contains("/movie", StringComparison.Ordinal) ? HttpStatusCode.BadGateway : null;
        await Tick();
        await Tick();
        Assert.Empty(Report.Attempts);
        Assert.Single(Report.Steps, s => s.Text.Contains("502", StringComparison.Ordinal));

        _world.Override = null;
        await Tick(6);
        Assert.Equal(ReportStatus.Downloading, Report.Status);
    }

    [Fact]
    public async Task Grab_that_never_arrived_is_tried_again()
    {
        Add();
        _world.Override = c => c.StartsWith("POST", StringComparison.Ordinal) ? throw new HttpRequestException() : null;
        await Tick();
        Assert.Empty(Report.Attempts);
        Assert.Equal(ReportStatus.Queued, Report.Status);
    }

    [Fact]
    public async Task Grab_refused_by_radarr_uses_an_attempt()
    {
        Add();
        _world.Override = c => c.StartsWith("POST", StringComparison.Ordinal) ? HttpStatusCode.InternalServerError : null;
        await Tick();
        Assert.Contains("500", Assert.Single(Report.Attempts).Outcome, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resumes_download_after_restart()
    {
        Add();
        await Tick();
        _temp.Open();
        await ImportNew(2, "v2.mkv");

        Assert.Equal(ReportStatus.Fixed, Report.Status);
        Assert.Equal(1, _decisions);
    }

    [Fact]
    public async Task Twelve_hour_download_is_removed()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD")];
        await Tick(11 * 60);
        Assert.Equal(ReportStatus.Downloading, Report.Status);
        await Tick(61);

        Assert.Equal(ReportStatus.Queued, Report.Status);
        Assert.StartsWith("DELETE /api/v3/queue/bulk", _world.Http.Writes.Last(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Vanished_download_fails_after_ten_minutes()
    {
        Add();
        await Tick();
        await Tick(5);
        Assert.Equal(ReportStatus.Downloading, Report.Status);
        await Tick(6);
        Assert.Equal(ReportStatus.Queued, Report.Status);
    }

    [Fact]
    public async Task Release_radarr_chose_itself_is_never_touched()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD")];
        await Tick();
        _world.Queue = [World.Queued("RADARR'S OWN PICK", "importBlocked", id: 6)];
        await Tick(30);
        await Tick(13 * 60);

        Assert.Equal("the download disappeared without being imported", Assert.Single(Report.Attempts).Outcome);
        Assert.Equal(["POST /api/v3/release"], _world.Http.Writes);
    }

    [Fact]
    public async Task Someone_elses_import_is_not_taken_for_ours()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD")];
        _world.Import(2, "OTHER");
        _world.MovieFile = (2, "upgrade.mkv");
        await Tick();
        Assert.Equal(ReportStatus.Downloading, Report.Status);

        await ImportNew(3, "ours.mkv");
        Assert.Equal(ReportStatus.Fixed, Report.Status);
        Assert.EndsWith("ours.mkv", Report.Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task File_replaced_during_dry_run_is_noticed_when_going_live()
    {
        _world.Config.DryRun = true;
        Add();
        await Tick();
        _world.MovieFile = (2, "upgrade.mkv");
        _world.Config.DryRun = false;
        await Tick();
        Assert.Equal(2, Assert.Single(Report.Attempts).FileIdBefore);
        await Tick();

        Assert.Equal(ReportStatus.Downloading, Report.Status);
    }

    [Fact]
    public async Task Failing_agent_runs_are_limited_and_the_owner_is_told()
    {
        Choose = (_, _) => throw new ServiceException("Search timed out", Failure.TimedOut);
        Add();
        for (var i = 0; i < 600; i++)
        {
            await Tick(5);
        }

        Assert.Equal(RepairService.MaxFailedRuns, _decisions);
        Assert.Single(_told);
    }

    [Fact]
    public async Task Outage_of_a_day_reaches_the_owner()
    {
        _world.Override = _ => HttpStatusCode.BadGateway;
        Add();
        await Tick();
        await Tick(23 * 60);
        Assert.Empty(_told);
        await Tick(2 * 60);

        Assert.Single(_told);
        Assert.Equal(ReportStatus.NeedsOwner, Report.Status);
    }

    [Fact]
    public async Task Turning_dry_run_on_pauses_a_running_repair()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD", "importBlocked")];
        _world.Preview = [World.Previewed("Not an upgrade for existing movie file")];
        _world.Config.DryRun = true;
        await Tick(13 * 60);

        Assert.Equal(["POST /api/v3/release"], _world.Http.Writes);
        Assert.Equal(ReportStatus.Downloading, Report.Status);
    }

    [Fact]
    public async Task Import_needs_a_recycle_bin()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD", "importBlocked")];
        _world.Preview = [World.Previewed("Not an upgrade for existing movie file")];
        _world.RecycleBin = string.Empty;
        await Tick();

        Assert.Equal(["POST /api/v3/release"], _world.Http.Writes);
    }

    [Fact]
    public async Task Download_already_running_is_waited_for_and_never_touched()
    {
        _world.Queue = [World.Queued("ALREADY THERE")];
        Add();
        await Tick();
        await Tick(6);
        Assert.Empty(_world.Http.Writes);
        Assert.Equal(0, _decisions);

        _world.Queue = [];
        await Tick(6);
        Assert.Equal(ReportStatus.Downloading, Report.Status);
    }

    [Fact]
    public async Task Unpacking_is_given_an_hour()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD", "importPending")];
        await Tick();
        await Tick(55);
        Assert.Equal(ReportStatus.Downloading, Report.Status);
        await Tick(10);
        Assert.Equal(ReportStatus.Queued, Report.Status);
    }

    [Fact]
    public async Task Not_an_upgrade_is_imported_once()
    {
        Add();
        await Tick();
        _world.Queue = [World.Queued("GOOD", "importBlocked")];
        _world.Preview = [World.Previewed("Not an upgrade for existing movie file")];
        await Tick();
        await Tick();

        Assert.Single(_world.Http.Writes, w => w == "POST /api/v3/command");
    }

    [Fact]
    public async Task Subtitle_change_is_detected()
    {
        Choose = (_, _) => new Decision("late", Sync: new ExternalSubtitle("/movies/Film/Film.sv.srt", "sv", false, false));
        Add(kind: ProblemKind.Subtitles);
        await Tick();
        Assert.StartsWith("PATCH /api/subtitles?action=sync&language=sv", Assert.Single(_world.Http.Writes), StringComparison.Ordinal);
        await Tick();
        Assert.Equal(ReportStatus.Downloading, Report.Status);

        _subtitleWritten = true;
        await Tick();
        Assert.Equal(ReportStatus.SubtitlesReplaced, Report.Status);
    }

    [Fact]
    public async Task Tried_releases_are_not_offered_again()
    {
        Add();
        await Tick();
        await ImportNew(2, "v2.mkv");
        Add();
        _world.MovieFile = (2, "Film (2020).mkv");
        await Tick();

        Assert.Equal(["BETTER"], _offered);
    }

    [Fact]
    public async Task Unknown_file_goes_to_owner()
    {
        _world.MovieFile = (1, "Something else.mkv");
        Add();
        await Tick();

        Assert.Equal(ReportStatus.NeedsOwner, Report.Status);
        Assert.Empty(_world.Http.Writes);
    }

    [Theory]
    [InlineData("/data/movies/Film/a.mkv", "/data/media/Films/Film/a.mkv", "/data/media/Films/Film/b.mkv", "/data/movies/Film/b.mkv")]
    [InlineData("/data/tvshows/S/Season 01/a.mkv", "/data/media/TV/S/Season 01/a.mkv", "/data/media/TV/S/Season 01/c d.mkv", "/data/tvshows/S/Season 01/c d.mkv")]
    [InlineData("/same/a.mkv", "/same/a.mkv", "/same/b.mkv", "/same/b.mkv")]
    public void Paths_are_translated(string oldHere, string oldThere, string newThere, string expected) =>
        Assert.Equal(expected, RepairService.MapPath(oldHere, oldThere, newThere));
}
