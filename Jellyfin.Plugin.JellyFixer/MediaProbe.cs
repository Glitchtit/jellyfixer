using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.JellyFixer;

/// <param name="Language">Two-letter code, or null when the file doesn't say.</param>
public record Track(string Codec, string? Language, string? Title, int? Channels, bool Default, bool Forced);

/// <summary>What ffprobe and a short decode test say about a file. <see cref="Error"/> is set when it can't be read.</summary>
public record MediaFacts(string? Error, double Seconds, string Video, List<Track> Audio, List<Track> Subtitles, List<string> SubtitleFiles, List<string> DecodeErrors);

public interface IMediaProbe
{
    Task<MediaFacts> InspectAsync(string path, CancellationToken ct);

    /// <summary>Whether a subtitle file beside the video was written after this time.</summary>
    bool SubtitleWrittenSince(string videoPath, DateTime sinceUtc);
}

public class MediaProbe(IMediaEncoder encoder, ILocalizationManager localization) : IMediaProbe
{
    private const int SampleSeconds = 30;
    private static readonly string[] SubtitleExtensions = [".srt", ".ass", ".ssa", ".vtt", ".sub", ".sup"];

    /// <summary>Checks a replacement. Returns null when it is fine, otherwise what is wrong with it.</summary>
    /// <param name="expectedSeconds">
    /// Acceptable runtimes: from the metadata, and from the old file. Zero means unknown. Two different releases
    /// agreeing on a length says more than metadata, which is often rounded or wrong.
    /// </param>
    public static string? Verify(MediaFacts file, IEnumerable<double> expectedSeconds, IEnumerable<string> audio, IEnumerable<string> subtitles)
    {
        if (file.Error is not null)
        {
            return $"The new file can't be read: {file.Error}";
        }

        if (file.DecodeErrors.Count > 0)
        {
            return $"The new file has playback errors: {file.DecodeErrors[0]}";
        }

        var runtimes = expectedSeconds.Where(s => s > 0).ToList();
        if (runtimes.Count > 0 && !runtimes.Exists(s => Math.Abs(file.Seconds - s) <= s * 0.1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"The new file is {file.Seconds / 60:0} minutes long, expected about {runtimes[0] / 60:0}.");
        }

        if (file.Audio.Count == 0)
        {
            return "The new file has no audio.";
        }

        // A track without a language tag may be the right one, so only fully tagged files can fail.
        if (file.Audio.TrueForAll(t => t.Language is not null) && audio.FirstOrDefault(l => !file.Audio.Exists(t => t.Language == l)) is { } noAudio)
        {
            return $"The new file has no audio in \"{noAudio}\".";
        }

        if (file.Subtitles.TrueForAll(t => t.Language is not null)
            && subtitles.FirstOrDefault(l => !file.Subtitles.Exists(t => t.Language == l) && !file.SubtitleFiles.Exists(f => f.Split('.').Contains(l))) is { } noSubtitles)
        {
            return $"The new file has no subtitles in \"{noSubtitles}\".";
        }

        return null;
    }

    public async Task<MediaFacts> InspectAsync(string path, CancellationToken ct)
    {
        MediaFacts Unreadable(string error) => new(error, 0, string.Empty, [], [], [], []);
        if (!File.Exists(path))
        {
            return Unreadable("the file does not exist");
        }

        var (exit, output, errors) = await RunAsync(encoder.ProbePath, ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], ct).ConfigureAwait(false);
        if (exit != 0 || JsonNode.Parse(output) is not { } json)
        {
            return Unreadable(errors.Split('\n')[0].Replace(path, Path.GetFileName(path), StringComparison.Ordinal));
        }

        var streams = json["streams"] as JsonArray ?? [];
        var video = streams.FirstOrDefault(s => (string?)s!["codec_type"] == "video" && (int?)s["disposition"]?["attached_pic"] != 1);
        if (video is null)
        {
            return Unreadable("there is no video track");
        }

        _ = double.TryParse((string?)json["format"]?["duration"], CultureInfo.InvariantCulture, out var seconds);
        return new MediaFacts(
            null,
            seconds,
            $"{video["codec_name"]} {video["width"]}x{video["height"]} {video["pix_fmt"]} {video["color_transfer"]}",
            Tracks(streams, "audio"),
            Tracks(streams, "subtitle"),
            SubtitleFiles(path).Select(f => Path.GetFileName(f)!).ToList(),
            await DecodeAsync(path, seconds, ct).ConfigureAwait(false));
    }

    public bool SubtitleWrittenSince(string videoPath, DateTime sinceUtc) =>
        SubtitleFiles(videoPath).Any(f => File.GetLastWriteTimeUtc(f) >= sinceUtc);

    private static IEnumerable<string> SubtitleFiles(string videoPath)
    {
        var prefix = Path.GetFileNameWithoutExtension(videoPath) + ".";
        return Directory.EnumerateFiles(Path.GetDirectoryName(videoPath)!)
            .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.Ordinal) && SubtitleExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
    }

    private static async Task<(int Exit, string Output, string Errors)> RunAsync(string program, string[] arguments, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true })!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(true);
            return (-1, string.Empty, "reading the file took too long");
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw;
        }
    }

    /// <summary>Plays three short samples. A few complaints right after a jump are normal, so those are ignored.</summary>
    private async Task<List<string>> DecodeAsync(string path, double seconds, CancellationToken ct)
    {
        const int Tolerated = 20;
        var found = new List<string>();
        foreach (var part in new[] { 0.1, 0.5, 0.9 })
        {
            var start = (seconds * part).ToString("0", CultureInfo.InvariantCulture);
            var (exit, _, errors) = await RunAsync(
                encoder.EncoderPath,
                ["-nostdin", "-v", "error", "-ss", start, "-t", SampleSeconds.ToString(CultureInfo.InvariantCulture), "-i", path, "-map", "0:v:0", "-map", "0:a?", "-f", "null", "-"],
                ct).ConfigureAwait(false);
            var lines = errors.Replace(path, Path.GetFileName(path), StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (exit != 0 || lines.Length > Tolerated)
            {
                found.Add($"at {start} s: {lines.FirstOrDefault() ?? "decoding failed"} ({lines.Length} errors)");
            }
        }

        return found;
    }

    private List<Track> Tracks(JsonArray streams, string type) => streams.Where(s => (string?)s!["codec_type"] == type)
        .Select(s => new Track(
            (string?)s!["codec_name"] ?? "unknown",
            Normalize((string?)s["tags"]?["language"]),
            (string?)s["tags"]?["title"],
            (int?)s["channels"],
            (int?)s["disposition"]?["default"] == 1,
            (int?)s["disposition"]?["forced"] == 1)).ToList();

    private string? Normalize(string? language) =>
        string.IsNullOrEmpty(language) || language == "und" ? null : localization.FindLanguageInfo(language)?.TwoLetterISOLanguageName?.ToLowerInvariant() ?? language;
}
