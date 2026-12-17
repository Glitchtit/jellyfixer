using Jellyfin.Plugin.JellyFixer.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>Moves every open report one step forward each minute. All state is in the report, so a restart is harmless.</summary>
public class RepairService(
    ReportStore store,
    IMediaCatalog catalog,
    IMediaProbe probe,
    IRepairAgent agent,
    ServiceClients clients,
    SeerrSync seerr,
    Func<PluginConfiguration> config,
    TimeProvider time,
    ILogger<RepairService> logger) : BackgroundService
{
    internal const int MaxAttempts = 3;
    internal const int MaxPerDay = 10;
    internal const int MaxFailedRuns = 5;
    private const int MaxOffers = 40;
    private static readonly TimeSpan DownloadLimit = TimeSpan.FromHours(12);
    private static readonly TimeSpan ImportLimit = TimeSpan.FromHours(1);
    private static readonly TimeSpan OthersImportFirst = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan GoneLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SubtitleLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan OutageDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BlockedLimit = TimeSpan.FromHours(24);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task TickAsync(CancellationToken ct)
    {
        foreach (var report in store.All().Where(r => r.IsOpen && !(r.RetryAfter > Now)))
        {
            var arr = clients.Arr(report.IsMovie);
            if (!arr.Configured || config().AnthropicKey.Length == 0)
            {
                continue;
            }

            // Turning dry run on also pauses repairs that are under way.
            var dryRun = config().DryRun;
            if (dryRun && report.Status == ReportStatus.Downloading)
            {
                continue;
            }

            try
            {
                await (report.Status == ReportStatus.Downloading ? FollowAsync(report, arr, ct) : StartAsync(report, arr, ct)).ConfigureAwait(false);
                if (report.BlockedSince is not null)
                {
                    store.Update(report.Id, r => r.BlockedSince = null);
                }
            }
            catch (ServiceException ex) when (ex.Failure != Failure.Refused)
            {
                var updated = store.Update(report.Id, r =>
                {
                    r.BlockedSince ??= Now;
                    r.RetryAfter = Now + (OutageDelay * Math.Pow(2, r.FailedRuns));
                    if (r.Steps.LastOrDefault()?.Text != ex.Full)
                    {
                        r.Log(ex.Full);
                    }
                });
                if (updated.FailedRuns >= MaxFailedRuns || Now - updated.BlockedSince > BlockedLimit)
                {
                    await StopAsync(updated, !dryRun, $"It kept failing. {ex.Message}", ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Repairing {Title} failed", report.Title);
                var reason = ex is ServiceException or RejectedKeyException ? ex.Message : "Something unexpected went wrong. See the Jellyfin log.";
                await StopAsync(report, !dryRun, reason, ct).ConfigureAwait(false);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await seerr.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Reading the Seerr issues failed");
            }

            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The repair round failed");
            }
        }
    }

    private async Task StartAsync(Report report, ArrClient arr, CancellationToken ct)
    {
        var live = !config().DryRun && await arr.HasRecycleBinAsync(ct).ConfigureAwait(false);
        if ((!live && report.DryRunDone) || catalog.IsPlaying(report.Path))
        {
            return;
        }

        // A dry run counts towards the day it ran; the real run after it counts again.
        var starting = report.Started is null || report.DryRunDone;
        if (starting && store.All().Count(r => r.Started?.ToLocalTime().Date == Now.ToLocalTime().Date) >= MaxPerDay)
        {
            return;
        }

        var match = report.Match ?? await arr.MatchAsync(report.ProviderId, report.Path, ct).ConfigureAwait(false);
        report = store.Update(report.Id, r =>
        {
            r.Status = ReportStatus.Working;
            r.RetryAfter = null;
            r.DryRunDone = false;
            r.Started = starting ? Now : r.Started;
            r.Match = match;
            r.OriginalFile ??= match?.FilePath;
        });
        if (match is null)
        {
            await StopAsync(report, live, "Sonarr or Radarr doesn't manage this file, so it can't be replaced automatically.", ct).ConfigureAwait(false);
            return;
        }

        // Somebody else's download is never touched, only waited for.
        if (live && (await arr.QueueAsync(match, ct).ConfigureAwait(false)).FirstOrDefault() is { } running)
        {
            throw new ServiceException($"Waiting for a download that is already running: {running.Title}", Failure.Waiting);
        }

        // Days can pass between steps, and Sonarr/Radarr may have replaced the file in the meantime.
        var current = await arr.CurrentFileAsync(match, ct).ConfigureAwait(false);
        var replaced = current.Id != 0 && current.Id != match.FileId;
        if (replaced)
        {
            report = Follow(report, current, null, "Sonarr or Radarr replaced the file on its own since the last step.");
            match = report.Match!;
        }

        var facts = await probe.InspectAsync(report.Path, ct).ConfigureAwait(false);
        if (replaced && report.Kind == ProblemKind.Video && Problem(report, facts, new Attempt()) is null)
        {
            Finish(report.Id, ReportStatus.Fixed, "That new file passed the checks, so there is nothing left to do.");
            return;
        }

        report = store.Update(report.Id, r => r.OriginalSeconds = r.OriginalSeconds > 0 ? r.OriginalSeconds : facts.Seconds);
        var tried = store.All().Where(r => r.Key == report.Key).SelectMany(r => r.Attempts.Select(a => a.Release).Append(r.Match?.Release)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bazarr = clients.Bazarr();
        var request = new AgentRequest(
            report,
            match,
            facts,
            c => arr.ReleasesAsync(match, tried, MaxOffers, c),
            bazarr.Configured ? c => bazarr.SearchAsync(match, MaxOffers, c) : null,
            bazarr.Configured ? c => bazarr.ExternalAsync(match, c) : null);

        // Counted before the run, so that no kind of failure can repeat it endlessly.
        store.Update(report.Id, r => r.FailedRuns++);
        var decision = await agent.DecideAsync(request, ct).ConfigureAwait(false);
        store.Update(report.Id, r => r.FailedRuns = 0);

        if (decision is null)
        {
            if (live)
            {
                Begin(report, new Attempt(), "The agent did not choose anything");
                await FailAsync(report.Id, "no choice made", ct).ConfigureAwait(false);
            }
            else
            {
                EndDryRun(report, "the agent did not choose anything");
            }

            return;
        }

        var subtitle = decision.Download is { } d ? $"new {d.Language} subtitle from {d.Provider} ({d.Release})"
            : decision.Sync is { } s ? $"re-timed {s.Language} subtitle" : null;
        var action = decision.Grab?.Title ?? subtitle;
        if (action is null)
        {
            await StopAsync(report, live, decision.Reason, ct).ConfigureAwait(false);
            return;
        }

        if (!live)
        {
            EndDryRun(report, $"would use {action}. {decision.Reason}");
            return;
        }

        // Saved before acting: if Jellyfin stops in between, the report still knows what it started.
        Begin(
            report,
            new Attempt { Release = decision.Grab?.Title, Subtitle = subtitle, AudioLanguages = decision.Audio ?? [], SubtitleLanguages = decision.Subtitles ?? [] },
            $"Chose {action}. {decision.Reason}");
        try
        {
            await (decision switch
            {
                { Grab: { } release } => arr.GrabAsync(release, ct),
                { Download: { } offer } => bazarr.DownloadAsync(match, offer, ct),
                _ => bazarr.SyncAsync(match, decision.Sync!, ct)
            }).ConfigureAwait(false);
        }
        catch (ServiceException ex) when (ex.Failure == Failure.TimedOut)
        {
            // It may have worked, so let the next steps find out instead of doing it twice.
            store.Update(report.Id, r => r.Log(ex.Full));
        }
        catch (ServiceException ex) when (ex.Failure == Failure.Unreachable)
        {
            store.Update(report.Id, r =>
            {
                r.Attempts.RemoveAt(r.Attempts.Count - 1);
                r.Status = ReportStatus.Queued;
            });
            throw;
        }
        catch (ServiceException ex)
        {
            store.Update(report.Id, r => r.Log(ex.Full));
            await FailAsync(report.Id, ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task FollowAsync(Report report, ArrClient arr, CancellationToken ct)
    {
        var attempt = report.Attempts[^1];
        var match = report.Match!;
        if (attempt.Release is null)
        {
            if (probe.SubtitleWrittenSince(report.Path, attempt.StartedAt))
            {
                catalog.Rescan(report.Path);
                Finish(report.Id, ReportStatus.SubtitlesReplaced, "The new subtitle is in place.");
            }
            else if (Now - attempt.StartedAt > SubtitleLimit)
            {
                await FailAsync(report.Id, "no new subtitle appeared", ct).ConfigureAwait(false);
            }

            return;
        }

        if (attempt.DownloadId is null && await arr.GrabbedAsAsync(match, attempt.Release, attempt.StartedAt, ct).ConfigureAwait(false) is { } ours)
        {
            attempt = store.Update(report.Id, r => r.Attempts[^1].DownloadId = ours).Attempts[^1];
        }

        var current = await arr.CurrentFileAsync(match, ct).ConfigureAwait(false);
        if (current.Id != 0 && current.Id != match.FileId)
        {
            if (attempt.DownloadId is not null && string.Equals(await arr.ImportedFromAsync(match, current.Id, ct).ConfigureAwait(false), attempt.DownloadId, StringComparison.OrdinalIgnoreCase))
            {
                await CheckAsync(report, arr, current, ct).ConfigureAwait(false);
                return;
            }

            report = Follow(report, current, null, "Another file was imported meanwhile. Still waiting for ours.");
        }

        var queue = (await arr.QueueAsync(match, ct).ConfigureAwait(false))
            .Where(q => attempt.DownloadId is not null && string.Equals(q.DownloadId, attempt.DownloadId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (queue.Count == 0)
        {
            if (Now - (attempt.LastSeenInQueue ?? attempt.StartedAt) > GoneLimit)
            {
                await FailAsync(report.Id, "the download disappeared without being imported", ct).ConfigureAwait(false);
            }

            return;
        }

        var download = queue[0];
        attempt = store.Update(report.Id, r =>
        {
            var a = r.Attempts[^1];
            a.LastSeenInQueue = Now;
            a.StuckSince = download.WaitingForImport ? a.StuckSince ?? Now : null;
        }).Attempts[^1];

        if (Now - attempt.StartedAt > DownloadLimit)
        {
            await arr.RemoveAsync(queue, ct).ConfigureAwait(false);
            await FailAsync(report.Id, "the download was not finished after 12 hours", ct).ConfigureAwait(false);
            return;
        }

        if (attempt.StuckSince is not { } since)
        {
            return;
        }

        var refusal = attempt.ImportRequested ? "the import did not finish"
            : !await arr.HasRecycleBinAsync(ct).ConfigureAwait(false) ? "there is no recycle bin any more"
            : await arr.ImportAsync(match, download.DownloadId, Now - since > OthersImportFirst, ct).ConfigureAwait(false);
        if (refusal is null)
        {
            store.Update(report.Id, r =>
            {
                r.Attempts[^1].ImportRequested = true;
                r.Log("The download is finished. Importing it.");
            });
        }
        else if (Now - since > ImportLimit)
        {
            // Archives may still be unpacking, so a refusal only counts after an hour.
            await arr.RemoveAsync(queue, ct).ConfigureAwait(false);
            await FailAsync(report.Id, $"it could not be imported: {refusal}", ct).ConfigureAwait(false);
        }
    }

    private async Task CheckAsync(Report report, ArrClient arr, (int Id, string Path) current, CancellationToken ct)
    {
        var attempt = report.Attempts[^1];
        var match = report.Match!;
        report = Follow(report, current, attempt.Release, "The replacement was imported. Checking it.");
        report = store.Update(report.Id, r => r.BadFileIds.Add(attempt.FileIdBefore));
        var problem = Problem(report, await probe.InspectAsync(report.Path, ct).ConfigureAwait(false), attempt);
        if (problem is not null)
        {
            await FailAsync(report.Id, problem, ct).ConfigureAwait(false);
            return;
        }

        Finish(report.Id, ReportStatus.Fixed, "The new file is in place and passed the checks.");
        foreach (var bad in report.BadFileIds)
        {
            try
            {
                var marked = await arr.MarkFailedAsync(match, bad, ct).ConfigureAwait(false);
                store.Update(report.Id, r => r.Log(marked ? "Blocked the bad release." : "The bad release was not blocked: it came in a pack, or its history is gone."));
            }
            catch (ServiceException ex)
            {
                store.Update(report.Id, r => r.Log($"The bad release was not blocked. {ex.Full}"));
            }
        }
    }

    private static string? Problem(Report report, MediaFacts facts, Attempt attempt) =>
        MediaProbe.Verify(facts, [report.Match!.RuntimeMinutes * 60d, report.OriginalSeconds], attempt.AudioLanguages, attempt.SubtitleLanguages);

    /// <summary>Points the report at the file the title has now.</summary>
    private Report Follow(Report report, (int Id, string Path) current, string? release, string text)
    {
        var path = MapPath(report.Path, report.Match!.FilePath, current.Path);
        catalog.Rescan(report.Path, path);
        return store.Update(report.Id, r =>
        {
            r.Path = path;
            r.Match = r.Match! with { FileId = current.Id, FilePath = current.Path, Release = release };
            r.Log(text);
        });
    }

    /// <summary>Sonarr/Radarr and Jellyfin mount the same folder at different places; the shared tail of the old path shows where.</summary>
    internal static string MapPath(string oldHere, string oldThere, string newThere)
    {
        var shared = 0;
        while (shared < oldHere.Length && shared < oldThere.Length && oldHere[^(shared + 1)] == oldThere[^(shared + 1)])
        {
            shared++;
        }

        var rootThere = oldThere[..^shared];
        return newThere.StartsWith(rootThere, StringComparison.Ordinal) ? oldHere[..^shared] + newThere[rootThere.Length..] : newThere;
    }

    private void Begin(Report report, Attempt attempt, string text) => store.Update(report.Id, r =>
    {
        attempt.StartedAt = Now;
        attempt.FileIdBefore = r.Match!.FileId;
        r.Attempts.Add(attempt);
        r.Status = ReportStatus.Downloading;
        r.Log(text);
    });

    private void EndDryRun(Report report, string text) => store.Update(report.Id, r =>
    {
        r.Status = ReportStatus.Queued;
        r.DryRunDone = true;
        r.FailedRuns = 0;
        r.BlockedSince = null;
        r.RetryAfter = null;
        r.Log($"Dry run: {text}");
    });

    private Task StopAsync(Report report, bool live, string reason, CancellationToken ct)
    {
        if (live)
        {
            return GiveUpAsync(report.Id, reason, ct);
        }

        EndDryRun(report, $"would hand this to the owner. {reason}");
        return Task.CompletedTask;
    }

    private void Finish(Guid id, ReportStatus status, string text) => store.Update(id, r =>
    {
        if (r.Attempts.LastOrDefault() is { Outcome: null } attempt)
        {
            attempt.Outcome = "ok";
        }

        r.Status = status;
        r.Finished = Now;
        r.Log(text);
    });

    private async Task FailAsync(Guid id, string reason, CancellationToken ct)
    {
        var report = store.Update(id, r =>
        {
            r.Attempts[^1].Outcome = reason;
            r.Status = ReportStatus.Queued;
            r.Log($"Attempt {r.Attempts.Count} failed: {reason}");
        });
        if (report.Attempts.Count >= MaxAttempts)
        {
            await GiveUpAsync(id, $"{MaxAttempts} attempts failed. The last problem: {reason}.", ct).ConfigureAwait(false);
        }
    }

    private async Task GiveUpAsync(Guid id, string reason, CancellationToken ct)
    {
        var report = store.Update(id, r =>
        {
            r.Status = ReportStatus.NeedsOwner;
            r.Finished = Now;
            r.Log($"Handed to the owner. {reason}");
        });
        await catalog.TellOwnerAsync(report, reason, ct).ConfigureAwait(false);
    }
}
