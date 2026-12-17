using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>The Sonarr episode file or Radarr movie file behind a report.</summary>
/// <param name="TitleId">Series id or movie id.</param>
/// <param name="EpisodeIds">Every episode in the file; empty for movies.</param>
public record ArrMatch(int TitleId, List<int> EpisodeIds, int FileId, string FilePath, int RuntimeMinutes, string? OriginalLanguage, string? Release);

public record Release(string Guid, int IndexerId, string Title, string Quality, long SizeBytes, string Languages, int AgeDays, string Protocol, int? Seeders, int Score);

public record QueueEntry(int Id, string DownloadId, string Title, bool WaitingForImport, string Messages);

/// <summary>Sonarr or Radarr; their v3 APIs differ only in a few names.</summary>
public partial class ArrClient(HttpClient http, string url, string key, bool movies)
    : ServiceClient(http, movies ? "Radarr" : "Sonarr", url, key)
{
    private const string Api = "/api/v3/";

    public async Task<string> VersionAsync(CancellationToken ct) =>
        (string?)(await SendAsync(HttpMethod.Get, Api + "system/status", ct).ConfigureAwait(false))?["version"] ?? "unknown";

    public async Task<bool> HasRecycleBinAsync(CancellationToken ct) =>
        !string.IsNullOrWhiteSpace((string?)(await SendAsync(HttpMethod.Get, Api + "config/mediamanagement", ct).ConfigureAwait(false))?["recycleBin"]);

    /// <summary>Finds the title by provider id (or folder name) and requires the very same file name.</summary>
    public async Task<ArrMatch?> MatchAsync(string? providerId, string jellyfinPath, CancellationToken ct)
    {
        var resource = movies ? "movie" : "series";
        var titles = providerId is null ? [] : await ListAsync($"{Api}{resource}?{(movies ? "tmdbId" : "tvdbId")}={Uri.EscapeDataString(providerId)}", ct).ConfigureAwait(false);
        if (titles.Count == 0)
        {
            titles = await ListAsync(Api + resource, ct).ConfigureAwait(false);
        }

        var folders = jellyfinPath.Split('/');
        var fileName = Path.GetFileName(jellyfinPath);
        foreach (var title in titles.Where(t => folders.Contains(Path.GetFileName(((string?)t!["path"])?.TrimEnd('/')))))
        {
            var id = (int)title!["id"]!;
            if (movies)
            {
                if (title["movieFile"] is { } file && Path.GetFileName((string?)file["path"]) == fileName)
                {
                    return new ArrMatch(id, [], (int)file["id"]!, (string)file["path"]!, (int?)title["runtime"] ?? 0, Language(title), (string?)file["sceneName"]);
                }

                continue;
            }

            var episodes = (await EpisodesAsync(id, ct).ConfigureAwait(false))
                .Where(e => e!["episodeFile"] is { } f && Path.GetFileName((string?)f["path"]) == fileName).ToList();
            if (episodes.Count > 0)
            {
                var file = episodes[0]!["episodeFile"]!;
                var runtime = episodes.Sum(e => (int?)e!["runtime"] is > 0 and var r ? r : (int?)title["runtime"] ?? 0);
                return new ArrMatch(id, episodes.ConvertAll(e => (int)e!["id"]!), (int)file["id"]!, (string)file["path"]!, runtime, Language(title), (string?)file["sceneName"]);
            }
        }

        return null;
    }

    /// <summary>The file the title has now; id 0 when it has none.</summary>
    public async Task<(int Id, string Path)> CurrentFileAsync(ArrMatch match, CancellationToken ct)
    {
        var file = movies
            ? (await SendAsync(HttpMethod.Get, $"{Api}movie/{match.TitleId}", ct).ConfigureAwait(false))?["movieFile"]
            : (await EpisodesAsync(match.TitleId, ct).ConfigureAwait(false)).FirstOrDefault(e => (int)e!["id"]! == match.EpisodeIds[0])?["episodeFile"];
        return file is null ? (0, string.Empty) : ((int)file["id"]!, (string)file["path"]!);
    }

    /// <summary>
    /// Searches the indexers. Sonarr/Radarr already judge each release against the quality profile, ignored
    /// terms and blocklist, so only releases refused merely because a file exists are kept.
    /// </summary>
    public async Task<List<Release>> ReleasesAsync(ArrMatch match, IReadOnlySet<string> exclude, int max, CancellationToken ct)
    {
        var path = movies ? $"release?movieId={match.TitleId}" : $"release?episodeId={match.EpisodeIds[0]}";
        return (await ListAsync(Api + path, ct).ConfigureAwait(false))
            .Where(r => (bool?)r!["downloadAllowed"] != false
                && Covers(r, match)
                && Strings(r["rejections"]).All(x => AboutExistingFile().IsMatch(x))
                && !exclude.Contains((string)r["title"]!))
            .Take(max)
            .Select(r => new Release(
                (string)r!["guid"]!,
                (int)r["indexerId"]!,
                (string)r["title"]!,
                (string?)r["quality"]?["quality"]?["name"] ?? "unknown",
                (long?)r["size"] ?? 0,
                string.Join(", ", Names(r["languages"])),
                (int?)r["age"] ?? 0,
                (string?)r["protocol"] ?? "unknown",
                (int?)r["seeders"],
                (int?)r["customFormatScore"] ?? 0))
            .ToList();
    }

    public Task GrabAsync(Release release, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Api + "release", ct, new { guid = release.Guid, indexerId = release.IndexerId });

    public async Task<List<QueueEntry>> QueueAsync(ArrMatch match, CancellationToken ct)
    {
        var page = await SendAsync(HttpMethod.Get, Api + "queue?pageSize=1000", ct).ConfigureAwait(false);
        return (page?["records"] as JsonArray ?? [])
            .Where(q => movies ? (int?)q!["movieId"] == match.TitleId : (int?)q!["episodeId"] is { } id && match.EpisodeIds.Contains(id))
            .Select(q => new QueueEntry(
                (int)q!["id"]!,
                (string?)q["downloadId"] ?? string.Empty,
                (string?)q["title"] ?? string.Empty,
                (string?)q["status"] == "completed" && (string?)q["trackedDownloadState"] is "importPending" or "importBlocked" or "importFailed",
                string.Join("; ", (q["statusMessages"] as JsonArray ?? []).SelectMany(m => Strings(m!["messages"])).Distinct())))
            .ToList();
    }

    /// <summary>Takes a download out of the client and blocklists it, without Sonarr/Radarr searching for another.</summary>
    public Task RemoveAsync(IEnumerable<QueueEntry> entries, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, Api + "queue/bulk?removeFromClient=true&blocklist=true&skipRedownload=true", ct, new { ids = entries.Select(e => e.Id) });

    /// <summary>
    /// Imports a finished download that was refused only for not being an upgrade.
    /// Returns null when the import was started, otherwise why not.
    /// </summary>
    /// <param name="evenIfAccepted">Also import when nothing was refused. Sonarr/Radarr normally do that themselves.</param>
    public async Task<string?> ImportAsync(ArrMatch match, string downloadId, bool evenIfAccepted, CancellationToken ct)
    {
        var files = (await ListAsync($"{Api}manualimport?downloadId={Uri.EscapeDataString(downloadId)}&filterExistingFiles=true", ct).ConfigureAwait(false))
            .Where(f => Reasons(f!) is var r && !(r.Count > 0 && r.TrueForAll(x => x == "Sample"))).ToList();
        if (files.Count == 0)
        {
            return "there is no file to import yet";
        }

        var refusals = files.SelectMany(f => Reasons(f!)).ToList();
        if (refusals.Find(r => !NotAnUpgrade().IsMatch(r)) is { } refusal)
        {
            return refusal;
        }

        if (refusals.Count == 0 && !evenIfAccepted)
        {
            return "waiting for the normal import";
        }

        var right = movies
            ? files.Count == 1 && (int?)files[0]!["movie"]?["id"] == match.TitleId
            : files.TrueForAll(f => (int?)f!["series"]?["id"] == match.TitleId)
                && files.SelectMany(f => EpisodeIds(f!["episodes"])).Order().SequenceEqual(match.EpisodeIds.Order());
        if (!right)
        {
            return "the download holds something other than the reported title";
        }

        await SendAsync(HttpMethod.Post, Api + "command", ct, new
        {
            name = "ManualImport",
            importMode = "auto",
            files = files.Select(f =>
            {
                var file = new JsonObject
                {
                    ["path"] = f!["path"]?.DeepClone(),
                    ["folderName"] = f["folderName"]?.DeepClone(),
                    ["quality"] = f["quality"]?.DeepClone(),
                    ["languages"] = f["languages"]?.DeepClone(),
                    ["releaseGroup"] = f["releaseGroup"]?.DeepClone(),
                    ["indexerFlags"] = f["indexerFlags"]?.DeepClone() ?? 0,
                    ["downloadId"] = downloadId
                };
                if (movies)
                {
                    file["movieId"] = match.TitleId;
                }
                else
                {
                    file["seriesId"] = match.TitleId;
                    file["episodeIds"] = new JsonArray(EpisodeIds(f["episodes"]).Select(i => (JsonNode)i).ToArray());
                    file["releaseType"] = f["releaseType"]?.DeepClone() ?? "singleEpisode";
                }

                return file;
            })
        }).ConfigureAwait(false);
        return null;
    }

    /// <summary>The download a release became, or null while Sonarr/Radarr hasn't recorded it yet.</summary>
    public async Task<string?> GrabbedAsAsync(ArrMatch match, string release, DateTime sinceUtc, CancellationToken ct) =>
        (string?)(await HistoryAsync(match, ct).ConfigureAwait(false)).FirstOrDefault(h => (string?)h!["eventType"] == "grabbed"
            && (string?)h["sourceTitle"] == release
            && DateTimeOffset.TryParse((string?)h["date"], CultureInfo.InvariantCulture, out var at) && at.UtcDateTime >= sinceUtc.AddMinutes(-1))?["downloadId"];

    /// <summary>The download a file was imported from, or null when it isn't known.</summary>
    public async Task<string?> ImportedFromAsync(ArrMatch match, int fileId, CancellationToken ct) =>
        ImportedFrom(await HistoryAsync(match, ct).ConfigureAwait(false), fileId);

    /// <summary>
    /// Marks the release a file came from as failed, so it isn't grabbed again. Skipped for packs, because
    /// Sonarr would then also replace episodes nobody reported. Returns whether it was marked.
    /// </summary>
    public async Task<bool> MarkFailedAsync(ArrMatch match, int fileId, CancellationToken ct)
    {
        var history = await HistoryAsync(match, ct).ConfigureAwait(false);
        var downloadId = ImportedFrom(history, fileId);
        if (string.IsNullOrEmpty(downloadId))
        {
            return false;
        }

        var grabs = history.Where(h => (string?)h!["eventType"] == "grabbed" && (string?)h["downloadId"] == downloadId).ToList();
        if (grabs.Count == 0 || (!movies && !grabs.Select(g => (int)g!["episodeId"]!).Distinct().Order().SequenceEqual(match.EpisodeIds.Order())))
        {
            return false;
        }

        await SendAsync(HttpMethod.Post, $"{Api}history/failed/{(int)grabs[0]!["id"]!}", ct).ConfigureAwait(false);
        return true;
    }

    private static string? ImportedFrom(JsonArray history, int fileId) =>
        (string?)history.FirstOrDefault(h => (string?)h!["eventType"] == "downloadFolderImported"
            && h["data"]?["fileId"]?.ToString() == fileId.ToString(CultureInfo.InvariantCulture))?["downloadId"];

    private static bool Covers(JsonNode release, ArrMatch match) =>
        release["mappedMovieId"] is { } movie
            ? (int)movie == match.TitleId
            : (bool?)release["fullSeason"] != true
                && (int?)release["mappedSeriesId"] == match.TitleId
                && EpisodeIds(release["mappedEpisodeInfo"]).Order().SequenceEqual(match.EpisodeIds.Order());

    private static IEnumerable<int> EpisodeIds(JsonNode? episodes) => (episodes as JsonArray ?? []).Select(e => (int)e!["id"]!);

    private static IEnumerable<string> Strings(JsonNode? list) => (list as JsonArray ?? []).Select(x => (string?)x ?? string.Empty);

    private static IEnumerable<string> Names(JsonNode? list) => (list as JsonArray ?? []).Select(x => (string?)x!["name"] ?? string.Empty);

    private static List<string> Reasons(JsonNode file) => (file["rejections"] as JsonArray ?? []).Select(r => (string?)r!["reason"] ?? "unknown reason").ToList();

    private static string? Language(JsonNode title) => (string?)title["originalLanguage"]?["name"];

    private Task<JsonArray> HistoryAsync(ArrMatch match, CancellationToken ct) =>
        ListAsync(movies ? $"{Api}history/movie?movieId={match.TitleId}" : $"{Api}history/series?seriesId={match.TitleId}", ct);

    private Task<JsonArray> EpisodesAsync(int seriesId, CancellationToken ct) => ListAsync($"{Api}episode?seriesId={seriesId}&includeEpisodeFile=true", ct);

    [GeneratedRegex("^Existing file|upgrade|history", RegexOptions.IgnoreCase)]
    private static partial Regex AboutExistingFile();

    [GeneratedRegex("^Not an? .*upgrade", RegexOptions.IgnoreCase)]
    private static partial Regex NotAnUpgrade();
}
