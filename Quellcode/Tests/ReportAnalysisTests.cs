using System.Text;
using WebUntisAuswertung.Core;
using Xunit;

namespace WebUntisAuswertung.Tests;

public sealed class ReportAnalysisTests
{
    private static readonly DateOnly Day = new(2026, 9, 8);
    private static readonly ReportRange Range = new(Day, Day);
    private static readonly Student Alex = new("101", "Alex Beispiel");
    private static readonly Student Sam = new("102", "Sam Muster");

    [Fact]
    public async Task CombinesCsvReportsIntoDailyMarksAndDetails()
    {
        var batch = new ReportBatch([Alex, Sam], "202");
        batch.Csvs.Add(new ReportCsv(ReportKind.Absences, Encoding.Latin1.GetBytes("""
            Schüler ID;Name;Datum;Stunde;Fach;Entschuldigungsstatus;Fehlstunden;Abwesenheitstext
            101;Alex Beispiel;08.09.2026;1;MAT;entschuldigt;1;Ärztlicher Termin
            """)));
        batch.Csvs.Add(new ReportCsv(ReportKind.Lateness, Encoding.UTF8.GetBytes("""
            Schüler ID;Name;Datum;Stunde;Fach;Verspätung in Minuten
            101;Alex Beispiel;08.09.2026;2;INF;5
            """)));
        batch.Csvs.Add(new ReportCsv(ReportKind.Timetable, Encoding.UTF8.GetBytes("""
            Datum;Stunde;Fach;Kontrolliert
            08.09.2026;1;MAT;Ja
            08.09.2026;2;INF;Ja
            """)));

        var matrix = await AnalyzeAsync(batch);

        Assert.True(matrix.HasCompleteReports);
        Assert.Equal(Day, Assert.Single(matrix.Days));
        Assert.Equal(new[] { Alex, Sam }, matrix.Students);
        Assert.Equal(DayMark.Present, matrix.Cells[(Sam.Id, Day)].Mark);
        var cell = matrix.Cells[(Alex.Id, Day)];
        Assert.Equal(DayMark.ExcusedAbsenceAndLate, cell.Mark);
        var details = DayDetails.Create(Alex, Day, cell);
        Assert.Contains("5 Minuten Verspätung", details.Title);
        Assert.Contains(details.Rows, row => row.Excuse == "Entschuldigt" && row.AbsenceText == "Ärztlicher Termin");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DistinguishesAConfirmedEmptyTimetableFromAMissingReport(bool timetableReturned)
    {
        var batch = new ReportBatch([Alex], "202");
        batch.EmptyReports.AddRange([ReportKind.Absences, ReportKind.Lateness]);
        if (timetableReturned) batch.EmptyReports.Add(ReportKind.Timetable);

        var matrix = await AnalyzeAsync(batch);

        Assert.Empty(matrix.Days);
        Assert.False(matrix.HasTimetable);
        Assert.Equal(timetableReturned, matrix.HasCompleteReports);
        Assert.Equal(timetableReturned, matrix.Notes.Length == 0);
    }

    [Fact]
    public void RefreshesAnExcusedDayWithoutReplacingOtherDaysOrTheirTimetable()
    {
        var (snapshot, update) = ExcuseUpdate();

        var merged = Assert.IsType<MatrixData>(snapshot.WithRefreshedAttendance(update));
        var matrix = merged.Build();

        Assert.True(matrix.HasCompleteReports);
        Assert.Equal(snapshot.FetchedAt, merged.FetchedAt);
        Assert.Same(snapshot.Reports[2], merged.Reports[2]);
        Assert.Equal(DayMark.Absent, matrix.Cells[(Alex.Id, Day.AddDays(-1))].Mark);
        Assert.Equal(DayMark.ExcusedAbsence, matrix.Cells[(Alex.Id, Day)].Mark);
        Assert.Equal("Alter Text", Assert.Single(matrix.Cells[(Alex.Id, Day.AddDays(-1))].AbsenceNotes!).Text);
        Assert.Equal("Neuer Text", Assert.Single(matrix.Cells[(Alex.Id, Day)].AbsenceNotes!).Text);
    }

    [Fact]
    public void ScopedUpdatesRequireTheSameClassRosterAndBothAttendanceReports()
    {
        var (snapshot, update) = ExcuseUpdate();

        Assert.Null(snapshot.WithRefreshedAttendance(update with { ClassId = "andere Klasse" }));
        Assert.Null(snapshot.WithRefreshedAttendance(update with { Students = [Sam] }));
        Assert.Null(snapshot.WithRefreshedAttendance(update with { Range = new ReportRange(Day, Day.AddDays(1)) }));
        Assert.Null(snapshot.WithRefreshedAttendance(update with { Reports = [update.Reports[0]] }));
    }

    private static (MatrixData Snapshot, MatrixData Update) ExcuseUpdate()
    {
        var priorDay = Day.AddDays(-1);
        var oldAbsence = new AttendanceEntry(Alex.Name, Alex.Id, priorDay, EntryKind.Absent, Excuse.Unexcused, Period: "1");
        var changed = oldAbsence with { Day = Day };
        var absences = new Report(ReportKind.Absences, [oldAbsence, changed], [], []);
        var lateness = new Report(ReportKind.Lateness, [], [], []);
        var timetable = new Report(ReportKind.Timetable, [], [new(priorDay, Period: "1"), new(Day, Period: "1")], []);
        var note = new AbsenceNote(Alex.Name, priorDay, Day, "", "Alter Text", "");
        var stored = new MatrixData("Testklasse", "202", new ReportRange(priorDay, Day),
            new DateTimeOffset(2026, 9, 8, 12, 0, 0, TimeSpan.Zero), [Alex], [absences, lateness, timetable], [note], []);
        return (stored, stored with
        {
            Range = Range,
            FetchedAt = stored.FetchedAt.AddHours(1),
            Reports = [absences with { Entries = [changed with { Excuse = Excuse.Excused }] }, lateness],
            AbsenceNotes = [note with { From = Day, Text = "Neuer Text" }]
        });
    }

    private static async Task<AttendanceMatrix> AnalyzeAsync(ReportBatch batch)
    {
        var data = await ReportAnalysis.ReadAsync("Testklasse", Range, batch, new UnexpectedSupplement(),
            new Progress<string>(), CancellationToken.None);
        return data.Build();
    }

    private sealed class UnexpectedSupplement : IReportSupplement
    {
        public Task<Report?> ReadAbsenceTimesAsync(string className, ReportBatch batch, ReportRange range, ReportKind kind,
            IProgress<string> progress, CancellationToken token, bool reusePage = false) => throw Unexpected();

        public Task<byte[]?> FetchExcusedAsync(ReportBatch batch, DateOnly from, DateOnly to,
            IProgress<string> progress, CancellationToken token) => throw Unexpected();

        public Task<AbsenceNote[]> ReadAbsenceNotesAsync(ReportBatch batch, ReportRange range,
            IProgress<string> progress, CancellationToken token) => throw Unexpected();

        public Task<SchoolPeriod[]> ReadSchoolPeriodsAsync(int year, IProgress<string> progress, CancellationToken token) => throw Unexpected();

        private static InvalidOperationException Unexpected() => new("Die Testberichte enthalten bereits alle Angaben.");
    }
}
