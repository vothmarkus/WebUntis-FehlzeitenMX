using System.Collections.ObjectModel;
using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Mobile.MobileStyle;

namespace WebUntisAuswertung.Mobile;

internal sealed partial class MatrixPage
{
    private static readonly IProgress<string> PeriodProgress = new InlineProgress<string>(_ => { });
    private Section sectionBeforeOpenPeriods;
    private readonly BrowserSurface periodBrowser = new() { InputTransparent = true, Opacity = 0 };
    private readonly SemaphoreSlim periodRequests = new(1);
    private readonly HashSet<Task> periodWork = [];
    private readonly HashSet<(string Key, OpenPeriodAction Action)> pendingPeriodSaves = [];
    private readonly Dictionary<string, OpenPeriodDraft> periodDrafts = new(StringComparer.Ordinal);
    private CancellationTokenSource? periodCancellation;
    private AndroidReports? periodReports;
    private CachedOpenPeriods? periodSnapshot;
    private ObservableCollection<OpenPeriod> openPeriodRows = [];
    private string? periodMessage;
    private bool periodMessageIsError;

    private static int OpenPeriodsSchoolYear => SchoolYears.StartYear(DateOnly.FromDateTime(DateTime.Today));

    private readonly ImageButton openPeriodsToggle = new()
    {
        Source = "open_periods.png", WidthRequest = 44, HeightRequest = 44, Padding = 9,
        CornerRadius = 8, BackgroundColor = Tint, BorderColor = Accent
    };
    private readonly Label openPeriodsSummary = MobileStyle.Label("", 13, Muted);
    private readonly Label openPeriodsFeedback = MobileStyle.Label("", 13, Muted);
    private readonly Button openPeriodDrafts = MobileStyle.Button("Lehrstoffentwürfe");
    private readonly CollectionView openPeriodsList = new() { SelectionMode = SelectionMode.Single };
    private readonly Grid openPeriodsView = new()
    {
        RowSpacing = 6, RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, IsVisible = false
    };

    private Task ToggleOpenPeriodsAsync() =>
        OpenSectionAsync(section == Section.OpenPeriods ? sectionBeforeOpenPeriods : Section.OpenPeriods);

    private void UpdateOpenPeriodsToggle(bool active)
    {
        openPeriodsToggle.IsEnabled = !ControlsLocked;
        openPeriodsToggle.BackgroundColor = active ? Line : Tint;
        openPeriodsToggle.BorderWidth = active ? 1 : 0;
        var label = active ? "Zur Fehlzeitenmatrix wechseln" : "Offene Stunden anzeigen";
        SemanticProperties.SetDescription(openPeriodsToggle, label);
        ToolTipProperties.SetText(openPeriodsToggle, label);
    }

    private void BuildOpenPeriodsView(Thickness margin)
    {
        openPeriodsView.Margin = margin;
        SemanticProperties.SetDescription(openPeriodsList, "Offene Stunden aus WebUntis");
        openPeriodsList.SelectionChanged += async (_, args) =>
        {
            if (args.CurrentSelection.FirstOrDefault() is not OpenPeriod period) return;
            openPeriodsList.SelectedItem = null;
            await ShowOpenPeriodAsync(period);
        };
        openPeriodsList.ItemsLayout = new LinearItemsLayout(ItemsLayoutOrientation.Vertical) { ItemSpacing = 5 };
        openPeriodsList.ItemTemplate = new DataTemplate(() =>
        {
            var time = new VerticalStackLayout { Spacing = 2, Children =
            {
                BoundLabel(nameof(OpenPeriod.DateLabel), bold: true), BoundLabel(nameof(OpenPeriod.TimeLabel), color: Muted)
            } };
            var lesson = new VerticalStackLayout { Spacing = 2, Children =
            {
                BoundLabel(nameof(OpenPeriod.ClassName), bold: true), BoundLabel(nameof(OpenPeriod.Subject), color: Muted)
            } };
            var missing = BoundLabel(nameof(OpenPeriod.Missing), color: Error);
            missing.VerticalOptions = LayoutOptions.Center;
            var row = new Grid { ColumnSpacing = 12, ColumnDefinitions =
                { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Star), new(GridLength.Auto) } };
            row.Add(time);
            row.Add(lesson, 1);
            row.Add(missing, 2);
            row.Add(MobileStyle.Label("›", 22, Muted), 3);
            return Card(row, new Thickness(10, 7));
        });
        openPeriodDrafts.HorizontalOptions = LayoutOptions.Start;
        openPeriodDrafts.Clicked += async (_, _) => await ShowOpenPeriodDraftsAsync();
        openPeriodsView.Add(new VerticalStackLayout { Spacing = 4, Children =
            { openPeriodsSummary, openPeriodsFeedback, openPeriodDrafts } });
        openPeriodsView.Add(openPeriodsList, 0, 1);
        ResetOpenPeriods();

