using Jellyfin.Plugin.JellyFixer.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>
/// Turns open Seerr issues into reports, and tells Seerr how they ended. A report holds on to an issue only while it is open,
/// so an issue that is reopened later is seen as a new one.
/// </summary>
public class SeerrSync(ReportStore store, IMediaCatalog catalog, ServiceClients clients, Func<PluginConfiguration> config, ILogger<SeerrSync> logger)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private string? _lastError;

    public async Task RunAsync(CancellationToken ct)
    {
        var seerr = clients.Seerr();
        if (!seerr.Configured)
        {
            return;
        }

        // The shared HTTP client waits for minutes, and repairs wait for this.
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(Limit);
        string? error = null;
        try
        {
            var (open, usable, complete) = await seerr.OpenIssuesAsync(limited.Token).ConfigureAwait(false);
            if (complete)
            {
                LetGo(open);
            }

            var held = store.All().SelectMany(r => r.SeerrIssues).ToHashSet();
            foreach (var issue in usable.Where(i => !held.Contains(i.Id)))
            {
                Import(issue);
            }

            if (!config().DryRun)
            {
                foreach (var report in store.All().Where(r => !r.IsOpen && r.SeerrIssues.Count > 0))
                {
                    await TellAsync(seerr, report, limited.Token).ConfigureAwait(false);
                }
            }
        }
        catch (ServiceException ex)
        {
            error = ex.Full;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error = "Seerr did not answer in time.";
        }

        // It runs every minute, so the same problem is logged once.
        if (error is not null && error != _lastError)
        {
            logger.LogWarning("Seerr issues could not be handled: {Error}", error);
        }

        _lastError = error;
    }

    /// <summary>Drops issues that were closed. A repair that nobody else asked for and has nothing downloading is cancelled.</summary>
    private void LetGo(HashSet<int> open)
    {
        foreach (var report in store.All().Where(r => r.SeerrIssues.Exists(i => !open.Contains(i))))
        {
            store.Update(report.Id, r =>
            {
                r.SeerrIssues.RemoveAll(i => !open.Contains(i));
                if (r.SeerrIssues.Count == 0 && !r.AlsoFromButton && r.Status is ReportStatus.Queued or ReportStatus.Working)
                {
                    r.Status = ReportStatus.Cancelled;
                    r.Finished = DateTime.UtcNow;
                    r.Log("The issue was closed in Seerr, so nothing more is done.");
                }
            });
        }
    }

    private void Import(SeerrIssue issue)
    {
        // Not in the library (yet): looked up again next minute.
        if (catalog.Find(issue) is not { } report)
        {
            return;
        }

        report.Kind = issue.Kind;
        report.User = $"{issue.User} (Seerr)";
        report.SeerrIssues.Add(issue.Id);
        report.AddNote(issue.Note);
        store.Add(report);
    }

    private async Task TellAsync(SeerrClient seerr, Report report, CancellationToken ct)
    {
        var text = report.Status switch
        {
            ReportStatus.Fixed => "JellyFixer replaced the file, and the new one passed its checks. Reopen this issue if something is still wrong.",
            ReportStatus.SubtitlesReplaced => "JellyFixer added new subtitles. Reopen this issue if they are still wrong.",
            _ => "JellyFixer could not fix this automatically. The server owner has been told."
        };
        foreach (var issue in report.SeerrIssues)
        {
            if (!report.SeerrTold.Contains(issue))
            {
                // Saved first: a comment notifies people, so a missing one is better than one every minute.
                store.Update(report.Id, r => r.SeerrTold.Add(issue));
                await seerr.CommentAsync(issue, text, ct).ConfigureAwait(false);
            }

            if (report.Status != ReportStatus.NeedsOwner)
            {
                // Held until this works, otherwise an issue that is still open would start another repair.
                await seerr.ResolveAsync(issue, ct).ConfigureAwait(false);
                store.Update(report.Id, r => r.SeerrIssues.Remove(issue));
            }
        }
    }
}
