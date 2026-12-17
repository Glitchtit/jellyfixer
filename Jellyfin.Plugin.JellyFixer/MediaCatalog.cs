using System.Globalization;
using System.Net.Http.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>The parts of Jellyfin the repair needs.</summary>
public interface IMediaCatalog
{
    /// <summary>Starts a report for the movie or episode a Seerr issue is about, or returns null when it isn't in the library.</summary>
    Report? Find(SeerrIssue issue);

    bool IsPlaying(string path);

    void Rescan(params string[] paths);

    Task TellOwnerAsync(Report report, string reason, CancellationToken ct);
}

public class MediaCatalog(
    ISessionManager sessions,
    ILibraryMonitor monitor,
    ILibraryManager library,
    IActivityManager activity,
    IHttpClientFactory http,
    ILogger<MediaCatalog> logger) : IMediaCatalog
{
    /// <summary>Starts a report for a movie or episode, or returns null for anything else.</summary>
    public static Report? Describe(BaseItem item)
    {
        if (string.IsNullOrEmpty(item.Path))
        {
            return null;
        }

        switch (item)
        {
            case Movie movie:
                var tmdb = movie.GetProviderId(MetadataProvider.Tmdb);
                return new Report
                {
                    Key = $"movie:{tmdb ?? movie.Id.ToString("N")}",
                    ItemId = movie.Id,
                    IsMovie = true,
                    ProviderId = tmdb,
                    Path = movie.Path,
                    Title = movie.ProductionYear is { } year ? $"{movie.Name} ({year})" : movie.Name
                };
            case Episode episode:
                var tvdb = episode.Series?.GetProviderId(MetadataProvider.Tvdb);
                var numbered = tvdb is not null && episode.ParentIndexNumber is not null && episode.IndexNumber is not null;
                return new Report
                {
                    Key = numbered
                        ? string.Create(CultureInfo.InvariantCulture, $"episode:{tvdb}:{episode.ParentIndexNumber}:{episode.IndexNumber}")
                        : $"episode:{episode.Id:N}",
                    ItemId = episode.Id,
                    ProviderId = tvdb,
                    Path = episode.Path,
                    Title = string.Create(CultureInfo.InvariantCulture, $"{episode.SeriesName} S{episode.ParentIndexNumber:00}E{episode.IndexNumber:00} {episode.Name}")
                };
            default:
                return null;
        }
    }

    public Report? Find(SeerrIssue issue)
    {
        if (issue.MovieTmdb is { } tmdb)
        {
            return First(BaseItemKind.Movie, MetadataProvider.Tmdb, tmdb) is { } movie ? Describe(movie) : null;
        }

        return First(BaseItemKind.Series, MetadataProvider.Tvdb, issue.SeriesTvdb!.Value) is { } series
            && library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Episode],
                AncestorIds = [series.Id],
                ParentIndexNumber = issue.Season,
                IndexNumber = issue.Episode,
                IsVirtualItem = false,
                Recursive = true
            }).FirstOrDefault() is { } episode ? Describe(episode) : null;
    }

    public bool IsPlaying(string path) =>
        sessions.Sessions.Any(s => string.Equals(s.FullNowPlayingItem?.Path, path, StringComparison.Ordinal));

    public void Rescan(params string[] paths)
    {
        foreach (var path in paths)
        {
            monitor.ReportFileSystemChanged(path);
        }
    }

    private BaseItem? First(BaseItemKind type, MetadataProvider provider, int id) => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [type],
        HasAnyProviderId = new Dictionary<string, string> { [provider.ToString()] = id.ToString(CultureInfo.InvariantCulture) },
        Recursive = true
    }).FirstOrDefault();

    public async Task TellOwnerAsync(Report report, string reason, CancellationToken ct)
    {
        var text = report.OriginalFile is null ? reason : $"{reason} The reported file was \"{report.OriginalFile}\".";
        await activity.CreateAsync(new ActivityLog($"JellyFixer could not fix {report.Title}", "JellyFixer", Guid.Empty)
        {
            Overview = text,
            LogSeverity = LogLevel.Warning
        }).ConfigureAwait(false);

        if (Plugin.Instance?.Configuration.WebhookUrl is not { Length: > 0 } url)
        {
            return;
        }

        try
        {
            using var response = await http.CreateClient().PostAsJsonAsync(
                url, new { title = report.Title, kind = report.Kind.ToString(), reason = text, reportedBy = report.User }, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("The notification webhook failed: {Status}", ex.StatusCode?.ToString() ?? "unreachable");
        }
    }
}
