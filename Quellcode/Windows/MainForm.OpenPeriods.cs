using WebUntisAuswertung.Core;

namespace WebUntisAuswertung;

internal sealed partial class MainForm
{
    private readonly TabPage openPeriodsPage = new("Offene Stunden") { BackColor = AppTheme.Surface, Padding = new Padding(12) };
    private readonly Label openPeriodsSummary = new() { AutoSize = true, ForeColor = AppTheme.Muted, Anchor = AnchorStyles.Left };
    private readonly Label openPeriodsFeedback = new() { AutoSize = true, ForeColor = AppTheme.Muted, Dock = DockStyle.Fill };
    private readonly Button editPeriodContent = ActionButton("Lehrstoff eintragen");
    private readonly Button viewPeriodAttendance = ActionButton("Abwesenheiten ansehen");
    private readonly Button periodDraftButton = ActionButton("Lehrstoffentwürfe");
    private readonly DataGridView openPeriodsTable = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BackgroundColor = Color.White, GridColor = AppTheme.Line,
        RowHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
        EnableHeadersVisualStyles = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = AppTheme.Surface, ForeColor = AppTheme.Ink },
        DefaultCellStyle = new DataGridViewCellStyle { ForeColor = AppTheme.Ink, SelectionBackColor = AppTheme.TintPressed,
            SelectionForeColor = AppTheme.Ink, Padding = new Padding(5), WrapMode = DataGridViewTriState.True },
        AccessibleName = "Offene Stunden aus WebUntis"
    };
    private readonly SemaphoreSlim periodAccess = new(1);
    private readonly HashSet<Task> periodWork = [];
    private readonly HashSet<(string Key, OpenPeriodAction Action)> pendingPeriodSaves = [];
    private CancellationTokenSource? periodCancellation;
    private SavedOpenPeriods? openPeriodSnapshot;
    private string? openPeriodMessage;

    private int OpenPeriodsYear => settings.SelectedSchoolYear ?? SchoolYears.StartYear(DateOnly.FromDateTime(DateTime.Today));
    private OpenPeriod? SelectedPeriod => openPeriodsTable.CurrentRow?.Tag as OpenPeriod;

    private void BuildOpenPeriods()
    {
        var refresh = ActionButton("Aktualisieren", primary: true);
        refresh.Click += async (_, _) => await RunAsync(LoadOpenPeriodsAsync);
        editPeriodContent.Click += async (_, _) =>
        {
            if (SelectedPeriod is { ContentMissing: true } period) await EditPeriodContentAsync(period);
        };
        viewPeriodAttendance.Click += async (_, _) =>
        {
            if (SelectedPeriod is { AttendanceAction: true } period) await ShowPeriodAttendanceAsync(period);
        };
        periodDraftButton.Click += async (_, _) => await ShowPeriodDraftAsync();
        openPeriodsTable.SelectionChanged += (_, _) => UpdatePeriodControls();
        openPeriodsTable.CellDoubleClick += async (_, args) =>
        {
            if (args.RowIndex < 0 || openPeriodsTable.Rows[args.RowIndex].Tag is not OpenPeriod period) return;
            if (period.ContentMissing) await EditPeriodContentAsync(period);
            else if (period.AttendanceAction) await ShowPeriodAttendanceAsync(period);
        };

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        actions.Controls.AddRange([editPeriodContent, viewPeriodAttendance, periodDraftButton, refresh]);
        busyControls.AddRange([refresh, openPeriodsTable]);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(openPeriodsSummary, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        layout.Controls.Add(openPeriodsFeedback, 0, 2);
        layout.Controls.Add(openPeriodsTable, 0, 3);
        openPeriodsTable.Columns.AddRange(Column("Datum", 105, 16), Column("Uhrzeit", 110, 17),
            Column("Klasse", 95, 18), Column("Fach", 95, 18), Column("Fehlende Einträge", 185, 31));
        openPeriodsPage.Controls.Add(layout);
        ResetOpenPeriods();

        static DataGridViewTextBoxColumn Column(string header, int width, float weight) => new()
        {
            HeaderText = header, MinimumWidth = width, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
        };
    }

    private async Task RestoreOpenPeriodsAsync(CancellationToken token)
    {
        if (!matrixCache.IsOpen || closing || openPeriodSnapshot != null) return;
        var year = OpenPeriodsYear;
        try
        {
            var stored = await matrixCache.ReadOpenPeriodsAsync(year, token);
            if (!closing && OpenPeriodsYear == year && openPeriodSnapshot == null && stored != null)
            {
                openPeriodSnapshot = stored;
                RenderOpenPeriods();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (StorageFailure(error))
        {
            if (!closing) SetPeriodMessage("Die gespeicherten offenen Stunden konnten nicht geöffnet werden.");
        }
    }

    private async Task LoadOpenPeriodsAsync(CancellationToken token, IProgress<string> progress)
    {
        await periodAccess.WaitAsync(token);
        try
        {
            var year = OpenPeriodsYear;
            var entries = await browser.OpenPeriodsAsync(year, progress, token);
            token.ThrowIfCancellationRequested();
            sessionReady = true;
            var prior = openPeriodSnapshot;
            openPeriodSnapshot = new(year, DateTimeOffset.Now, entries, prior?.Year == year ? prior.Drafts : []);
            RenderOpenPeriods();
            var stored = await SaveOpenPeriodsAsync(token);
            SetPeriodMessage(stored ? "Offene Stunden aktualisiert." : "Offene Stunden geladen. Lokales Speichern fehlgeschlagen.");
        }
        finally { periodAccess.Release(); }
    }

    private void RenderOpenPeriods()
    {
        openPeriodsTable.Rows.Clear();
        foreach (var period in openPeriodSnapshot?.Periods ?? [])
        {
            var index = openPeriodsTable.Rows.Add(PeriodCells(period));
            openPeriodsTable.Rows[index].Tag = period;
        }
        openPeriodsTable.ClearSelection();
        UpdatePeriodControls();
    }

    private static object[] PeriodCells(OpenPeriod period) =>
        [period.DateLabel, period.TimeLabel, period.ClassName, period.Subject, period.Missing];

    private void UpdatePeriodControls()
    {
        var period = SelectedPeriod;
        var available = running == null || backgroundRefresh;
        editPeriodContent.Enabled = available && period is { ContentMissing: true, Key.Length: > 0 } &&
            !pendingPeriodSaves.Contains((period.Key, OpenPeriodAction.Content));
        viewPeriodAttendance.Enabled = available && period is { AttendanceAction: true, Key.Length: > 0 };
        periodDraftButton.Visible = AvailablePeriodDrafts().Length > 0;
        periodDraftButton.Enabled = available;
        openPeriodsTable.Visible = openPeriodsTable.Rows.Count > 0;
        openPeriodsSummary.Text = openPeriodSnapshot is { FetchedAt: { } fetched } snapshot
            ? $"{OpenPeriod.CountLabel(snapshot.Periods.Length)} · Stand {fetched.LocalDateTime:dd.MM.yyyy HH:mm}"
            : "Klicke auf Aktualisieren, um offene Stunden zu laden.";
        openPeriodsFeedback.Text = pendingPeriodSaves.Count == 0 ? openPeriodMessage ?? "" : "Änderungen werden im Hintergrund gespeichert …";
        openPeriodsFeedback.Visible = openPeriodsFeedback.Text.Length > 0;
    }

    private void ResetOpenPeriods()
    {
        openPeriodSnapshot = null;
        openPeriodMessage = null;
        RenderOpenPeriods();
        SetPageStatus(openPeriodsPage, "");
    }

    private Task EditPeriodContentAsync(OpenPeriod period)
    {
        if (closing || running != null && !backgroundRefresh || period.Key.Length == 0 ||
            pendingPeriodSaves.Contains((period.Key, OpenPeriodAction.Content))) return Task.CompletedTask;
        var draft = openPeriodSnapshot?.Drafts.FirstOrDefault(item => item.Period.Key == period.Key);
        using var entry = new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, AccessibleName = "Lehrstoff", Text = draft?.Content.ReplaceLineEndings() ?? "" };
        using var dialog = CreatePeriodDialog(period, entry, "Lehrstoff speichern", out var save);
        save.Enabled = !string.IsNullOrWhiteSpace(entry.Text);
        entry.TextChanged += (_, _) => save.Enabled = !string.IsNullOrWhiteSpace(entry.Text);
        dialog.Shown += (_, _) => entry.Focus();
        if (dialog.ShowDialog(this) == DialogResult.OK)
            QueuePeriodSave(period, OpenPeriodAction.Content, content: entry.Text.ReplaceLineEndings("\n"));
        return Task.CompletedTask;
    }

    private async Task ShowPeriodAttendanceAsync(OpenPeriod period)
    {
        if (closing || running != null && !backgroundRefresh || period.Key.Length == 0) return;
        using var entries = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, AccessibleName = "Abwesenheiten", Text = "Abwesenheiten werden geladen …" };
        using var dialog = CreatePeriodDialog(period, entries, "Kontrolle bestätigen", out var confirm);
        confirm.Enabled = false;
        using var reading = new CancellationTokenSource();
        Task loading = Task.CompletedTask;
        OpenPeriodForm? reviewed = null;
        dialog.Shown += (_, _) => loading = TrackPeriodWorkAsync(ReadAsync, reading.Token);
        var answer = dialog.ShowDialog(this);
        reading.Cancel();
        await loading;
        if (answer == DialogResult.OK && reviewed != null && !closing)
            QueuePeriodSave(period, OpenPeriodAction.Attendance, reviewed);

        async Task ReadAsync(CancellationToken token)
        {
            try
            {
                await periodAccess.WaitAsync(token);
                try
                {
                    var (current, form) = await browser.ReadOpenPeriodAttendanceAsync(period, token);
                    token.ThrowIfCancellationRequested();
                    if (!dialog.Visible) return;
                    entries.Text = form switch
                    {
                        null => "Für diese Stunde ist in WebUntis keine Abwesenheitskontrolle mehr offen.",
                        { Absences.Length: 0 } => "Keine Abwesenheiten in WebUntis eingetragen.",
                        _ => string.Join("\r\n\r\n", form.Absences)
                    };
                    if (current?.AttendanceMissing != true && form != null)
                        entries.AppendText("\r\n\r\nDie Kontrolle ist bereits abgeschlossen.");
                    if (current?.AttendanceMissing == true && form is { CanSubmit: true } &&
                        !pendingPeriodSaves.Contains((period.Key, OpenPeriodAction.Attendance)))
                    {
                        reviewed = form;
                        confirm.Enabled = true;
                    }
                }
                finally { periodAccess.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!closing && !token.IsCancellationRequested && dialog.Visible) entries.Text = error.Message;
            }
        }
    }

    private Form CreatePeriodDialog(OpenPeriod period, Control content, string label, out Button accept)
    {
        var dialog = new Form
        {
            Text = period.Caption.Replace('\n', ' '), StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog,
            AutoScaleMode = AutoScaleMode.Font, Font = Font, ClientSize = new Size(540, 265), Padding = new Padding(12)
        };
        accept = ActionButton(label, primary: true);
        accept.DialogResult = DialogResult.OK;
        var close = ActionButton("Schließen");
        close.DialogResult = DialogResult.Cancel;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        actions.Controls.AddRange([close, accept]);
        dialog.Controls.Add(content);
        dialog.Controls.Add(actions);
        dialog.AcceptButton = accept;
        dialog.CancelButton = close;
        return dialog;
    }

    private void QueuePeriodSave(OpenPeriod period, OpenPeriodAction action, OpenPeriodForm? reviewed = null, string? content = null)
    {
        var key = (period.Key, action);
        var year = OpenPeriodsYear;
        if (closing || openPeriodSnapshot?.Year != year || !pendingPeriodSaves.Add(key)) return;
        if (content != null) SetPeriodDraft(period, content);
        UpdatePeriodControls();
        _ = TrackPeriodWorkAsync(SaveAsync);

        async Task SaveAsync(CancellationToken token)
        {
            var draftStored = false;
            try
            {
                await periodAccess.WaitAsync(content != null ? CancellationToken.None : token);
                try
                {
                    if (year != OpenPeriodsYear || openPeriodSnapshot?.Year != year) return;
                    if (content != null) draftStored = matrixCache.IsOpen && await SaveOpenPeriodsAsync(CancellationToken.None);
                    token.ThrowIfCancellationRequested();
                    var result = await browser.SubmitOpenPeriodAsync(period, action, reviewed, content, token);
                    token.ThrowIfCancellationRequested();
                    UpdateSavedPeriod(period, result.Period);
                    if (result.Issue == null && content != null) SetPeriodDraft(period, null);
                    var stored = await SaveOpenPeriodsAsync(token);
                    var message = result.Issue ?? (action == OpenPeriodAction.Content
                        ? "Lehrstoff in WebUntis gespeichert." : "Abwesenheitskontrolle in WebUntis erledigt.");
                    if (result.Issue != null && content != null) message += DraftMessage(stored && matrixCache.IsOpen || draftStored);
                    if (!stored) message += " Der lokale Stand konnte nicht gespeichert werden.";
                    SetPeriodMessage(message);
                }
                finally { periodAccess.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!closing && !token.IsCancellationRequested)
                    SetPeriodMessage(error.Message + (content != null ? DraftMessage(draftStored) : ""));
            }
            finally
            {
                pendingPeriodSaves.Remove(key);
                if (!closing && !IsDisposed) UpdatePeriodControls();
            }
        }

        static string DraftMessage(bool saved) => saved ? " Dein Text bleibt als Entwurf verfügbar." :
            " Dein Entwurf ist bis zum Schließen der App verfügbar.";
    }

    private void UpdateSavedPeriod(OpenPeriod before, OpenPeriod? current)
    {
        if (openPeriodSnapshot is not { } snapshot) return;
        var index = Array.FindIndex(snapshot.Periods, item => item.Key == before.Key);
        if (index < 0 || snapshot.Periods[index] == current) return;
        var rows = snapshot.Periods.ToList();
        if (current is { ContentMissing: true } or { AttendanceMissing: true })
        {
            rows[index] = current;
            var row = openPeriodsTable.Rows[index];
            row.Tag = current;
            row.SetValues(PeriodCells(current));
        }
        else
        {
            rows.RemoveAt(index);
            openPeriodsTable.Rows.RemoveAt(index);
        }
        openPeriodSnapshot = snapshot with { Periods = rows.ToArray() };
    }

    private async Task ShowPeriodDraftAsync()
    {
        var drafts = AvailablePeriodDrafts();
        if (drafts.Length == 0 || closing || running != null && !backgroundRefresh) return;
        using var select = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Lehrstoffentwurf auswählen" };
        select.Items.AddRange(drafts.Select(item => item.Period.Caption.Replace('\n', ' ')).Cast<object>().ToArray());
        using var text = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "Lehrstoffentwurf" };
        using var panel = new Panel { Dock = DockStyle.Fill };
        panel.Controls.Add(text);
        panel.Controls.Add(select);
        using var dialog = CreatePeriodDialog(drafts[0].Period, panel, "Entwurf verwerfen", out var discard);
        dialog.Text = "Lehrstoffentwürfe";
        select.SelectedIndexChanged += (_, _) => text.Text = drafts[select.SelectedIndex].Content.ReplaceLineEndings();
        select.SelectedIndex = 0;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var draft = drafts[select.SelectedIndex];
        if (MessageBox.Show(this, "Diesen lokalen Lehrstoffentwurf verwerfen?", Text, MessageBoxButtons.YesNo,
            MessageBoxIcon.Question) != DialogResult.Yes) return;
        await TrackPeriodWorkAsync(async token =>
        {
            try
            {
                await periodAccess.WaitAsync(token);
                try
                {
                    SetPeriodDraft(draft.Period, null);
                    var stored = await SaveOpenPeriodsAsync(token);
                    SetPeriodMessage(stored ? "Lehrstoffentwurf verworfen." : "Der Lehrstoffentwurf konnte auf dem Gerät nicht gelöscht werden.");
                }
                finally { periodAccess.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    private OpenPeriodDraft[] AvailablePeriodDrafts() => (openPeriodSnapshot?.Drafts ?? [])
        .Where(draft => !pendingPeriodSaves.Contains((draft.Period.Key, OpenPeriodAction.Content))).ToArray();

    private void SetPeriodDraft(OpenPeriod period, string? text)
    {
        if (openPeriodSnapshot is not { } snapshot) return;
        var drafts = snapshot.Drafts.Where(draft => draft.Period.Key != period.Key).ToList();
        if (text != null) drafts.Add(new(period, text));
        openPeriodSnapshot = snapshot with { Drafts = drafts.ToArray() };
    }

    private async Task<bool> SaveOpenPeriodsAsync(CancellationToken token)
    {
        if (!matrixCache.IsOpen || openPeriodSnapshot is not { } snapshot) return true;
        try
        {
            await matrixCache.SaveOpenPeriodsAsync(snapshot, token);
            return true;
        }
        catch (Exception error) when (StorageFailure(error)) { return false; }
    }

    private void SetPeriodMessage(string message)
    {
        openPeriodMessage = message;
        if (closing || IsDisposed) return;
        SetPageStatus(openPeriodsPage, message);
        UpdatePeriodControls();
    }

    private async Task TrackPeriodWorkAsync(Func<CancellationToken, Task> action, CancellationToken token = default)
    {
        periodCancellation ??= new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(periodCancellation.Token, token);
        var work = action(linked.Token);
        periodWork.Add(work);
        try { await work; }
        finally { periodWork.Remove(work); }
    }

    private async Task StopPeriodWorkAsync()
    {
        using var cancellation = periodCancellation;
        periodCancellation = null;
        cancellation?.Cancel();
        await Task.WhenAll(periodWork.ToArray());
    }
}
