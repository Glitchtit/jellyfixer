using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.JellyFixer.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.JellyFixer.Tests;

/// <summary>Answers HTTP requests from a function and remembers them.</summary>
public class FakeHttp(Func<HttpRequestMessage, string, object?> answer) : HttpMessageHandler
{
    public List<(string Call, string Body)> Calls { get; } = [];

    public IEnumerable<string> Writes => Calls.Select(c => c.Call).Where(c => !c.StartsWith("GET ", StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add(($"{request.Method} {request.RequestUri!.PathAndQuery}", body));
        var result = answer(request, body);
        return result is HttpStatusCode code
            ? new HttpResponseMessage(code) { Content = new StringContent("broken") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result is null ? string.Empty : JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") };
    }
}

public class Clock : TimeProvider
{
    public DateTimeOffset Time { get; set; } = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Time;
}

/// <summary>A Radarr with one movie and a Sonarr with one series (episodes 11 and 12 from one pack, 13 alone).</summary>
public class World
{
    public const string MoviePath = "/data/movies/Film (2020)/Film (2020).mkv";

    public World()
    {
        Http = new FakeHttp(Answer);
        Config = new PluginConfiguration { DryRun = false, AnthropicKey = "a", RadarrUrl = "http://radarr", RadarrKey = "SECRET", SonarrUrl = "http://sonarr", SonarrKey = "SECRET", BazarrUrl = "http://bazarr", BazarrKey = "SECRET" };
        Clients = new ServiceClients(new HttpClient(Http), () => Config);
    }

    public FakeHttp Http { get; }

    public PluginConfiguration Config { get; }

    public ServiceClients Clients { get; }

    public string RecycleBin { get; set; } = "/data/media/.recycle";

    public (int Id, string Name) MovieFile { get; set; } = (1, "Film (2020).mkv");

    public List<object> Releases { get; set; } = [Release("GOOD"), Release("BETTER")];

    public List<object> Queue { get; set; } = [];

    public List<object> Preview { get; set; } = [];

    public Clock Clock { get; } = new();

    /// <summary>Gets what Radarr recorded: a grab (download D5) for each release posted, and imports added by tests.</summary>
    public List<object> MovieHistory { get; } = [History(70, "downloadFolderImported", "OLD", file: 1), History(69, "grabbed", "OLD")];

    public void Import(int file, string download) => MovieHistory.Add(History(100 + file, "downloadFolderImported", download, file: file));

    /// <summary>Gets or sets an answer that replaces the normal one, for outages and errors.</summary>
    public Func<string, object?>? Override { get; set; }

    public static object Release(string title, string[]? rejections = null, int movie = 1) => new
    {
        guid = title, indexerId = 3, title, quality = new { quality = new { name = "WEBDL-1080p" } }, size = 4_000_000_000, age = 3, protocol = "usenet",
        languages = new[] { new { name = "English" } }, downloadAllowed = true, mappedMovieId = movie, rejections = rejections ?? []
    };

    public static object Queued(string title, string state = "downloading", int id = 5) => new
    {
        id, movieId = 1, downloadId = "D" + id, title, status = state == "downloading" ? "downloading" : "completed", trackedDownloadState = state, statusMessages = Array.Empty<object>()
    };

    public static object Previewed(string? rejection, int movie = 1) => new
    {
        path = "/downloads/x.mkv", movie = new { id = movie }, rejections = rejection is null ? Array.Empty<object>() : [new { reason = rejection }]
    };

    private static object Episode(int id, int number, int file) => new
    {
        id, episodeNumber = number, seasonNumber = 1, runtime = 40, episodeFile = new { id = file, path = $"/data/media/TV/Show/S01/Show - S01E{(file == 22 ? "02-E03" : "01")}.mkv" }
    };

    private static object History(int id, string type, string download, int? episode = null, int? file = null) => new
    {
        id, eventType = type, downloadId = download, episodeId = episode ?? 0, data = new Dictionary<string, string> { ["fileId"] = $"{file}" }
    };

    private object? Answer(HttpRequestMessage request, string body)
    {
        var call = $"{request.Method} {request.RequestUri!.Host} {request.RequestUri.PathAndQuery}";
        if (Override?.Invoke(call) is { } special)
        {
            return special;
        }

        if (call == "POST radarr /api/v3/release")
        {
            var title = JsonDocument.Parse(body).RootElement.GetProperty("guid").GetString();
            MovieHistory.Add(new { id = 200, eventType = "grabbed", downloadId = "d5", sourceTitle = title, date = Clock.Time.ToString("O"), data = new { } });
            return null;
        }

        var movie = new
        {
            id = 1, path = "/data/media/Films/Film (2020)", runtime = 100, originalLanguage = new { name = "English" },
            movieFile = MovieFile.Id == 0 ? null : new { id = MovieFile.Id, path = $"/data/media/Films/Film (2020)/{MovieFile.Name}", sceneName = "ORIGINAL" }
        };
        return request.RequestUri.PathAndQuery.Replace("/api/v3/", string.Empty, StringComparison.Ordinal) switch
        {
            "config/mediamanagement" => new { recycleBin = RecycleBin },
            "movie/1" => movie,
            var p when p.StartsWith("movie", StringComparison.Ordinal) => new[] { movie },
            var p when p.StartsWith("series", StringComparison.Ordinal) => new[] { new { id = 7, path = "/data/media/TV/Show", runtime = 40 } },
            var p when p.StartsWith("episode?", StringComparison.Ordinal) => new[] { Episode(11, 1, 21), Episode(12, 2, 22), Episode(13, 3, 22) },
            var p when p.StartsWith("release?", StringComparison.Ordinal) => Releases,
            var p when p.StartsWith("queue?", StringComparison.Ordinal) => new { records = Queue },
            var p when p.StartsWith("manualimport", StringComparison.Ordinal) => Preview,
            var p when p.StartsWith("history/movie", StringComparison.Ordinal) => MovieHistory,
            var p when p.StartsWith("history/series", StringComparison.Ordinal) => new[]
            {
                History(80, "downloadFolderImported", "PACK", 11, 21), History(79, "grabbed", "PACK", 11), History(78, "grabbed", "PACK", 14),
                History(90, "downloadFolderImported", "PAIR", 12, 22), History(89, "grabbed", "PAIR", 12), History(88, "grabbed", "PAIR", 13)
            },
            _ => null
        };
    }
}

public sealed class TempStore : IDisposable
{
    public TempStore() => Store = Open();

    public string Folder { get; } = Directory.CreateTempSubdirectory("jellyfixer").FullName;

    public string FilePath => Path.Combine(Folder, "reports.json");

    public ReportStore Store { get; private set; }

    public ReportStore Open() => Store = new ReportStore(FilePath, NullLogger<ReportStore>.Instance);

    public void Dispose() => Directory.Delete(Folder, true);
}
