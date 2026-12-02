using System.Diagnostics;
using System.Globalization;
using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Core.WebUntisReports;

namespace WebUntisAuswertung.Mobile;

internal sealed record OpenPeriodUpdate(OpenPeriod? Period, string? Issue = null);

internal sealed partial class AndroidReports
{
    public async Task<OpenPeriod[]> OpenPeriodsAsync(int year, IProgress<string> progress, CancellationToken token,
        bool allowSignIn = true)
    {
        await supplements.WaitAsync(token);
        try
        {
            var entries = await WithOpenPeriodsPageAsync(year, progress, token, allowSignIn, command => OpenPeriodReader.ReadAsync(command, token))
                ?? throw new InvalidOperationException("WebUntis hat die offenen Stunden für das aktuelle Schuljahr nicht vollständig geliefert.");
            await sessionConfirmed(token);
            return entries;
        }
        finally { supplements.Release(); }
    }

    private async Task<T> WithOpenPeriodsPageAsync<T>(int year, IProgress<string> progress, CancellationToken token, bool allowSignIn,
        Func<Func<string, CancellationToken, Task<ReportState?>>, Task<T>> read)
    {
        try { return await ReadAsync(requireYear: true); }
        catch (OpenPeriodsSchoolYearException) { }
        catch (WebUntisSignInRequiredException) when (allowSignIn) { }

        var reportPage = await OpenReportsAsync(progress, token, allowSignIn: allowSignIn);
        if (reportPage.GlobalYear is { } shown && shown != year.ToString(CultureInfo.InvariantCulture))
            await SelectYearAsync(year, token);
        return await ReadAsync(requireYear: false);

        Task<T> ReadAsync(bool requireYear)
        {
            token.ThrowIfCancellationRequested();
            progress.Report("Offene Stunden werden aus WebUntis geladen …");
            reload = true;
            view.Go(OpenPeriods);
            return read(async (command, readToken) =>
            {
                var state = await ReadOpenPeriodPageAsync(command, year, readToken);
                if (state?.Stage == "wrongYear" || requireYear && state is { OpenPeriods: not null, GlobalYear: null })
                    throw new OpenPeriodsSchoolYearException();
                return state;
            });
        }
    }

    private async Task<ReportState?> ReadOpenPeriodPageAsync(string action, int year, CancellationToken token,
        OpenPeriod? period = null, OpenPeriodAction? periodAction = null, OpenPeriodForm? original = null, string? content = null)
    {
        if (view.Navigating) return new ReportState();
        if (view.MainStatus == 401) throw new WebUntisSignInRequiredException();
        if (view.MainStatus >= 400 || view.MainLoadFailed) return null;
        var state = await CommandAsync(action, token, year: year, period: period, periodAction: periodAction,
            originalPeriodForm: original, periodNewContent: content, openBrowserLogin: !IsPage(OpenPeriods));
        if (state.Stage is "login" or "external" or "browserWelcome") throw new WebUntisSignInRequiredException();
        return state;
    }

    public async Task<(OpenPeriod? Period, OpenPeriodForm? Form)> ReadOpenPeriodAttendanceAsync(OpenPeriod period,
        IProgress<string> progress, CancellationToken token)
    {
        await supplements.WaitAsync(token);
        try
        {
            var year = SchoolYears.StartYear(period.Day);
            var current = await FindOpenPeriodAsync(period, year, progress, token);
            if (current == null || !current.AttendanceAction && !current.AttendanceMissing) return (current, null);
            var form = await OpenPeriodFormAsync(current, OpenPeriodAction.Attendance, year, token);
            if (form != null) return (current, form);
            current = await FindOpenPeriodAsync(period, year, progress, token);
            if (current?.AttendanceMissing != true) return (current, null);
            throw new InvalidOperationException("WebUntis hat die Abwesenheitsliste für diese Stunde nicht vollständig angezeigt.");
        }
        finally { supplements.Release(); }
    }

