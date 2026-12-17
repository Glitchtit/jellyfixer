using System.Globalization;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>An open issue about one movie or episode.</summary>
public record SeerrIssue(int Id, ProblemKind Kind, int? MovieTmdb, int? SeriesTvdb, int Season, int Episode, string User, string Note);

public class SeerrClient(HttpClient http, string url, string key) : ServiceClient(http, "Seerr", url, key)
{
    private const int MaxIssues = 100;

    /// <summary>
    /// Every open issue's id, and the issues that are about one file. "Other" issues and whole seasons stay with the owner.
    /// shortcut: sees the newest 100 open issues, add paging if more are ever open at once.
    /// </summary>
    /// <returns>Complete is false when there were more than fit, so a missing id doesn't mean that issue was closed.</returns>
    public async Task<(HashSet<int> Open, List<SeerrIssue> Usable, bool Complete)> OpenIssuesAsync(CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, $"/api/v1/issue?take={MaxIssues}&filter=open&sort=added", ct).ConfigureAwait(false);
        if (answer?["results"] is not JsonArray results)
        {
            throw new ServiceException("Seerr gave an unexpected answer. Check its address.", Failure.Broken);
        }

        return (results.Select(i => (int)i!["id"]!).ToHashSet(), results.Select(Parse).OfType<SeerrIssue>().ToList(), results.Count < MaxIssues);
    }

    public Task CommentAsync(int issue, string message, CancellationToken ct) => SendAsync(HttpMethod.Post, Path(issue, "comment"), ct, new { message });

    public Task ResolveAsync(int issue, CancellationToken ct) => SendAsync(HttpMethod.Post, Path(issue, "resolved"), ct);

    private static string Path(int issue, string action) => string.Create(CultureInfo.InvariantCulture, $"/api/v1/issue/{issue}/{action}");

    private static SeerrIssue? Parse(JsonNode? issue)
    {
        ProblemKind? kind = (int?)issue!["issueType"] switch { 1 => ProblemKind.Video, 2 => ProblemKind.Audio, 3 => ProblemKind.Subtitles, _ => null };
        var media = issue["media"];
        var movie = (string?)media?["mediaType"] == "movie";
        var (season, episode) = ((int?)issue["problemSeason"] ?? 0, (int?)issue["problemEpisode"] ?? 0);
        var id = (int?)media?[movie ? "tmdbId" : "tvdbId"];
        if (kind is null || id is null || (!movie && episode == 0))
        {
            return null;
        }

        // The description is the first comment.
        var note = (issue["comments"] as JsonArray)?.MinBy(c => (int)c!["id"]!)?["message"];
        return new SeerrIssue(
            (int)issue["id"]!, kind.Value, movie ? id : null, movie ? null : id, season, episode, (string?)issue["createdBy"]?["displayName"] ?? "someone", ((string?)note ?? string.Empty).Trim());
    }
}
