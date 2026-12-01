using System.Diagnostics;
using System.Globalization;

namespace WebUntisAuswertung.Core;

internal sealed record OpenPeriod(DateOnly Day, TimeOnly Start, TimeOnly End, string ClassName, string Subject,
    bool AttendanceMissing, bool ContentMissing)
{
    public string DateLabel => Day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    public string TimeLabel => $"{Start:HH:mm}–{End:HH:mm}";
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

internal sealed record OpenPeriodRow(string DateAndTime, string ClassName, string Subject, bool AttendanceMissing, bool ContentMissing)
{
    public OpenPeriod? Parse()
    {
        var dateAndRange = DateAndTime.Split(' ', 2, StringSplitOptions.TrimEntries);
        if (dateAndRange is not [var date, var range] || CsvReport.ReadDay(date) is not { } day ||
            range.Split(['-', '–', '—'], StringSplitOptions.TrimEntries) is not [var from, var to] ||
            CsvReport.ReadTime(from) is not { } start || CsvReport.ReadTime(to) is not { } end || start >= end)
            return null;
        return new OpenPeriod(day, start, end, ClassName, Subject, AttendanceMissing, ContentMissing);
    }
}

internal static class OpenPeriodReader
{
    public static async Task<OpenPeriod[]?> ReadAsync(
        Func<string, CancellationToken, Task<ReportState?>> command, CancellationToken token)
    {
        var entries = new List<OpenPeriod>();
        var waiting = Stopwatch.StartNew();
        var expectedPage = 1;
        string? previousKey = null;
        string? observedKey = null;
        while (waiting.Elapsed < TimeSpan.FromSeconds(15))
        {
            token.ThrowIfCancellationRequested();
            var state = await command("openPeriods", token);
            if (state == null || state.Stage is "login" or "external" or "denied" or "wrongYear") return null;
            if (state.OpenPeriods is { } page && page.Number == expectedPage && page.Key != previousKey)
            {
                // Wait for the table to settle after navigation or a page change.
                if (page.Key == observedKey)
                {
                    foreach (var row in page.Rows.Where(row => row.AttendanceMissing || row.ContentMissing))
                    {
                        if (row.Parse() is not { } period) return null;
                        entries.Add(period);
                    }
                    if (!page.HasNext) return entries.OrderByDescending(row => row.Day).ThenByDescending(row => row.Start)
                        .ThenBy(row => row.ClassName, StringComparer.CurrentCultureIgnoreCase).ToArray();
                    if (await command("nextOpenPeriods", token) is not { OpenPeriodsAdvanced: true }) return null;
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
        return null;
    }
}