    public async Task<OpenPeriodUpdate> SubmitOpenPeriodFormAsync(OpenPeriod period, OpenPeriodAction action, OpenPeriodForm? reviewed,
        string? content, IProgress<string> progress, CancellationToken token)
    {
        await supplements.WaitAsync(token);
        try
        {
            var year = SchoolYears.StartYear(period.Day);
            var current = await FindOpenPeriodAsync(period, year, progress, token);
            if (current?.Needs(action) != true) return AlreadyCompleted(current);

            var form = await OpenPeriodFormAsync(current, action, year, token);
            if (form == null)
            {
                var latest = await FindOpenPeriodAsync(period, year, progress, token);
                if (latest?.Needs(action) != true) return AlreadyCompleted(latest);
                throw new InvalidOperationException("WebUntis hat das Formular für diese Stunde nicht vollständig angezeigt.");
            }
            const string changedAbsences = "Die Abwesenheiten wurden in WebUntis geändert. Öffne die Stunde und prüfe die aktuelle Liste.";

            if (action == OpenPeriodAction.Content)
            {
                if (string.IsNullOrWhiteSpace(content))
                    throw new InvalidOperationException("Trage zuerst einen Lehrstoff ein.");
                if (form.Content == null)
                    throw new InvalidOperationException("WebUntis hat das Lehrstofffeld nicht vollständig angezeigt.");
                if (!string.IsNullOrWhiteSpace(form.Content))
                    return new(current, "In WebUntis steht inzwischen Lehrstoff für diese Stunde.");
                var input = await ReadOpenPeriodPageAsync("fillOpenPeriodContent", year, token, current, action, form, content);
                if (input is not { OpenPeriodInputSet: true })
                    throw new InvalidOperationException(input?.Error ?? "Das Lehrstofffeld wurde in WebUntis geändert.");
            }
            else if (!form.HasSubmitControl) return await VerifyAsync(changedAbsences);
            else if (reviewed == null || !form.Absences.SequenceEqual(reviewed.Absences, StringComparer.Ordinal))
                throw new InvalidOperationException(changedAbsences);

            progress.Report(action == OpenPeriodAction.Content ? "Lehrstoff wird gespeichert …" : "Abwesenheitskontrolle wird bestätigt …");
            var submitted = await WaitForPeriodStateAsync(year, action, "submitOpenPeriodForm", token,
                state => state.OpenPeriodX.HasValue && state.OpenPeriodY.HasValue, current, form, content, seconds: 4);
            if (!await TapPeriodControlAsync(submitted, token))
            {
                if (action == OpenPeriodAction.Attendance) return await VerifyAsync(changedAbsences);
                throw new InvalidOperationException("WebUntis hat das Speichern für diese Stunde gerade nicht angeboten.");
            }

            await WaitForPeriodStateAsync(year, action, "openPeriodForm", token,
                state => state.OpenPeriodForm is not { HasSubmitControl: true }, current, seconds: 8);
            return await VerifyAsync("WebUntis hat die Änderung noch nicht bestätigt. Aktualisiere die Liste und prüfe die Stunde.");

            OpenPeriodUpdate AlreadyCompleted(OpenPeriod? latest) => new(latest, action == OpenPeriodAction.Content
                ? "In WebUntis ist für diese Stunde keine Lehrstoffeingabe mehr offen." : null);

            async Task<OpenPeriodUpdate> VerifyAsync(string message)
            {
                var verified = await FindOpenPeriodAsync(period, year, progress, token);
                if (verified?.Needs(action) == true) throw new InvalidOperationException(message);
                return new(verified);
            }
        }
        finally { supplements.Release(); }
    }

    private async Task<OpenPeriod?> FindOpenPeriodAsync(OpenPeriod period, int year, IProgress<string> progress, CancellationToken token)
    {
        var (reliable, current) = await WithOpenPeriodsPageAsync(year, progress, token, allowSignIn: false,
            command => OpenPeriodReader.FindAsync(period, command, token));
        if (!reliable) throw new InvalidOperationException("WebUntis hat den aktuellen Stand dieser Stunde nicht vollständig geliefert.");
        return current;
    }

    private async Task<OpenPeriodForm?> OpenPeriodFormAsync(OpenPeriod current, OpenPeriodAction action, int year, CancellationToken token)
    {
        var target = await WaitForPeriodStateAsync(year, action, "openPeriodAction", token,
            state => state.OpenPeriodX.HasValue && state.OpenPeriodY.HasValue, current, seconds: 3);
        if (!await TapPeriodControlAsync(target, token)) return null;

        var form = await WaitForPeriodStateAsync(year, action, "openPeriodForm", token,
            state => state.OpenPeriodForm != null, current);
        return form?.OpenPeriodForm;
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

    private sealed class OpenPeriodsSchoolYearException()
        : InvalidOperationException("WebUntis hat das Schuljahr der offenen Stunden nicht bestätigt.");
}
