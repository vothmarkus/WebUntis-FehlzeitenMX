using System.Diagnostics;
using System.Globalization;

namespace WebUntisAuswertung.Core;

internal sealed record OpenPeriod(DateOnly Day, TimeOnly Start, TimeOnly End, string ClassName, string Subject,
    bool AttendanceMissing, bool ContentMissing, string Key = "", bool AttendanceAction = false)
{
    public string DateLabel => Day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    public string TimeLabel => $"{Start:HH:mm}–{End:HH:mm}";
    public string Caption => $"{ClassName} · {Subject}\n{DateLabel} · {TimeLabel}";
    public bool Needs(OpenPeriodAction action) => action == OpenPeriodAction.Content ? ContentMissing : AttendanceMissing;

    public string Missing => (AttendanceMissing, ContentMissing) switch
    {
        (true, true) => "Abwesenheitskontrolle und Lehrstoff",
        (true, false) => "Abwesenheitskontrolle",
        (false, true) => "Lehrstoff",
        _ => ""
    };

    public static string CountLabel(int count) => count switch
    {
        0 => "Keine offenen Stunden",
        1 => "1 offene Stunde",
        _ => $"{count} offene Stunden"
    };
}

internal sealed record OpenPeriodPage(int Number, string Key, bool HasNext, OpenPeriodRow[] Rows);

internal sealed record OpenPeriodRow(string DateAndTime, string ClassName, string Subject, bool AttendanceMissing, bool ContentMissing,
    string Key = "", bool AttendanceAction = false)
{
    public OpenPeriod? Parse()
    {
        var dateAndRange = DateAndTime.Split(' ', 2, StringSplitOptions.TrimEntries);
        if (dateAndRange is not [var date, var range] || CsvReport.ReadDay(date) is not { } day ||
            range.Split(['-', '–', '—'], StringSplitOptions.TrimEntries) is not [var from, var to] ||
            CsvReport.ReadTime(from) is not { } start || CsvReport.ReadTime(to) is not { } end || start >= end)
            return null;
        return new OpenPeriod(day, start, end, ClassName, Subject, AttendanceMissing, ContentMissing, Key, AttendanceAction);
    }
}

internal static class OpenPeriodReader
{
    public static async Task<OpenPeriod[]?> ReadAsync(
        Func<string, CancellationToken, Task<ReportState?>> command, CancellationToken token)
    {
        var entries = new List<OpenPeriod>();
        var invalid = false;
        var completed = await VisitPagesAsync(command, AddEntries, token);
        return completed && !invalid ? entries.OrderByDescending(row => row.Day).ThenByDescending(row => row.Start)
            .ThenBy(row => row.ClassName, StringComparer.CurrentCultureIgnoreCase).ToArray() : null;

        bool AddEntries(OpenPeriodPage page)
        {
            foreach (var row in page.Rows.Where(row => row.AttendanceMissing || row.ContentMissing))
            {
                if (row.Parse() is not { } period)
                {
                    invalid = true;
                    return true;
                }
                entries.Add(period);
            }
            return false;
        }
    }

    public static async Task<(bool Reliable, OpenPeriod? Match)> FindAsync(OpenPeriod expected,
        Func<string, CancellationToken, Task<ReportState?>> command, CancellationToken token)
    {
        if (expected.Key.Length == 0) return (false, null);
        OpenPeriod? result = null;
        var ambiguous = false;
        var completed = await VisitPagesAsync(command, page =>
        {
            var matches = page.Rows.Where(row => row.Key == expected.Key).ToArray();
            if (matches.Length == 0) return false;
            if (matches is [var row] && row.Parse() is { } match &&
                match.Day == expected.Day && match.Start == expected.Start && match.End == expected.End &&
                match.ClassName == expected.ClassName && match.Subject == expected.Subject)
                result = match;
            else ambiguous = true;
            return true;
        }, token);
        return completed && !ambiguous ? (true, result) : (false, null);
    }

    private static async Task<bool> VisitPagesAsync(
        Func<string, CancellationToken, Task<ReportState?>> command, Func<OpenPeriodPage, bool> stop, CancellationToken token)
    {
        var waiting = Stopwatch.StartNew();
        var expectedPage = 1;
        string? previousKey = null;
        string? observedKey = null;
        while (waiting.Elapsed < TimeSpan.FromSeconds(15))
        {
            token.ThrowIfCancellationRequested();
            var state = await command("openPeriods", token);
            if (state == null || state.Stage is "login" or "external" or "denied" or "wrongYear") return false;
            if (state.OpenPeriods is { } page && page.Number == expectedPage && page.Key != previousKey)
            {
                // Wait for the table to settle after navigation or a page change.
                if (page.Key == observedKey)
                {
                    if (stop(page) || !page.HasNext) return true;
                    if (await command("nextOpenPeriods", token) is not { OpenPeriodsAdvanced: true }) return false;
                    expectedPage++;
                    previousKey = page.Key;
                    observedKey = null;
                    waiting.Restart();
                }
                else observedKey = page.Key;
            }
            else observedKey = null;
            await Task.Delay(180, token);
        }
        return false;
    }
}
