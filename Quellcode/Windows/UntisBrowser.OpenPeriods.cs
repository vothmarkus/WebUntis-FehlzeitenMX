using System.Diagnostics;
using System.Globalization;
using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Core.WebUntisReports;

namespace WebUntisAuswertung;

internal sealed record OpenPeriodUpdate(OpenPeriod? Period, string? Issue = null);

internal sealed partial class UntisBrowser
{
    public async Task<OpenPeriod[]> OpenPeriodsAsync(int year, IProgress<string> progress, CancellationToken token)
    {
        loginCanceled = false;
        try
        {
            await InitializeAsync(token);
            var entries = await ReadAsync(requireYear: true);
            if (entries == null)
            {
                await OpenReportsForYearAsync(year, progress, token);
                entries = await ReadAsync(requireYear: false);
            }
            if (entries == null)
                throw new InvalidOperationException("WebUntis hat die offenen Stunden für das gewählte Schuljahr nicht vollständig geliefert.");
            if (!SessionConfirmed && persistLogin && view is { } browser)
                HasSavedLogin = await savedSession.SaveAsync(browser.CookieManager, token);
            SessionConfirmed = true;
            return entries;
        }
        finally { HideLogin(); }

        async Task<OpenPeriod[]?> ReadAsync(bool requireYear)
        {
            progress.Report("Offene Stunden werden aus WebUntis geladen …");
            try
            {
                var page = await OpenPeriodListPageAsync(year, token);
                var expected = year.ToString(CultureInfo.InvariantCulture);
                return await OpenPeriodReader.ReadAsync(async (command, readToken) =>
                {
                    var state = await ReadPeriodStateAsync(page, command, readToken);
                    return requireYear && state is { OpenPeriods: not null } && state.GlobalYear != expected ? null : state;
                }, token);
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        }
    }

    public async Task<(OpenPeriod? Period, OpenPeriodForm? Form)> ReadOpenPeriodAttendanceAsync(OpenPeriod period, CancellationToken token)
    {
        var (page, current) = await FindOpenPeriodAsync(period, token);
        if (current == null || !current.AttendanceAction && !current.AttendanceMissing) return (current, null);
        var form = await OpenPeriodFormAsync(page, current, OpenPeriodAction.Attendance, token);
        if (form != null) return (current, form);
        (_, current) = await FindOpenPeriodAsync(period, token);
        if (current?.AttendanceMissing != true) return (current, null);
        throw new InvalidOperationException("WebUntis hat die Abwesenheitsliste für diese Stunde nicht vollständig angezeigt.");
    }

    public async Task<OpenPeriodUpdate> SubmitOpenPeriodAsync(OpenPeriod period, OpenPeriodAction action,
        OpenPeriodForm? reviewed, string? content, CancellationToken token)
    {
        var (page, current) = await FindOpenPeriodAsync(period, token);
        if (current?.Needs(action) != true) return AlreadyCompleted(current);
        var form = await OpenPeriodFormAsync(page, current, action, token);
        if (form == null)
        {
            var (_, latest) = await FindOpenPeriodAsync(period, token);
            if (latest?.Needs(action) != true) return AlreadyCompleted(latest);
            throw new InvalidOperationException("WebUntis hat das Formular für diese Stunde nicht vollständig angezeigt.");
        }
        const string changed = "Die Abwesenheiten wurden in WebUntis geändert. Öffne die Stunde und prüfe die aktuelle Liste.";
        if (action == OpenPeriodAction.Content)
        {
            if (string.IsNullOrWhiteSpace(content))
                throw new InvalidOperationException("Trage zuerst einen Lehrstoff ein.");
            if (form.Content == null) throw new InvalidOperationException("WebUntis hat das Lehrstofffeld nicht vollständig angezeigt.");
            if (!string.IsNullOrWhiteSpace(form.Content))
                return new(current, "In WebUntis steht inzwischen Lehrstoff für diese Stunde.");
            var input = await ReadPeriodStateAsync(page, "fillOpenPeriodContent", token, current, action, form, content);
            if (input is not { OpenPeriodInputSet: true })
                throw new InvalidOperationException(input?.Error ?? "Das Lehrstofffeld wurde in WebUntis geändert.");
        }
        else if (!form.HasSubmitControl) return await VerifyAsync(changed);
        else if (reviewed == null || !form.Absences.SequenceEqual(reviewed.Absences, StringComparer.Ordinal))
            throw new InvalidOperationException(changed);

        var submit = await WaitForPeriodStateAsync(page, "submitOpenPeriodForm", current, action, token, HasTarget, 4, form, content);
        if (submit is not { OpenPeriodX: { } x, OpenPeriodY: { } y })
        {
            if (action == OpenPeriodAction.Attendance) return await VerifyAsync(changed);
            throw new InvalidOperationException("WebUntis hat das Speichern für diese Stunde gerade nicht angeboten.");
        }
        await ClickReportAsync(x, y, token, page.Browser);
        await WaitForPeriodStateAsync(page, "openPeriodForm", current, action, token,
            state => state.OpenPeriodForm is not { HasSubmitControl: true }, 8);
        return await VerifyAsync("WebUntis hat die Änderung noch nicht bestätigt. Aktualisiere die Liste und prüfe die Stunde.");

        OpenPeriodUpdate AlreadyCompleted(OpenPeriod? latest) => new(latest, action == OpenPeriodAction.Content
            ? "In WebUntis ist für diese Stunde keine Lehrstoffeingabe mehr offen." : null);

        async Task<OpenPeriodUpdate> VerifyAsync(string message)
        {
            var (_, verified) = await FindOpenPeriodAsync(period, token);
            if (verified?.Needs(action) == true) throw new InvalidOperationException(message);
            return new(verified);
        }
    }

    private async Task<(SupplementPage Page, OpenPeriod? Period)> FindOpenPeriodAsync(OpenPeriod period, CancellationToken token)
    {
        if (!SessionConfirmed) throw new InvalidOperationException("Melde dich bei WebUntis an und aktualisiere die offenen Stunden.");
        var page = await OpenPeriodListPageAsync(SchoolYears.StartYear(period.Day), token);
        var (reliable, current) = await OpenPeriodReader.FindAsync(period,
            (command, readToken) => ReadPeriodStateAsync(page, command, readToken), token);
        if (!reliable) throw new InvalidOperationException("WebUntis hat den aktuellen Stand dieser Stunde nicht vollständig geliefert.");
        return (page, current);
    }

    private async Task<SupplementPage> OpenPeriodListPageAsync(int year, CancellationToken token)
    {
        var page = await OpenSupplementPageAsync(OpenPeriods, year, token);
        page.Redirected = false;
        page.Status = 0;
        await NavigateSupplementAsync(page.Browser, OpenPeriods, token);
        return page;
    }

    private async Task<OpenPeriodForm?> OpenPeriodFormAsync(SupplementPage page, OpenPeriod period, OpenPeriodAction action,
        CancellationToken token)
    {
        var target = await WaitForPeriodStateAsync(page, "openPeriodAction", period, action, token, HasTarget, 3);
        if (target is not { OpenPeriodX: { } x, OpenPeriodY: { } y }) return null;
        await ClickReportAsync(x, y, token, page.Browser);
        var result = await WaitForPeriodStateAsync(page, "openPeriodForm", period, action, token,
            state => state.OpenPeriodForm != null, 12);
        return result?.OpenPeriodForm;
    }

    private static bool HasTarget(ReportState state) => state.OpenPeriodX.HasValue && state.OpenPeriodY.HasValue;

    private async Task<ReportState?> WaitForPeriodStateAsync(SupplementPage page, string command, OpenPeriod period, OpenPeriodAction action,
        CancellationToken token, Func<ReportState, bool> accept, int seconds, OpenPeriodForm? original = null, string? content = null)
    {
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var state = await ReadPeriodStateAsync(page, command, token, period, action, original, content);
            if (state == null || state.Stage is "login" or "external" or "denied" or "wrongYear") return null;
            if (accept(state)) return state;
            await Task.Delay(180, token);
        }
        return null;
    }

    private async Task<ReportState?> ReadPeriodStateAsync(SupplementPage page, string command, CancellationToken token,
        OpenPeriod? period = null, OpenPeriodAction? action = null, OpenPeriodForm? original = null, string? content = null)
    {
        token.ThrowIfCancellationRequested();
        if (page.Redirected || page.Status >= 400) return null;
        return await CommandAsync(command, token, targetSchoolYear: page.Year, target: page.Browser,
            period: period, periodAction: action, originalPeriodForm: original, periodNewContent: content);
    }
}
