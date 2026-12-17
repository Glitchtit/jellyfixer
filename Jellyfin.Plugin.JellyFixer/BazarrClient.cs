using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>A subtitle Bazarr can download.</summary>
public record SubtitleOffer(string Id, string Provider, string Language, string HearingImpaired, string Forced, string OriginalFormat, int Score, string Release);

/// <summary>An external subtitle file next to the video.</summary>
public record ExternalSubtitle(string Path, string Language, bool HearingImpaired, bool Forced);

public class BazarrClient(HttpClient http, string url, string key) : ServiceClient(http, "Bazarr", url, key)
{
    public async Task<string> VersionAsync(CancellationToken ct) =>
        (string?)(await SendAsync(HttpMethod.Get, "/api/system/status", ct).ConfigureAwait(false))?["data"]?["bazarr_version"] ?? "unknown";

    public async Task<List<ExternalSubtitle>> ExternalAsync(ArrMatch match, CancellationToken ct)
    {
        var path = IsMovie(match) ? $"/api/movies?radarrid[]={match.TitleId}" : $"/api/episodes?episodeid[]={match.EpisodeIds[0]}";
        var data = await SendAsync(HttpMethod.Get, path, ct).ConfigureAwait(false);
        var subtitles = (data?["data"] as JsonArray)?.FirstOrDefault()?["subtitles"] as JsonArray ?? [];
        return subtitles.Where(s => s!["path"] is not null)
            .Select(s => new ExternalSubtitle((string)s!["path"]!, (string)s["code2"]!, (bool?)s["hi"] == true, (bool?)s["forced"] == true))
            .DistinctBy(s => s.Path).ToList();
    }

    /// <summary>Searches the subtitle sites. Bazarr answers with an error when it can't reach the file.</summary>
    public async Task<List<SubtitleOffer>> SearchAsync(ArrMatch match, int max, CancellationToken ct)
    {
        var path = IsMovie(match) ? $"/api/providers/movies?radarrid={match.TitleId}" : $"/api/providers/episodes?episodeid={match.EpisodeIds[0]}";
        var data = await SendAsync(HttpMethod.Get, path, ct).ConfigureAwait(false);
        return (data?["data"] as JsonArray ?? []).Select(s => new SubtitleOffer(
                (string)s!["subtitle"]!,
                (string)s["provider"]!,
                (string?)s["language"] ?? "?",
                s["hearing_impaired"]?.ToString() ?? "False",
                s["forced"]?.ToString() ?? "False",
                s["original_format"]?.ToString() ?? "False",
                (int?)s["score"] ?? 0,
                string.Join(" / ", (s["release_info"] as JsonArray ?? []).Select(r => r?.ToString()).Take(3))))
            .OrderByDescending(s => s.Score).Take(max).ToList();
    }

    public Task DownloadAsync(ArrMatch match, SubtitleOffer offer, CancellationToken ct)
    {
        var query = $"hi={offer.HearingImpaired}&forced={offer.Forced}&original_format={offer.OriginalFormat}&provider={Uri.EscapeDataString(offer.Provider)}&subtitle={Uri.EscapeDataString(offer.Id)}";
        var path = IsMovie(match)
            ? $"/api/providers/movies?radarrid={match.TitleId}&{query}"
            : $"/api/providers/episodes?seriesid={match.TitleId}&episodeid={match.EpisodeIds[0]}&{query}";
        return SendAsync(HttpMethod.Post, path, ct);
    }

    public Task SyncAsync(ArrMatch match, ExternalSubtitle subtitle, CancellationToken ct)
    {
        var (type, id) = IsMovie(match) ? ("movie", match.TitleId) : ("episode", match.EpisodeIds[0]);
        return SendAsync(HttpMethod.Patch, $"/api/subtitles?action=sync&language={subtitle.Language}&path={Uri.EscapeDataString(subtitle.Path)}&type={type}&id={id}&forced={subtitle.Forced}&hi={subtitle.HearingImpaired}", ct);
    }

    private static bool IsMovie(ArrMatch match) => match.EpisodeIds.Count == 0;
}
