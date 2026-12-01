using WebUntisAuswertung.Core;

namespace WebUntisAuswertung;

internal sealed partial class MainForm
{
    private readonly TabPage openPeriodsPage = new("Offene Stunden") { BackColor = AppTheme.Surface, Padding = new Padding(12) };
    private readonly Label openPeriodsSummary = new() { AutoSize = true, ForeColor = AppTheme.Muted, Anchor = AnchorStyles.Left };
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
    private bool openPeriodsRefreshPending;

    private void BuildOpenPeriods()
    {
        var refresh = ActionButton("Aktualisieren", primary: true);
        refresh.Click += async (_, _) => await RunAsync(LoadOpenPeriodsAsync);
        busyControls.Add(refresh);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(openPeriodsSummary, 0, 0);
        layout.Controls.Add(refresh, 1, 0);
        layout.Controls.Add(openPeriodsTable, 0, 1);
        layout.SetColumnSpan(openPeriodsTable, 2);
        openPeriodsTable.Columns.AddRange(Column("Datum", 105, 16), Column("Uhrzeit", 110, 17),
            Column("Klasse", 95, 18), Column("Fach", 95, 18), Column("Fehlende Einträge", 185, 31));
        openPeriodsPage.Controls.Add(layout);
        ResetOpenPeriods();

        static DataGridViewTextBoxColumn Column(string header, int width, float weight) => new()
        {
            HeaderText = header, MinimumWidth = width, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
        };
    }

    private Task RefreshOpenPeriodsTabAsync()
    {
        openPeriodsRefreshPending = running != null;
        return openPeriodsRefreshPending ? Task.CompletedTask : RunAsync(LoadOpenPeriodsAsync);
    }

    private async Task LoadOpenPeriodsAsync(CancellationToken token, IProgress<string> progress)
    {
        openPeriodsRefreshPending = false;
        var year = settings.SelectedSchoolYear ?? SchoolYears.StartYear(DateOnly.FromDateTime(DateTime.Today));
        var entries = await browser.OpenPeriodsAsync(year, progress, token);
        token.ThrowIfCancellationRequested();
        openPeriodsTable.Rows.Clear();
        if (entries.Length > 0)
            openPeriodsTable.Rows.AddRange(entries.Select(entry =>
            {
                var row = new DataGridViewRow();
                row.CreateCells(openPeriodsTable, entry.DateLabel, entry.TimeLabel, entry.ClassName, entry.Subject, entry.Missing);
                return row;
            }).ToArray());
        openPeriodsTable.ClearSelection();
        openPeriodsTable.Visible = entries.Length > 0;
        openPeriodsSummary.Text = $"{OpenPeriod.CountLabel(entries.Length)} · Stand {DateTime.Now:dd.MM.yyyy HH:mm}";
        SetPageStatus(openPeriodsPage, "Aus WebUntis geladen.");
    }

    private void ResetOpenPeriods()
    {
        openPeriodsTable.Rows.Clear();
        openPeriodsTable.Visible = false;
        openPeriodsSummary.Text = "Offene Stunden aus WebUntis laden";
        SetPageStatus(openPeriodsPage, "");
    }
}
