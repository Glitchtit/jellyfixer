using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyFixer;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProblemKind
{
    Video,
    Audio,
    Subtitles
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportStatus
{
    Queued,
    Working,
    Downloading,
    Fixed,
    SubtitlesReplaced,
    NeedsOwner,

    /// <summary>The Seerr issue was closed while nothing was downloading.</summary>
    Cancelled
}

/// <summary>One thing the repair did, for the administrator's log.</summary>
public record Step(DateTime At, string Text);

/// <summary>One try at a fix: a grabbed release, or a subtitle change when <see cref="Release"/> is null.</summary>
public class Attempt
{
    public DateTime StartedAt { get; set; }

    public string? Release { get; set; }

    /// <summary>The subtitle change, described for people.</summary>
    public string? Subtitle { get; set; }

    /// <summary>The file Sonarr/Radarr had when this attempt started; a different one means something was imported.</summary>
    public int FileIdBefore { get; set; }

    /// <summary>Our download in Sonarr/Radarr. Nothing else in their queue is ever touched.</summary>
    public string? DownloadId { get; set; }

    public DateTime? LastSeenInQueue { get; set; }

    public DateTime? StuckSince { get; set; }

    public bool ImportRequested { get; set; }

    public List<string> AudioLanguages { get; set; } = [];

    public List<string> SubtitleLanguages { get; set; } = [];

    /// <summary>Null while running, otherwise why it failed or "ok".</summary>
    public string? Outcome { get; set; }
}

/// <summary>A user's report and everything the repair needs to continue after a restart.</summary>
public class Report
{
    internal const int MaxNote = 500;

    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Identifies the title, not the Jellyfin item: a file with a new name becomes a new item.</summary>
    public string Key { get; set; } = string.Empty;

    public Guid ItemId { get; set; }

    public string Title { get; set; } = string.Empty;

    public bool IsMovie { get; set; }

    /// <summary>TMDB id for movies, TVDB id of the series for episodes.</summary>
    public string? ProviderId { get; set; }

    /// <summary>The file as Jellyfin sees it. Follows the file when it is replaced.</summary>
    public string Path { get; set; } = string.Empty;

    public ProblemKind Kind { get; set; }

    public List<string> Notes { get; set; } = [];

    public string User { get; set; } = string.Empty;

    /// <summary>The open Seerr issues behind this report.</summary>
    public List<int> SeerrIssues { get; set; } = [];

    /// <summary>Those that already have a comment about how it ended.</summary>
    public List<int> SeerrTold { get; set; } = [];

    /// <summary>A report with Seerr issues that was also made with the button, so closing the issues doesn't cancel it.</summary>
    public bool AlsoFromButton { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>When the agent first worked on it. Counts towards the daily limit.</summary>
    public DateTime? Started { get; set; }

    public DateTime? Finished { get; set; }

    public DateTime? RetryAfter { get; set; }

    /// <summary>Since when nothing has worked, because of an outage or somebody else's download.</summary>
    public DateTime? BlockedSince { get; set; }

    /// <summary>Agent runs in a row that ended in an error. They can cost money, so they are limited.</summary>
    public int FailedRuns { get; set; }

    public ReportStatus Status { get; set; }

    /// <summary>Set once a dry run has logged its decision, so it is not repeated every minute.</summary>
    public bool DryRunDone { get; set; }

    /// <summary>The Sonarr/Radarr file behind the title. Follows the file when it is replaced.</summary>
    public ArrMatch? Match { get; set; }

    /// <summary>The file that was reported, as Sonarr/Radarr name it.</summary>
    public string? OriginalFile { get; set; }

    public double OriginalSeconds { get; set; }

    /// <summary>Files that turned out bad; their releases are marked failed once a good one is in place.</summary>
    public List<int> BadFileIds { get; set; } = [];

    public List<Attempt> Attempts { get; set; } = [];

    public List<Step> Steps { get; set; } = [];

    [JsonIgnore]
    public bool IsOpen => Status is ReportStatus.Queued or ReportStatus.Working or ReportStatus.Downloading;

    public void AddNote(string? note)
    {
        note = note?.Trim();
        if (!string.IsNullOrEmpty(note))
        {
            Notes.Add(note.Length > MaxNote ? note[..MaxNote] : note);
        }
    }

    public void Log(string text) => Steps.Add(new Step(DateTime.UtcNow, text));
}
