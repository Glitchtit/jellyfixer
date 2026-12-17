namespace Jellyfin.Plugin.JellyFixer.Tests;

public class ReportStoreTests
{
    private static Report New(string note = "n") => new() { Key = "movie:1", Title = "Film", User = "eva", Notes = [note] };

    [Fact]
    public void Second_report_for_same_title_joins_open_one()
    {
        using var temp = new TempStore();
        var first = temp.Store.Add(New("a"));
        var second = temp.Store.Add(New("b"));

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, Assert.Single(temp.Store.All()).Notes.Count);
    }

    [Fact]
    public void Finished_report_can_be_reported_again()
    {
        using var temp = new TempStore();
        var first = temp.Store.Add(New());
        temp.Store.Update(first.Id, r => r.Status = ReportStatus.Fixed);

        Assert.NotEqual(first.Id, temp.Store.Add(New()).Id);
    }

    [Fact]
    public void Reports_survive_reload()
    {
        using var temp = new TempStore();
        var id = temp.Store.Add(New()).Id;
        temp.Store.Update(id, r => r.Match = new ArrMatch(1, [2], 3, "/x", 4, "English", "R"));

        var loaded = Assert.Single(temp.Open().All());
        Assert.Equal(id, loaded.Id);
        Assert.Equal([2], loaded.Match!.EpisodeIds);
    }

    [Fact]
    public void Notes_are_limited_and_a_second_complaint_is_kept()
    {
        using var temp = new TempStore();
        temp.Store.Add(New());
        temp.Store.Add(new Report { Key = "movie:1", User = "bo", Kind = ProblemKind.Audio });
        for (var i = 0; i < 50; i++)
        {
            temp.Store.Add(New($"spam {i}"));
        }

        var report = Assert.Single(temp.Store.All());
        Assert.Equal(ReportStore.MaxNotes, report.Notes.Count);
        Assert.Contains("(Audio) no details given", report.Notes);
        Assert.True(report.Steps.Count < 10);
    }

    [Fact]
    public void Unreadable_file_does_not_stop_jellyfin()
    {
        using var temp = new TempStore();
        Directory.CreateDirectory(temp.Folder + "/locked");
        var file = temp.Folder + "/locked/reports.json";
        File.WriteAllText(file, "[]");
        File.SetUnixFileMode(file, UnixFileMode.None);
        File.SetUnixFileMode(temp.Folder + "/locked", UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var store = new ReportStore(file, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReportStore>.Instance);
            store.Add(New());
            Assert.Single(store.All());
        }
        finally
        {
            File.SetUnixFileMode(temp.Folder + "/locked", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Corrupt_file_is_kept_aside_not_overwritten()
    {
        using var temp = new TempStore();
        File.WriteAllText(temp.FilePath, "{oops");

        Assert.Empty(temp.Open().All());
        temp.Store.Add(New());
        Assert.Equal("{oops", File.ReadAllText(Assert.Single(Directory.GetFiles(temp.Folder, "*.corrupt-*"))));
    }
}
