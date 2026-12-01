using System.Diagnostics;
using System.Globalization;
using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Core.WebUntisReports;

namespace WebUntisAuswertung.Mobile;

internal sealed partial class AndroidReports
{
    private async Task OpenPeriodsPageAsync(int year, IProgress<string> progress, CancellationToken token)
    {
        var reportPage = await OpenReportsAsync(progress, token);
        if (reportPage.GlobalYear is { } shown && shown != year.ToString(CultureInfo.InvariantCulture))
            await SelectYearAsync(year, token);

        progress.Report("Offene Stunden werden aus WebUntis geladen …");
        reload = true;
        view.Go(OpenPeriods);
    }

    private async Task<ReportState?> ReadOpenPeriodPageAsync(string action, int year, CancellationToken token,
        OpenPeriod? period = null, OpenPeriodAction? periodAction = null, OpenPeriodForm? original = null, string? content = null)
    {
        if (view.Navigating) return new ReportState();
        if (view.MainStatus == 401) throw new WebUntisSignInRequiredException();
        if (view.MainStatus >= 400 || view.MainLoadFailed) return null;
        var state = await CommandAsync(action, token, year: year, period: period, periodAction: periodAction,
            originalPeriodForm: original, periodNewContent: content);
        if (state.Stage is "login" or "external") throw new WebUntisSignInRequiredException();
        return state;
    }

    public async Task<OpenPeriodForm> ReadOpenPeriodFormAsync(OpenPeriod period, OpenPeriodAction action,
        IProgress<string> progress, CancellationToken token)
    {
        await supplements.WaitAsync(token);
        try { return await OpenPeriodFormAsync(period, action, progress, token); }
        finally { supplements.Release(); }
    }

    public async Task<OpenPeriod[]> SubmitOpenPeriodFormAsync(OpenPeriod period, OpenPeriodAction action, OpenPeriodForm original,
        string? content, IProgress<string> progress, CancellationToken token)
    {
        await supplements.WaitAsync(token);
        try
        {
            var year = SchoolYears.StartYear(period.Day);
            var current = await OpenPeriodFormAsync(period, action, progress, token);
            if (current.Content != original.Content || !current.Absences.SequenceEqual(original.Absences, StringComparer.Ordinal))
                throw new InvalidOperationException("Die Stunde wurde in WebUntis geändert. Öffne sie erneut und prüfe den aktuellen Stand.");

            if (action == OpenPeriodAction.Content)
            {
                if (string.IsNullOrWhiteSpace(content))
                    throw new InvalidOperationException("Trage zuerst einen Lehrstoff ein.");
                var input = await ReadOpenPeriodPageAsync("fillOpenPeriodContent", year, token, period, action, current, content);
                if (input is not { OpenPeriodInputSet: true })
                    throw new InvalidOperationException(input?.Error ?? "Das Lehrstofffeld ist in WebUntis nicht mehr verfügbar.");
            }

            progress.Report(action == OpenPeriodAction.Content ? "Lehrstoff wird gespeichert …" : "Abwesenheitskontrolle wird bestätigt …");
            var submitted = await WaitForPeriodStateAsync(year, action, "submitOpenPeriodForm", token,
                state => state.OpenPeriodX.HasValue && state.OpenPeriodY.HasValue, period, current, content, seconds: 4);
            if (!await TapPeriodControlAsync(submitted, token))
                throw new InvalidOperationException("WebUntis bietet die Aktion für diese Stunde gerade nicht an.");

            await WaitForPeriodStateAsync(year, action, "openPeriodForm", token,
                state => !view.Navigating && state.OpenPeriodForm is not { HasSubmitControl: true }, period, seconds: 8);
            await OpenPeriodsPageAsync(year, progress, token);
            var entries = await OpenPeriodReader.ReadAsync((command, readToken) => ReadOpenPeriodPageAsync(command, year, readToken), token);
            if (entries == null || entries.Any(entry => entry.Key == period.Key &&
                (action == OpenPeriodAction.Content ? entry.ContentMissing : entry.AttendanceMissing)))
                throw new InvalidOperationException("WebUntis hat die Änderung noch nicht bestätigt. Aktualisiere die Liste und prüfe den Eintrag.");
            return entries;
        }
        finally { supplements.Release(); }
    }

    private async Task<OpenPeriodForm> OpenPeriodFormAsync(OpenPeriod period, OpenPeriodAction action,
        IProgress<string> progress, CancellationToken token)
    {
        var year = SchoolYears.StartYear(period.Day);
        await OpenPeriodsPageAsync(year, progress, token);
        var current = await OpenPeriodReader.FindAsync(period, (command, readToken) => ReadOpenPeriodPageAsync(command, year, readToken), token);
        if (current == null)
            throw new InvalidOperationException("Diese Stunde ist in WebUntis nicht mehr offen. Aktualisiere die Liste.");

        var target = await WaitForPeriodStateAsync(year, action, "openPeriodAction", token,
            state => state.OpenPeriodX.HasValue && state.OpenPeriodY.HasValue, current, seconds: 3);
        if (!await TapPeriodControlAsync(target, token))
            throw new InvalidOperationException(action == OpenPeriodAction.Content
                ? "WebUntis bietet für diese Stunde keine Lehrstoffeingabe an."
                : "WebUntis bietet für diese Stunde keine Abwesenheitsansicht an.");

        var form = await WaitForPeriodStateAsync(year, action, "openPeriodForm", token,
            state => state.OpenPeriodForm != null, current);
        return form?.OpenPeriodForm
            ?? throw new InvalidOperationException("WebUntis hat das Formular für diese Stunde nicht vollständig angezeigt.");
    }

    private async Task<ReportState?> WaitForPeriodStateAsync(int year, OpenPeriodAction action, string command,
        CancellationToken token, Func<ReportState, bool> accept, OpenPeriod period, OpenPeriodForm? original = null,
        string? content = null, int seconds = 12)
    {
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var state = await ReadOpenPeriodPageAsync(command, year, token, period, action, original, content);
            if (state == null || state.Stage is "denied" or "wrongYear") return null;
            if (!view.Navigating && accept(state)) return state;
            await Task.Delay(200, token);
        }
        return null;
    }

    private Task<bool> TapPeriodControlAsync(ReportState? state, CancellationToken token) =>
        state is { OpenPeriodX: { } x, OpenPeriodY: { } y } ? view.TapAsync(x, y, token) : Task.FromResult(false);
}
