using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Android.Webkit;
using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Core.WebUntisReports;

namespace WebUntisAuswertung.Mobile;

internal sealed class WebUntisSignInRequiredException()
    : Exception("Melde dich bei WebUntis an, um die Daten zu aktualisieren.");

internal sealed partial class AndroidReports(MobileWebView view, Action<bool> showLogin, Func<bool, Task> showExcuse,
    Func<CancellationToken, Task> sessionConfirmed, AndroidMatrixCache? loginStore = null,
    Func<AndroidReports?>? getSupplementReports = null) : IReportSupplement
{
    private static readonly Uri School = new(Origin);
    // The WebViews share one session. Associate each CSV link with its request before starting another export.
    private static readonly SemaphoreSlim CsvExports = new(1);
    private readonly Dictionary<int, SchoolPeriod[]> schoolPeriods = [];
    private readonly SemaphoreSlim supplements = new(1);
    private bool reload = true;
    private bool allowMatrixSignIn;
    private Student? currentClass;
    internal static int MatrixSteps => Automatic.Count + 1;

    public async Task<(Student[] Classes, ReportRange SchoolYear)> ClassesAsync(IProgress<string> progress, CancellationToken token,
        bool allowSignIn = true)
    {
        try
        {
            var state = await OpenReportsAsync(progress, token, includeClasses: true, allowSignIn: allowSignIn);
            var current = SchoolYears.StartYear(DateOnly.FromDateTime(DateTime.Today));
            if (state.GlobalYear is { } shown && shown != current.ToString(CultureInfo.InvariantCulture))
            {
                await SelectYearAsync(current, token);
                await OpenReportsAsync(progress, token, includeClasses: true, allowSignIn: allowSignIn);
            }
            var year = await ReadSchoolYearAsync(token);
            if (year == null || SchoolYears.StartYear(year.From) != current) year = SchoolYears.CalendarRange(current);
            state = await CommandAsync("probe", token, includeClasses: true);
            Check(state);
            var classes = state.Classes.Where(item => item.Name.Length > 0).DistinctBy(item => item.Id)
                .OrderBy(item => item.Name, StringComparer.Create(CultureInfo.GetCultureInfo("de-DE"), true)).ToArray();
            if (classes.Length == 0) throw new InvalidOperationException("WebUntis bietet deinem Konto keine Klassen oder Gruppen für Berichte an.");
            return (classes, year);
        }
        catch { reload = true; throw; }
        finally { showLogin(false); }
    }

    public async Task<MatrixData> MatrixAsync(Student choice, ReportRange range, IProgress<string> progress,
        CancellationToken token, bool allowSignIn, bool afterExcuse = false, Action<int, int>? reportProgress = null,
        bool includeTimetable = true, AbsenceNote[]? preparedNotes = null)
    {
        var selection = new ReportSelection(choice.Id, range.From, range.To);
        currentClass = choice;
        allowMatrixSignIn = allowSignIn;
        try
        {
            await PrepareAsync(selection, progress, token);
            var roster = await ReadRosterAsync(selection, token);
            var batch = new ReportBatch(roster, choice.Id);
            var kinds = includeTimetable ? Automatic : Automatic.Where(kind => kind != ReportKind.Timetable).ToArray();
            await CollectReportsAsync(selection, kinds, batch, progress, token, reportProgress);
            return await ReportAnalysis.ReadAsync(choice.Name, range, batch, this, progress, token,
                preparedNotes == null ? null : Task.FromResult<AbsenceNote[]?>(preparedNotes), afterExcuse);
        }
        catch { reload = true; throw; }
        finally
        {
            currentClass = null;
            allowMatrixSignIn = false;
            showLogin(false);
        }
    }

    private async Task CollectReportsAsync(ReportSelection selection, IReadOnlyList<ReportKind> kinds, ReportBatch batch,
        IProgress<string> progress, CancellationToken token, Action<int, int>? reportProgress)
    {
        using var transfers = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<(ReportKind Kind, byte[]? Content, string? Error)>>(kinds.Count);
        var completed = 0;
        try
        {
            foreach (var kind in kinds)
            {
                try
                {
                    if (reload) await PrepareAsync(selection, progress, transfers.Token);
                    var download = await RequestReportAsync(selection, kind, progress, transfers.Token);
                    pending.Add(CollectAsync(kind, download));
                }
                catch (Exception error) when (ReportFailure(error))
                {
                    reload = true;
                    pending.Add(Task.FromResult<(ReportKind, byte[]?, string?)>((kind, null, error.Message)));
                    ReportCompleted();
                }
            }
            var results = await Task.WhenAll(pending);
            token.ThrowIfCancellationRequested();
            foreach (var (kind, content, error) in results)
            {
                if (error != null) batch.Notes.Add($"{CsvReport.Label(kind)} · {error}");
                else if (content == null) batch.EmptyReports.Add(kind);
                else batch.Csvs.Add(new ReportCsv(kind, content));
            }
        }
        catch
        {
            transfers.Cancel();
            await Task.WhenAll(pending);
            throw;
        }

        async Task<(ReportKind, byte[]?, string?)> CollectAsync(ReportKind kind, Task<byte[]?> download)
        {
            try { return (kind, await download, null); }
            catch (OperationCanceledException) when (transfers.IsCancellationRequested) { return (kind, null, null); }
            catch (Exception error) when (ReportFailure(error)) { return (kind, null, error.Message); }
            finally { if (!transfers.IsCancellationRequested) ReportCompleted(); }
        }

        void ReportCompleted() => reportProgress?.Invoke(++completed, kinds.Count + 1);
    }

    public async Task SignOutAsync()
    {
        reload = true;
        schoolPeriods.Clear();
        await view.SignOutAsync();
    }

    private async Task<ReportRange?> ReadSchoolYearAsync(CancellationToken token)
    {
        var waiting = Stopwatch.StartNew();
        ReportState? selected = null;
        ReportRange? previous = null;
        var opened = false;
        do
        {
            var state = await CommandAsync(selected == null ? "schoolYear" : "schoolYearDates", token);
            if (selected == null)
            {
                if (state.SchoolYearRequested) selected = state;
                else if (state.SchoolYearX is { } x && state.SchoolYearY is { } y && (state.SchoolYearOption || !opened) &&
                    await view.TapAsync(x, y, token))
                {
                    if (state.SchoolYearOption) selected = state;
                    else opened = true;
                }
                else if (state.SchoolYearUnavailable) break;
            }
            else if (state.HasDateInputs && (selected.SchoolYearSelected || selected.FormStamp != state.FormStamp ||
                     state.SchoolYearFrom != selected.SchoolYearFrom || state.SchoolYearTo != selected.SchoolYearTo) &&
                DateOnly.TryParseExact(state.SchoolYearFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) &&
                DateOnly.TryParseExact(state.SchoolYearTo, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
            {
                var candidate = new ReportRange(from, to);
                if (candidate.IsValid() && from < to)
                {
                    if (candidate == previous) return candidate;
                    previous = candidate;
                }
            }
            await Task.Delay(220, token);
        } while (waiting.Elapsed < TimeSpan.FromSeconds(6));
        return null;
    }

    private async Task SelectYearAsync(int year, CancellationToken token)
    {
        var expected = year.ToString(CultureInfo.InvariantCulture);
        var waiting = Stopwatch.StartNew();
        var opened = false;
        var chosen = false;
        do
        {
            var state = await CommandAsync("globalSchoolYear", token, year: year);
            if (state.GlobalYear == expected && !view.Navigating)
            {
                reload = true;
                return;
            }
            if (state.GlobalYearUnavailable) break;
            if (!chosen && state.SchoolYearX is { } x && state.SchoolYearY is { } y &&
                (state.GlobalYearOption || !opened) && await view.TapAsync(x, y, token))
            {
                if (state.GlobalYearOption) chosen = true;
                else opened = true;
            }
            await Task.Delay(180, token);
        } while (waiting.Elapsed < TimeSpan.FromSeconds(10));
        throw new InvalidOperationException($"WebUntis hat den Wechsel auf das Schuljahr {SchoolYears.Label(year)} nicht bestätigt.");
    }

    private async Task PrepareAsync(ReportSelection selection, IProgress<string> progress, CancellationToken token)
    {
        var start = await OpenReportsAsync(progress, token, allowSignIn: allowMatrixSignIn);
        var year = SchoolYears.StartYear(selection.From);
        if (start.GlobalYear is { } shown && shown != year.ToString(CultureInfo.InvariantCulture))
        {
            await SelectYearAsync(year, token);
            await OpenReportsAsync(progress, token, allowSignIn: allowMatrixSignIn);
        }
        var selected = await ConfigureRangeAsync(selection, token, includeClasses: currentClass != null);
        if (currentClass is { } choice && !selected.Classes.Any(item =>
                item.Id == choice.Id && item.Name.Equals(choice.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Die gewählte Klasse fehlt im Berichtsformular für diesen Zeitraum. Aktualisiere die Klassenliste.");
        if (selected.ClassId != selection.ClassId)
        {
            var beforeClassChange = selected;
            Check(await CommandAsync("selectClass", token, selection));
            await WaitForFormAsync(selection, state => state.HasStudentFilter &&
                (state.FormStamp != beforeClassChange.FormStamp || state.RosterStamp != beforeClassChange.RosterStamp), token);
            selected = await ConfigureRangeAsync(selection, token);
        }
        if (selected.ClassId != selection.ClassId)
            throw new InvalidOperationException("WebUntis hat beim Einstellen des Zeitraums die Klasse gewechselt.");
        if (!selected.AllStudents)
        {
            Check(await CommandAsync("selectAll", token, selection));
            await WaitForFormAsync(selection, state => state.AllStudents, token);
        }
    }

    private async Task<ReportState> ConfigureRangeAsync(ReportSelection selection, CancellationToken token, bool includeClasses = false)
    {
        var waiting = Stopwatch.StartNew();
        string? changed = null;
        do
        {
            var state = await CommandAsync("configureRange", token, selection, includeClasses: includeClasses, waitForFormStamp: changed);
            if (state.Error != null || state.Stage is "login" or "external") Check(state);
            if (state.RangeReady) return state;
            if (state.ChangedField != null) changed = state.FormStamp;
            await Task.Delay(160, token);
        } while (waiting.Elapsed < TimeSpan.FromSeconds(12));
        throw new InvalidOperationException("WebUntis hat den Zeitraum im Berichtsformular nicht bestätigt.");
    }

    private async Task<ReportState> WaitForFormAsync(ReportSelection selection, Func<ReportState, bool> accept, CancellationToken token)
    {
        var waiting = Stopwatch.StartNew();
        do
        {
            var state = await CommandAsync("probe", token);
            if (state.Stage == "reports" && state.ClassId == selection.ClassId && accept(state)) return state;
            if (state.Stage is "login" or "external") Check(state);
            await Task.Delay(160, token);
        } while (waiting.Elapsed < TimeSpan.FromSeconds(8));
        throw new InvalidOperationException("WebUntis hat die Klasse oder die Berichtsoptionen nicht bestätigt.");
    }

    private async Task ConfigureReportAsync(ReportSelection selection, ReportKind kind, CancellationToken token)
    {
        await WaitForFormAsync(selection, state => state.AllStudents && state.HasDateInputs, token);
        for (var step = 0; step < 12; step++)
        {
            var changed = await CommandAsync("configure", token, selection, kind);
            Check(changed);
            if (changed.RangeReady && changed.FlagsReady) return;
            if (changed.ChangedField == null) break;
            if (!changed.ReloadExpected) await Task.Delay(220, token);
            await WaitForFormAsync(selection, state => state.AllStudents && state.HasDateInputs &&
                (!changed.ReloadExpected || changed.FormStamp != state.FormStamp), token);
        }
        throw new InvalidOperationException("WebUntis hat Zeitraum oder Berichtsoptionen nicht übernommen.");
    }

    private async Task<byte[]?> FetchReportAsync(ReportSelection selection, ReportKind kind, IProgress<string> progress,
        CancellationToken token, LessonChoice? lesson = null)
    {
        var download = await RequestReportAsync(selection, kind, progress, token, lesson);
        return await download;
    }

    private async Task<Task<byte[]?>> RequestReportAsync(ReportSelection selection, ReportKind kind, IProgress<string> progress,
        CancellationToken token, LessonChoice? lesson = null)
    {
        await CsvExports.WaitAsync(token);
        try { return await RequestAsync(selection, kind, progress, token, lesson); }
        finally { CsvExports.Release(); }
    }

    private async Task<Task<byte[]?>> RequestAsync(ReportSelection selection, ReportKind kind, IProgress<string> progress,
        CancellationToken token, LessonChoice? lesson)
    {
        var label = lesson?.Subject ?? (selection.ExcusedOnly ? "Entschuldigte Fehlzeiten" : CsvReport.Label(kind));
        if (lesson == null)
        {
            progress.Report($"{label} · Bericht wird eingestellt …");
            await ConfigureReportAsync(selection, kind, token);
        }
        progress.Report($"{label} · WebUntis erstellt die CSV …");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(lesson == null ? 40 : 18));
        var export = new MobileWebView.Export(deadline.Token);
        var id = Guid.NewGuid().ToString("N");
        var stage = lesson == null ? "reports" : "lessonReport";
        var year = SchoolYears.StartYear(selection.From);
        string csvUrl;
        string csvUserAgent;
        view.PendingExport = export;
        try
        {
            var prepared = await CommandAsync(lesson == null ? "prepareExport" : "prepareLessonExport", export.Token,
                selection, kind, exportId: id, year: year, lesson: lesson);
            Check(prepared, stage);
            if (prepared.ExportX is { } x && prepared.ExportY is { } y && await view.TapAsync(x, y, export.Token))
                await Task.WhenAny(export.Download.Task, Task.Delay(250, export.Token));
            var status = await CommandAsync("exportStatus", export.Token, exportId: id);
            if (!status.ExportClicked && !export.Download.Task.IsCompleted && !export.Empty && export.Error == null)
            {
                var submitted = await CommandAsync(lesson == null ? "exportFallback" : "lessonExportFallback", export.Token,
                    selection, kind, exportId: id, year: year, lesson: lesson);
                Check(submitted, stage);
                if (!submitted.ExportClicked && !export.Download.Task.IsCompleted && !export.Empty)
                    throw new InvalidOperationException("WebUntis hat den Klick auf «CSV-Ausgabe» nicht bestätigt.");
            }
            while (true)
            {
                export.Token.ThrowIfCancellationRequested();
                if (export.Error is { } message) throw new InvalidOperationException(message);
                if (export.Download.Task.IsCompletedSuccessfully)
                {
                    var download = await export.Download.Task;
                    progress.Report($"{label} · CSV wird gelesen …");
                    if (!IsReadyCsvLink(download.Url))
                        return Task.FromResult(await DownloadAsync(download, id, export.Token));
                    csvUrl = download.Url;
                    csvUserAgent = download.UserAgent;
                    break;
                }
                status = await CommandAsync("exportStatus", export.Token, exportId: id);
                if (status.AmbiguousCsvLinks)
                    throw new InvalidOperationException("WebUntis hat mehrere neue CSV-Links angezeigt.");
                if (status.CsvUrl is { } url)
                {
                    if (!IsReadyCsvLink(url)) throw new InvalidOperationException("Der CSV-Link gehört nicht zur Berichtsseite der Schule.");
                    progress.Report($"{label} · CSV wird gelesen …");
                    csvUrl = url;
                    csvUserAgent = view.UserAgent;
                    break;
                }
                if (export.Empty || status.EmptyReport) return Task.FromResult<byte[]?>(null);
                if (view.MainStatus is 401 or 403) throw new InvalidOperationException("WebUntis hat den Bericht abgelehnt.");
                await Task.WhenAny(export.Download.Task, Task.Delay(220, export.Token));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("WebUntis hat die CSV oder Leermeldung nicht rechtzeitig geliefert.");
        }
        finally
        {
            view.PendingExport = null;
            view.CloseReportWindows(export);
            var atExportPage = IsPage(lesson == null ? Address : MyLessons);
            reload |= lesson != null || !atExportPage;
            if (!token.IsCancellationRequested && atExportPage && !view.RendererGone)
            {
                try { await CommandAsync("clearExport", token, exportId: id); }
                catch (Exception error) when (ReportFailure(error)) { reload = true; }
            }
        }
        // A ready report has its own link. Its HTTP transfer no longer needs the report form.
        return DownloadHttpAsync(csvUrl, csvUserAgent, token);
    }

    private static Task<byte[]?> DownloadHttpAsync(string address, string userAgent, CancellationToken token)
    {
        if (!IsSchoolAddress(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Der CSV-Link gehört nicht zum WebUntis-Schulserver.");
        var cookies = CookieManager.Instance?.GetCookie(address) ?? "";
        return ReportTransfer.FetchAsync(uri, School, cookies, userAgent, token);
    }

    private async Task<byte[]?> DownloadAsync(MobileWebView.Download download, string id, CancellationToken token)
    {
        if (!download.Url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
            return await DownloadHttpAsync(download.Url, download.UserAgent, token);

        const string property = "__fehlzeitenMxCsv";
        var key = JsonSerializer.Serialize(id, Json);
        var data = JsonSerializer.Serialize(download.Url, Json);
        var school = JsonSerializer.Serialize(Origin, Json);
        var start = $$"""
            (() => {
                if (location.origin !== {{school}}) return false;
                const slot = { id: {{key}}, done: false, file: null };
                globalThis.{{property}} = slot;
                fetch({{data}}).then(response => {
                    if (!response.ok) throw new Error();
                    return response.blob();
                }).then(blob => {
                    if (blob.size > {{CsvReport.MaxFileBytes}}) throw new Error();
                    slot.file = blob;
                }).catch(() => {}).finally(() => slot.done = true);
                return true;
            })()
            """;
        if (await view.EvaluateWindowAsync(download.View, start, token) != "true")
            throw new InvalidOperationException("Die von WebUntis erzeugte CSV kann in diesem Fenster nicht gelesen werden.");
        var test = $"globalThis.{property}?.id === {key} && globalThis.{property}.done ? globalThis.{property}.file?.size ?? -1 : null";
        int size;
        do
        {
            var result = await view.EvaluateWindowAsync(download.View, test, token);
            if (int.TryParse(result, CultureInfo.InvariantCulture, out size)) break;
            await Task.Delay(180, token);
        } while (true);
        if (size is < 0 or > CsvReport.MaxFileBytes) throw new InvalidDataException("Die von WebUntis erzeugte CSV konnte nicht eingelesen werden.");
        if (size == 0) return null;

        var bytes = new byte[size];
        const int chunk = 196608;
        for (var offset = 0; offset < bytes.Length; offset += chunk)
        {
            var index = $"{property}Chunk";
            var begin = $$"""
                (() => {
                    const slot = globalThis.{{property}};
                    if (location.origin !== {{school}} || slot?.id !== {{key}} || !slot.file) return false;
                    const reader = new FileReader();
                    reader.onload = () => slot.{{index}} = String(reader.result).split(',', 2)[1];
                    reader.onerror = () => slot.{{index}} = '';
                    delete slot.{{index}};
                    reader.readAsDataURL(slot.file.slice({{offset}}, {{offset + chunk}}));
                    return true;
                })()
                """;
            if (await view.EvaluateWindowAsync(download.View, begin, token) != "true")
                throw new InvalidDataException("Die CSV-Übertragung wurde unterbrochen.");
            string? encoded;
            do
            {
                var result = await view.EvaluateWindowAsync(download.View,
                    $"globalThis.{property}?.id === {key} ? globalThis.{property}.{index} ?? null : null", token);
                encoded = JsonSerializer.Deserialize<string>(result, Json);
                if (encoded == null) await Task.Delay(60, token);
            } while (encoded == null);
            if (!Convert.TryFromBase64String(encoded, bytes.AsSpan(offset), out var length) ||
                length != Math.Min(chunk, bytes.Length - offset))
                throw new InvalidDataException("Ein Abschnitt der CSV konnte nicht eingelesen werden.");
        }
        await view.EvaluateWindowAsync(download.View, $"if (globalThis.{property}?.id === {key}) delete globalThis.{property};", token);
        return bytes;
    }

    public async Task<byte[]?> FetchExcusedAsync(ReportBatch batch, DateOnly from, DateOnly to, IProgress<string> progress, CancellationToken token)
    {
        var selection = new ReportSelection(batch.ClassId, from, to, ExcusedOnly: true);
        try
        {
            await PrepareAsync(selection, progress, token);
            return await FetchReportAsync(selection, ReportKind.Absences, progress, token);
        }
        catch (Exception error) when (ReportFailure(error))
        {
            reload = true;
            batch.Notes.Add($"Entschuldigte Fehlzeiten · {error.Message}");
            return null;
        }
    }

    public async Task<Report?> ReadAbsenceTimesAsync(string className, ReportBatch batch, ReportRange range, ReportKind kind,
        IProgress<string> progress, CancellationToken token, bool reusePage = false)
    {
        progress.Report(kind == ReportKind.Absences ? "Fehlzeitenliste wird gelesen …" : "Verspätungsliste wird gelesen …");
        var selection = new ReportSelection(batch.ClassId, range.From, range.To);
        var state = await SupplementAsync(AbsenceTimes, "absenceTimes", selection,
            SchoolYears.StartYear(range.From), kind, className, state => state.TimesReady, token, reusePage);
        if (state == null) return null;
        var entries = state.Times.Select(row => row.ToEntry(kind)).ToArray();
        return entries.Any(entry => entry == null) ? null : new Report(kind, entries.Select(entry => entry!).ToArray(), [], []);
    }

    public async Task<AbsenceNote[]> ReadAbsenceNotesAsync(ReportBatch batch, ReportRange range, IProgress<string> progress, CancellationToken token)
    {
        progress.Report("Abwesenheitstexte werden gelesen …");
        var selection = new ReportSelection(batch.ClassId, range.From, range.To);
        var state = await SupplementAsync(Absences, "absenceNotes", selection, SchoolYears.StartYear(range.From),
            ReportKind.Absences, null, state => state.NotesReady, token);
        return state?.AbsenceNotes ?? [];
    }

    public async Task<SchoolPeriod[]> ReadSchoolPeriodsAsync(int year, IProgress<string> progress, CancellationToken token)
    {
        if (schoolPeriods.TryGetValue(year, out var cached)) return cached;
        var state = await SupplementAsync(Timetable, "schoolPeriods", null, year, ReportKind.Timetable, null,
            state => state.Periods.Length > 0, token);
        if (state == null) return [];
        var parsed = state.Periods.Select(row => row.ToPeriod()).ToArray();
        if (parsed.Any(period => period == null)) return [];
        return schoolPeriods[year] = parsed.Select(period => period!).ToArray();
    }

    private async Task<ReportState?> SupplementAsync(string address, string action, ReportSelection? selection, int year,
        ReportKind kind, string? className, Func<ReportState, bool> accept, CancellationToken token, bool reusePage = false)
    {
        if (getSupplementReports?.Invoke() is { } worker)
        {
            try { return await worker.ReadSupplementAsync(address, action, selection, year, kind, className, accept, token, reusePage); }
            catch (WebUntisSignInRequiredException) { token.ThrowIfCancellationRequested(); }
        }
        return await ReadSupplementAsync(address, action, selection, year, kind, className, accept, token, reusePage);
    }

    private async Task<ReportState?> ReadSupplementAsync(string address, string action, ReportSelection? selection, int year,
        ReportKind kind, string? className, Func<ReportState, bool> accept, CancellationToken token, bool reusePage)
    {
        await supplements.WaitAsync(token);
        try
        {
            reload = true;
            if (!reusePage || !IsPage(address)) view.Go(address);
            var waiting = Stopwatch.StartNew();
            string? changed = null;
            do
            {
                if (!view.Navigating)
                {
                    var state = await CommandAsync(action, token, selection, kind, waitForFormStamp: changed, year: year, className: className);
                    if (accept(state)) return state;
                    if (state.Stage is "login" or "external" || view.MainStatus == 401)
                        throw new WebUntisSignInRequiredException();
                    if (state.NotesUnavailable || state.Error != null || state.Stage is "denied" or "wrongYear" ||
                        view.MainStatus >= 400) return null;
                    if (state.ChangedField != null) changed = state.FormStamp;
                }
                await Task.Delay(180, token);
            } while (waiting.Elapsed < TimeSpan.FromSeconds(action == "absenceTimes" ? 16 : 8));
            return null;
        }
        catch (Exception error) when (ReportFailure(error)) { return null; }
        finally { supplements.Release(); }
    }

    private async Task<ReportState> CommandAsync(string action, CancellationToken token, ReportSelection? selection = null,
        ReportKind kind = ReportKind.Absences, bool includeClasses = false, bool roster = false, string? exportId = null,
        string? waitForFormStamp = null, int? year = null, string? className = null, bool openBrowserLogin = false,
        AbsencePerson? absencePerson = null, DateOnly? absenceDay = null, AbsenceListEntry? absenceRow = null,
        string? editorId = null, bool classAbsences = false, bool mobileLogin = false, LessonChoice? lesson = null,
        OpenPeriod? period = null, OpenPeriodAction? periodAction = null, OpenPeriodForm? originalPeriodForm = null,
        string? periodNewContent = null)
    {
        token.ThrowIfCancellationRequested();
        if (view.RendererGone) throw new InvalidOperationException(MobileWebView.RendererMessage);
        if (!IsSchoolAddress(view.Address))
            return new ReportState { Stage = Uri.TryCreate(view.Address, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps ? "external" : "loading" };

        var request = JsonSerializer.Serialize(new
        {
            action, origin = Origin, classId = selection?.ClassId,
            from = selection?.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = selection?.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            kind = kind.ToString(), excusedOnly = selection?.ExcusedOnly == true, includeClasses, roster, exportId, waitForFormStamp,
            allowLandingAsSignedIn = false, openBrowserLogin, mobileLogin, mobile = true,
            targetSchoolYear = year, className, lateOnly = kind == ReportKind.Lateness,
            absencePerson, absenceDay, absenceRow, editorId, classAbsences, mobileEditor = editorId != null,
            lesson, mobileLesson = true,
            periodKey = period?.Key, periodAction = periodAction?.ToString(),
            periodOriginalContent = originalPeriodForm?.Content, periodAbsences = originalPeriodForm?.Absences, periodNewContent
        }, Json);
        var command = $"globalThis.{CommandName}?.({request})";
        var result = await view.EvaluateAsync($"typeof globalThis.{CommandName} === 'function' ? {command} : 'uninitialized'", token);
        if (result == "\"uninitialized\"") result = await view.EvaluateAsync(InstallScript + ";\n" + command, token);
        try { return JsonSerializer.Deserialize<ReportState>(result, Json) ?? new ReportState(); }
        catch (JsonException) when (view.Navigating) { return new ReportState(); }
    }

    private static void Check(ReportState state, string stage = "reports")
    {
        if (state.Stage is "login" or "external")
            throw new WebUntisSignInRequiredException();
        if (state.Error != null) throw new InvalidOperationException(state.Error);
        if (state.Stage != stage)
            throw new InvalidOperationException("WebUntis hat das Berichtsformular während des Abrufs verlassen.");
    }

    private bool IsPage(string address) => IsSchoolAddress(view.Address) &&
        Uri.TryCreate(view.Address, UriKind.Absolute, out var active) &&
        active.AbsolutePath.TrimEnd('/').Equals(new Uri(address).AbsolutePath, StringComparison.OrdinalIgnoreCase);

    private static bool ReportFailure(Exception error) =>
        error is InvalidOperationException or TimeoutException or IOException or InvalidDataException or JsonException;
}
