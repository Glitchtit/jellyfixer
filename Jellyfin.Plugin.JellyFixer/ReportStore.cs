using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>
/// All reports, in one JSON file.
/// shortcut: rewrites the whole file on each change, move to SQLite if reports reach the thousands.
/// </summary>
public class ReportStore
{
    internal const int MaxNotes = 5;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string? _file;
    private readonly List<Report> _reports;

    public ReportStore(string file, ILogger<ReportStore> logger)
    {
        _file = file;
        _reports = [];
        if (!File.Exists(file))
        {
            return;
        }

        try
        {
            _reports = JsonSerializer.Deserialize<List<Report>>(File.ReadAllText(file)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Must not throw: this runs while Jellyfin starts, and would stop it.
            var aside = $"{file}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                File.Move(file, aside);
                logger.LogError(ex, "The report file could not be read. Kept it as {File} and started empty", aside);
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
                _file = null;
                logger.LogError(ex, "The report file {File} can't be read or moved. Reports are kept in memory only until that is fixed", file);
            }
        }
    }

    /// <summary>Adds a report, or adds its note to the open report for the same title. Returns the one that counts.</summary>
    public Report Add(Report report)
    {
        lock (_lock)
        {
            var open = _reports.FirstOrDefault(r => r.IsOpen && r.Key == report.Key);
            if (open is null)
            {
                report.Log($"{report.User} reported: {report.Kind}");
                _reports.Add(report);
            }
            else
            {
                open.AlsoFromButton |= open.SeerrIssues.Count == 0 || report.SeerrIssues.Count == 0;
                open.SeerrIssues.AddRange(report.SeerrIssues);

                // The agent reads the notes, so a different complaint must show there even without a text.
                var notes = report.Notes.Count == 0 && report.Kind != open.Kind ? ["no details given"] : report.Notes;
                open.Notes.AddRange(notes.Select(n => $"({report.Kind}) {n}").Except(open.Notes).Take(MaxNotes - open.Notes.Count));
                if (open.Steps.Count(s => s.Text.Contains(" also reported: ", StringComparison.Ordinal)) < MaxNotes)
                {
                    open.Log($"{report.User} also reported: {report.Kind}");
                }
            }

            Save();
            return Clone(open ?? report);
        }
    }

    /// <summary>Changes a report and saves. Everything that edits a report goes through here.</summary>
    public Report Update(Guid id, Action<Report> change)
    {
        lock (_lock)
        {
            var report = _reports.Single(r => r.Id == id);
            change(report);
            Save();
            return Clone(report);
        }
    }

    public Report? Latest(string key)
    {
        lock (_lock)
        {
            return _reports.LastOrDefault(r => r.Key == key) is { } r ? Clone(r) : null;
        }
    }

    public List<Report> All()
    {
        lock (_lock)
        {
            return _reports.ConvertAll(Clone);
        }
    }

    private static Report Clone(Report r) => JsonSerializer.Deserialize<Report>(JsonSerializer.Serialize(r))!;

    private void Save()
    {
        if (_file is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_reports, Json));
        File.Move(temp, _file, true);
    }
}
