using WebUntisAuswertung.Core;

namespace WebUntisAuswertung.Mobile;

internal sealed partial class MatrixPage
{
    private readonly BrowserSurface refreshBrowser = new() { InputTransparent = true, Opacity = 0 };
    private readonly BrowserSurface supplementBrowser = new() { InputTransparent = true, Opacity = 0 };
    private readonly Dictionary<string, int> editRevisions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim matrixWrites = new(1);
    private AndroidReports? refreshReports;
    private AndroidReports? supplementReports;
    private CancellationTokenSource? deckRefresh;
    private TaskCompletionSource? deckRefreshFinished;
    private double deckProgress;
    private bool automaticDeckRefresh;
    private string? editingClassId;
    private bool changingSession;

    private async Task RefreshDeckAsync(bool force = false, bool automatic = false, bool allClasses = false)
    {
        if (!CanStart()) return;
        if (pendingExcuses.Count > 0)
        {
            await RefreshExcusesAsync();
            if (!allClasses || pendingExcuses.Count > 0 || !CanStart()) return;
        }
        var annual = schoolYear!.ThroughToday();
        var active = deck.Active;
        var pending = deck.Entries.Where(entry => (allClasses || entry == active) &&
                entry.Class.Id != editingClassId && (force || NeedsRefresh(entry.Card.Matrix, annual)))
            .OrderBy(entry => entry != active).ToArray();
        if (pending.Length == 0) return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deckRefresh = cancellation;
        deckRefreshFinished = completion;
        automaticDeckRefresh = automatic;
        var token = cancellation.Token;
        deckProgress = 0;
        refreshStatus.Text = pending.Length == 1 ? $"{pending[0].Class.Name} wird aktualisiert …" : "Klassen werden aktualisiert …";
        UpdateControls();
        try
        {
            if (GetRefreshReports() is not { } service) return;
            var updated = 0;
            var incomplete = 0;
            var stored = true;
            var steps = AndroidReports.MatrixSteps;
            for (var index = 0; index < pending.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var (choice, card) = pending[index];
                var revision = editRevisions.GetValueOrDefault(choice.Id);
                if (choice.Id != editingClassId)
                {
                    if (card.Matrix == null) card.Clear(choice.Name, "Berichte werden geladen …");
                    try
                    {
                        var classProgress = new InlineProgress<string>(message =>
                            refreshStatus.Text = $"{index + 1}/{pending.Length} · {choice.Name} · {message}");
                        var data = await service.MatrixAsync(choice, annual, classProgress, token, allowSignIn: false,
                            reportProgress: (completed, _) => ShowProgress(index * steps + completed));
                        var matrix = await Task.Run(data.Build, token);
                        token.ThrowIfCancellationRequested();
                        // A report started before opening the editor may describe the old excuse status.
                        if (CanPublish())
                        {
                            if (matrix.HasCompleteReports)
                            {
                                if (!await RememberDeckMatrixAsync(service, choice, card, matrix, data, token, CanPublish)) stored = false;
                                if (CanPublish()) updated++;
                            }
                            else
                            {
                                if (card.Matrix is not { HasCompleteReports: true }) card.ShowMatrix(matrix, data);
                                incomplete++;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        ResetEmptyCard(card, choice, InitialUpdate);
                        throw;
                    }
                    catch (WebUntisSignInRequiredException)
                    {
                        ResetEmptyCard(card, choice, InitialUpdate);
                        throw;
                    }
                    catch (Exception error) when (!token.IsCancellationRequested &&
                        error is InvalidOperationException or TimeoutException or IOException or InvalidDataException or System.Text.Json.JsonException)
                    {
                        ResetEmptyCard(card, choice, "Daten konnten gerade nicht geladen werden.");
                        if (refreshBrowser.Browser is { RendererGone: true }) throw;
                        if (CanPublish()) incomplete++;
                    }
                }
                ShowProgress((index + 1) * steps);

                bool CanPublish() => !locked && !token.IsCancellationRequested &&
                    editingClassId != choice.Id && editRevisions.GetValueOrDefault(choice.Id) == revision;
            }
            ReportResult(!stored ? "Neue Daten geöffnet · Speichern fehlgeschlagen" : incomplete > 0
                ? $"{updated} aktualisiert · {incomplete} Abrufe unvollständig"
                : pending.Length == 1 && updated == 1 ? $"{pending[0].Class.Name} aktualisiert" : $"{updated} Klassen aktualisiert");

            void ShowProgress(int completed)
            {
                deckProgress = (double)completed / (steps * pending.Length);
                UpdateFooter();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!automatic || editingClassId == null && section != Section.OpenPeriods)
                ReportResult("Aktualisierung abgebrochen");
        }
        catch (WebUntisSignInRequiredException)
        {
            if (!locked && !changingSession && !signInDismissed && !token.IsCancellationRequested)
            {
                if (transfer == null) sessionReady = false;
                signInRequired = true;
                ReportResult("Anmeldung erforderlich");
            }
        }
        catch (Exception error)
        {
            global::Android.Util.Log.Warn("FehlzeitenMX", $"Klassenabruf fehlgeschlagen ({error.GetType().Name}).");
            ReportResult(refreshBrowser.Browser is { RendererGone: true } ? MobileWebView.RendererMessage :
                "Aktualisierung momentan fehlgeschlagen");
        }
        finally
        {
            deckRefresh = null;
            deckRefreshFinished = null;
            automaticDeckRefresh = false;
            try { if (!locked && Window != null) UpdateControls(); }
            finally { completion.TrySetResult(); }
        }
        if (!token.IsCancellationRequested && signInRequired && !sessionReady) await CheckSessionAsync();

        bool CanStart() => sessionReady && !locked && !restoring && !changingSession && !changingSelection &&
            Window != null && deckRefresh == null && schoolYear != null;

        void ResetEmptyCard(MatrixCard card, Student choice, string message)
        {
            if (!locked && !changingSelection && card.Matrix == null) card.Clear(choice.Name, message);
        }

        void ReportResult(string message)
        {
            if (!locked && !InteractiveTransferVisible) status.Text = message;
        }
    }

    private async Task StopDeckRefreshAsync()
    {
        var finished = deckRefreshFinished?.Task;
        deckRefresh?.Cancel();
        if (finished != null) await finished;
    }

    private AndroidReports? GetRefreshReports()
    {
        var previous = refreshBrowser.Browser;
        if (refreshBrowser.GetBrowser() is not { } view) return null;
        if (!ReferenceEquals(view, previous)) refreshReports = null;
        return refreshReports ??= new AndroidReports(view, _ => { }, _ => Task.CompletedTask, _ => Task.CompletedTask,
            getSupplementReports: GetSupplementReports);
    }

    private AndroidReports? GetSupplementReports()
    {
        var previous = supplementBrowser.Browser;
        if (supplementBrowser.GetBrowser() is not { } view) return null;
        if (!ReferenceEquals(view, previous)) supplementReports = null;
        return supplementReports ??= new AndroidReports(view, _ => { }, _ => Task.CompletedTask, _ => Task.CompletedTask);
    }

    private static bool NeedsRefresh(AttendanceMatrix? matrix, ReportRange range) =>
        matrix is not { HasCompleteReports: true, FetchedAt: { } fetched } ||
        matrix.From != range.From || matrix.To != range.To || DateTimeOffset.UtcNow - fetched >= RefreshInterval;

    private async Task<bool> RememberDeckMatrixAsync(AndroidReports service, Student choice, MatrixCard card,
        AttendanceMatrix matrix, MatrixData data, CancellationToken token, Func<bool>? canPublish = null,
        bool prepareAbsences = true)
    {
        var hasAbsences = classSelection.Teachers.Contains(choice.Id) && matrix.Cells.Values.Any(HasExcusableEntries);
        if (hasAbsences && matrix.PreparedAbsences == null && card.Matrix is { } previous && previous.From == matrix.From)
            matrix.PreparedAbsences = previous.PreparedAbsences;
        card.ShowMatrix(matrix, data);
        var stored = await SaveAsync();
        if (!prepareAbsences || !hasAbsences || matrix.PreparedAbsences != null ||
            !ReferenceEquals(card, ActiveCard) || !CanSave()) return stored;
        var prepared = await (GetSupplementReports() ?? service).PrepareAbsencesAsync(choice, data.Range, token);
        token.ThrowIfCancellationRequested();
        if (prepared == null || !CanSave()) return stored;
        matrix.PreparedAbsences = prepared.Rows;
        return await SaveAsync();

        bool CanSave() => ReferenceEquals(card.Matrix, matrix) && canPublish?.Invoke() != false;

        async Task<bool> SaveAsync()
        {
            await matrixWrites.WaitAsync(token);
            try
            {
                return !CanSave() || await TryCacheAsync(() =>
                    cache.SaveMatrixAsync(data with { PreparedAbsences = matrix.PreparedAbsences }, token));
            }
            finally { matrixWrites.Release(); }
        }
    }
}