        static Label BoundLabel(string property, Color? color = null, bool bold = false)
        {
            var label = MobileStyle.Label("", 14, color, bold);
            label.SetBinding(Microsoft.Maui.Controls.Label.TextProperty, property);
            return label;
        }
    }

    private async Task LoadOpenPeriodsAsync()
    {
        await RunAsync(async (service, progress, token) =>
        {
            await periodRequests.WaitAsync(token);
            try
            {
                var year = OpenPeriodsSchoolYear;
                var entries = await ReadAsync();
                token.ThrowIfCancellationRequested();
                var stored = await RememberOpenPeriodsAsync(new(year, DateTimeOffset.Now, entries), token);
                status.Text = stored ? "Offene Stunden aktualisiert" : "Offene Stunden geladen · Speichern auf dem Gerät fehlgeschlagen";

                async Task<OpenPeriod[]> ReadAsync()
                {
                    if (sessionReady)
                    {
                        try { return await GetPeriodReports().OpenPeriodsAsync(year, progress, token, allowSignIn: false); }
                        catch (WebUntisSignInRequiredException) { token.ThrowIfCancellationRequested(); }
                    }
                    return await service.OpenPeriodsAsync(year, progress, token);
                }
            }
            finally { periodRequests.Release(); }
        });
    }

    private async Task<bool> RestoreOpenPeriodsAsync(CancellationToken token)
    {
        var year = OpenPeriodsSchoolYear;
        var restored = await TryCacheAsync(async () =>
        {
            periodSnapshot = await cache.ReadOpenPeriodsAsync(year, token);
            token.ThrowIfCancellationRequested();
            RenderOpenPeriods();
        });
        var draftsRestored = await TryCacheAsync(async () =>
        {
            var stored = await cache.ReadOpenPeriodDraftsAsync(year, token);
            token.ThrowIfCancellationRequested();
            foreach (var draft in stored) periodDrafts[draft.Period.Key] = draft;
            UpdatePeriodFeedback();
        });
        return restored && draftsRestored;
    }

    private async Task<bool> RememberOpenPeriodsAsync(CachedOpenPeriods snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        periodSnapshot = snapshot;
        RenderOpenPeriods();
        return await TryCacheAsync(() => cache.SaveOpenPeriodsAsync(snapshot, token));
    }

    private Task<bool> UpdateOpenPeriodAsync(OpenPeriod old, OpenPeriod? current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (periodSnapshot is not { } snapshot || snapshot.SchoolYear != OpenPeriodsSchoolYear) return Task.FromResult(true);
        var index = Array.FindIndex(snapshot.Periods, item => item.Key == old.Key);
        if (index < 0 || current == snapshot.Periods[index]) return Task.FromResult(true);

        if (current is { ContentMissing: true } or { AttendanceMissing: true }) openPeriodRows[index] = current;
        else openPeriodRows.RemoveAt(index);
        var updated = snapshot with { Periods = openPeriodRows.ToArray() };
        periodSnapshot = updated;
        UpdateOpenPeriodsSummary(updated);
        return TryCacheAsync(() => cache.SaveOpenPeriodsAsync(updated, token));
    }

    private void RenderOpenPeriods()
    {
        var snapshot = periodSnapshot?.SchoolYear == OpenPeriodsSchoolYear ? periodSnapshot : null;
        openPeriodRows = new(snapshot?.Periods ?? []);
        openPeriodsList.ItemsSource = openPeriodRows;
        UpdateOpenPeriodsSummary(snapshot);
    }

    private void UpdateOpenPeriodsSummary(CachedOpenPeriods? snapshot) =>
        openPeriodsSummary.Text = snapshot == null ? "Tippe auf ↻, um offene Stunden zu laden." :
            $"{OpenPeriod.CountLabel(snapshot.Periods.Length)} · Stand {snapshot.FetchedAt.LocalDateTime:dd.MM.yyyy HH:mm}";

    private async Task ShowOpenPeriodAsync(OpenPeriod period)
    {
        if (ControlsLocked || menuOpen || ModalVisible || activeDialog != null || Window == null) return;
        var actions = new List<OpenPeriodAction>();
        if (period.ContentMissing && !pendingPeriodSaves.Contains((period.Key, OpenPeriodAction.Content))) actions.Add(OpenPeriodAction.Content);
        if (period.AttendanceAction) actions.Add(OpenPeriodAction.Attendance);
        if (period.Key.Length == 0 || actions.Count == 0)
        {
            await NoticeAsync(period.Caption, pendingPeriodSaves.Contains((period.Key, OpenPeriodAction.Content))
                ? "Der Lehrstoff wird im Hintergrund gespeichert." : "WebUntis bietet für diese Stunde derzeit kein Formular an.");
            return;
        }

        var labels = actions.Select(action => action == OpenPeriodAction.Content ? "Lehrstoff eintragen" : "Abwesenheiten ansehen").ToArray();
        var selected = actions.Count == 1 ? 0 : await ChooseAsync(period.Caption, labels, lifetime.Token);
        if (selected < 0 || locked || section != Section.OpenPeriods) return;
        if (actions[selected] == OpenPeriodAction.Content)
            await EditOpenPeriodContentAsync(period, periodDrafts.GetValueOrDefault(period.Key)?.Content);
        else await ShowOpenPeriodAttendanceAsync(period);
    }

    private async Task EditOpenPeriodContentAsync(OpenPeriod period, string? draft)
    {
        if (Platform.CurrentActivity is not { IsFinishing: false, IsDestroyed: false } activity) return;
        using var input = new global::Android.Widget.EditText(activity)
        {
            Hint = "Lehrstoff",
            Text = draft ?? "",
            Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.Start,
            InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextFlagMultiLine |
                global::Android.Text.InputTypes.TextFlagCapSentences
        };
        input.SetMinLines(3);
        input.SetMaxLines(6);
        var answer = await ShowDialogAsync(period.Caption, null, null, lifetime.Token, acceptLabel: "Lehrstoff speichern",
            content: input, shown: dialog =>
            {
                input.RequestFocus();
                dialog.Window?.SetSoftInputMode(global::Android.Views.SoftInput.StateAlwaysVisible);
            });
        if (answer < 0 || locked) return;
        if (string.IsNullOrWhiteSpace(input.Text))
        {
            await NoticeAsync(period.Caption, "Trage zuerst einen Lehrstoff ein.");
            return;
        }
        QueueOpenPeriodSave(period, OpenPeriodAction.Content, content: input.Text);
    }

    private async Task ShowOpenPeriodAttendanceAsync(OpenPeriod period)
    {
        using var reading = new CancellationTokenSource();
        Task loading = Task.CompletedTask;
        OpenPeriodForm? reviewed = null;
        var answer = await ShowDialogAsync(period.Caption, null, "Abwesenheiten werden geladen …", lifetime.Token,
            acceptLabel: "Kontrolle bestätigen", shown: dialog => loading = TrackPeriodWorkAsync(token => LoadAsync(dialog, token), reading.Token));
        reading.Cancel();
        await loading;
        if (answer >= 0 && reviewed != null && !locked)
            QueueOpenPeriodSave(period, OpenPeriodAction.Attendance, reviewed);

        async Task LoadAsync(global::Android.App.AlertDialog dialog, CancellationToken token)
        {
            var confirm = dialog.GetButton((int)global::Android.Content.DialogButtonType.Positive);
            if (confirm != null) confirm.Enabled = false;
            try
            {
                await periodRequests.WaitAsync(token);
                try
                {
                    var service = GetPeriodReports();
                    var (current, form) = await service.ReadOpenPeriodAttendanceAsync(period, PeriodProgress, token);
                    token.ThrowIfCancellationRequested();
                    if (!dialog.IsShowing) return;
                    var complete = current?.AttendanceMissing != true;
                    var message = form switch
                    {
                        null => "Für diese Stunde ist in WebUntis keine Abwesenheitskontrolle mehr offen.",
                        { Absences.Length: 0 } => "Keine Abwesenheiten in WebUntis eingetragen.",
                        _ => string.Join("\n\n", form.Absences)
                    };
                    if (complete && form != null) message += "\n\nDie Kontrolle ist bereits abgeschlossen.";
                    dialog.SetMessage(message);
                    if (!complete && form is { CanSubmit: true } && !pendingPeriodSaves.Contains((period.Key, OpenPeriodAction.Attendance)))
                    {
                        reviewed = form;
                        if (confirm != null) confirm.Enabled = true;
                    }
                }
                finally { periodRequests.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!locked && !token.IsCancellationRequested && dialog.IsShowing) dialog.SetMessage(PeriodError(error));
            }
        }
    }

    private void QueueOpenPeriodSave(OpenPeriod period, OpenPeriodAction action, OpenPeriodForm? reviewed = null, string? content = null)
    {
        var key = (period.Key, action);
        if (locked || Window == null || !pendingPeriodSaves.Add(key)) return;
        if (pendingPeriodSaves.Count == 1) periodMessageIsError = false;
        if (content != null) periodDrafts[period.Key] = new(period, content);
        UpdatePeriodFeedback();
        _ = TrackPeriodWorkAsync(SaveAsync);

        async Task SaveAsync(CancellationToken token)
        {
            var draftStored = false;
            try
            {
                // Preserve the text even if Android locks the workspace before WebUntis replies.
                draftStored = content == null || await TryCacheAsync(() =>
                    cache.SetOpenPeriodDraftAsync(period, content, CancellationToken.None));
                await periodRequests.WaitAsync(token);
                try
                {
                    var service = GetPeriodReports();
                    var result = await service.SubmitOpenPeriodFormAsync(period, action, reviewed, content, PeriodProgress, token);
                    var snapshotStored = await UpdateOpenPeriodAsync(period, result.Period, token);
                    if (result.Issue != null)
                    {
                        ReportFailure(result.Issue);
                        return;
                    }

                    if (content != null)
                    {
                        draftStored = await TryCacheAsync(() => cache.SetOpenPeriodDraftAsync(period, null, CancellationToken.None));
                        if (draftStored) periodDrafts.Remove(period.Key);
                    }
                    var message = action == OpenPeriodAction.Content ? "Lehrstoff in WebUntis gespeichert" : "Abwesenheitskontrolle in WebUntis erledigt";
                    if (!snapshotStored || !draftStored) message += " · lokaler Speicher konnte nicht vollständig aktualisiert werden";
                    SetPeriodMessage(message);
                }
                finally { periodRequests.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (!locked) ReportFailure("Speichern unterbrochen. Prüfe den aktuellen Stand in WebUntis.");
            }
            catch (Exception error)
            {
                if (!locked) ReportFailure(PeriodError(error));
            }
            finally
            {
                pendingPeriodSaves.Remove(key);
                UpdatePeriodFeedback();
            }

            void ReportFailure(string message)
            {
                if (content != null) message += draftStored ? " Dein Text bleibt als Entwurf verfügbar." :
                    " Der Entwurf ist bis zum Schließen der App verfügbar.";
                SetPeriodMessage($"{period.ClassName} · {period.TimeLabel} · {message}", error: true);
            }
        }
    }

    private async Task ShowOpenPeriodDraftsAsync()
    {
        if (ControlsLocked || activeDialog != null || Window == null) return;
        var drafts = AvailablePeriodDrafts();
        if (drafts.Length == 0) return;
        var index = drafts.Length == 1 ? 0 : await ChooseAsync("Lehrstoffentwürfe",
            drafts.Select(draft => draft.Period.Caption).ToArray(), lifetime.Token);
        if (index < 0 || locked) return;
        var draft = drafts[index];
        var period = periodSnapshot?.Periods.FirstOrDefault(item => item.Key == draft.Period.Key && item.ContentMissing);
        var actions = period == null ? new[] { "Entwurf ansehen", "Entwurf verwerfen" } :
            ["Weiterbearbeiten", "Entwurf ansehen", "Entwurf verwerfen"];
        var choice = await ChooseAsync(draft.Period.Caption, actions, lifetime.Token);
        if (choice < 0 || locked) return;
        if (period != null && choice == 0)
        {
            await EditOpenPeriodContentAsync(period, draft.Content);
        }
        else if (choice == actions.Length - 1)
        {
            var key = (draft.Period.Key, OpenPeriodAction.Content);
            if (!pendingPeriodSaves.Add(key)) return;
            await TrackPeriodWorkAsync(async token =>
            {
                try
                {
                    if (await TryCacheAsync(() => cache.SetOpenPeriodDraftAsync(draft.Period, null, token)))
                    {
                        periodDrafts.Remove(draft.Period.Key);
                        SetPeriodMessage("Lehrstoffentwurf verworfen");
                    }
                    else SetPeriodMessage("Der Lehrstoffentwurf konnte auf dem Gerät nicht gelöscht werden.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                finally
                {
                    pendingPeriodSaves.Remove(key);
                    UpdatePeriodFeedback();
                }
            });
        }
        else if (await ShowDialogAsync(draft.Period.Caption, null, draft.Content, lifetime.Token, acceptLabel: "Text kopieren") >= 0)
        {
            await Clipboard.Default.SetTextAsync(draft.Content);
        }
    }

    private OpenPeriodDraft[] AvailablePeriodDrafts() => periodDrafts.Values
        .Where(draft => !pendingPeriodSaves.Contains((draft.Period.Key, OpenPeriodAction.Content)))
        .OrderByDescending(draft => draft.Period.Day).ThenByDescending(draft => draft.Period.Start).ToArray();

    private void SetPeriodMessage(string message, bool error = false)
    {
        if (locked || !error && periodMessageIsError && pendingPeriodSaves.Count > 0) return;
        periodMessage = message;
        periodMessageIsError = error;
        UpdatePeriodFeedback();
        if (section != Section.OpenPeriods && !InteractiveTransferVisible)
        {
            status.Text = message;
            UpdateFooter();
        }
    }

    private void UpdatePeriodFeedback()
    {
        var pending = pendingPeriodSaves.Count;
        openPeriodsFeedback.Text = pending == 0 ? periodMessage :
            $"{pending} {(pending == 1 ? "Änderung wird" : "Änderungen werden")} im Hintergrund gespeichert …" +
            (periodMessageIsError ? $"\n{periodMessage}" : "");
        openPeriodsFeedback.IsVisible = !string.IsNullOrEmpty(openPeriodsFeedback.Text);
        var drafts = AvailablePeriodDrafts().Length;
        openPeriodDrafts.IsVisible = drafts > 0;
        openPeriodDrafts.Text = drafts == 1 ? "Lehrstoffentwurf" : $"Lehrstoffentwürfe ({drafts})";
    }

    private AndroidReports GetPeriodReports()
    {
        var previous = periodBrowser.Browser;
        var view = periodBrowser.GetBrowser() ?? throw new InvalidOperationException(MobileWebView.RendererMessage);
        if (!ReferenceEquals(view, previous)) periodReports = null;
        return periodReports ??= new AndroidReports(view, _ => { }, _ => Task.CompletedTask, _ => Task.CompletedTask);
    }

    private string PeriodError(Exception error)
    {
        if (error is WebUntisSignInRequiredException)
        {
            if (transfer == null && !changingSession)
            {
                sessionReady = false;
                signInRequired = true;
                UpdateControls();
            }
            return "Melde dich bei WebUntis an und versuche es erneut.";
        }
        if (error is InvalidOperationException or TimeoutException) return error.Message;
        global::Android.Util.Log.Warn("FehlzeitenMX", $"Offene Stunde fehlgeschlagen ({error.GetType().Name}).");
        return "WebUntis konnte die Aktion gerade nicht abschließen. Aktualisiere die Liste und prüfe die Stunde.";
    }

    private async Task TrackPeriodWorkAsync(Func<CancellationToken, Task> action, CancellationToken token = default)
    {
        periodCancellation ??= new();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, periodCancellation.Token, token);
        var task = action(linked.Token);
        periodWork.Add(task);
        try { await task; }
        finally { periodWork.Remove(task); }
    }

    private async Task StopOpenPeriodWorkAsync()
    {
        using var cancellation = periodCancellation;
        periodCancellation = null;
        cancellation?.Cancel();
        await Task.WhenAll(periodWork.ToArray());
    }

    private void ResetOpenPeriods()
    {
        periodSnapshot = null;
        periodMessage = null;
        periodMessageIsError = false;
        periodDrafts.Clear();
        RenderOpenPeriods();
        UpdatePeriodFeedback();
    }
}
