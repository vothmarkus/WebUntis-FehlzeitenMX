namespace WebUntisAuswertung.Core;

internal sealed record MatrixData(string ClassName, string ClassId, ReportRange Range, DateTimeOffset FetchedAt,
    Student[] Students, Report[] Reports, AbsenceNote[] AbsenceNotes, SchoolPeriod[] SchoolPeriods)
{
    public AbsenceListEntry[]? PreparedAbsences { get; init; }

    public MatrixData? WithRefreshedAttendance(MatrixData update)
    {
        var days = update.Range;
        if (ClassId != update.ClassId || !days.IsValid() || !Range.Contains(days.From) || !Range.Contains(days.To) ||
            !Students.ToHashSet().SetEquals(update.Students)) return null;

        ReportKind[] kinds = [ReportKind.Absences, ReportKind.Lateness];
        var refreshed = update.Reports.Where(report => report.Complete && kinds.Contains(report.Kind)).ToLookup(report => report.Kind);
        if (kinds.Any(kind => Reports.Count(report => report.Complete && report.Kind == kind) != 1 ||
            refreshed[kind].Count() != 1 || refreshed[kind].Single().Entries.Any(entry => !days.Contains(entry.Day)))) return null;

        var reports = Reports.Select(report =>
        {
            if (!report.Complete || !kinds.Contains(report.Kind)) return report;
            var fresh = refreshed[report.Kind].Single();
            return report with
            {
                Entries = [..report.Entries.Where(entry => !days.Contains(entry.Day)), ..fresh.Entries],
                Notes = report.Notes.Concat(fresh.Notes).Distinct().ToArray()
            };
        }).ToArray();

        // Keep the text applicable to days outside the verified interval.
        var notes = AbsenceNotes.SelectMany(Outside).Concat(update.AbsenceNotes
            .Where(note => note.From <= days.To && note.To >= days.From)
            .Select(note => note with { From = Max(note.From, days.From), To = Min(note.To, days.To) })).Distinct().ToArray();
        return this with
        {
            Reports = reports,
            AbsenceNotes = notes,
            SchoolPeriods = SchoolPeriods.Length > 0 ? SchoolPeriods : update.SchoolPeriods,
            PreparedAbsences = null
        };

        IEnumerable<AbsenceNote> Outside(AbsenceNote note)
        {
            if (note.To < days.From || note.From > days.To)
            {
                yield return note;
                yield break;
            }
            if (note.From < days.From) yield return note with { To = days.From.AddDays(-1) };
            if (note.To > days.To) yield return note with { From = days.To.AddDays(1) };
        }

        static DateOnly Min(DateOnly left, DateOnly right) => left < right ? left : right;
        static DateOnly Max(DateOnly left, DateOnly right) => left > right ? left : right;
    }

    public AttendanceMatrix Build() => new(ClassName, Range.From, Range.To, Students, Reports,
        absenceNotes: AbsenceNotes, schoolPeriods: SchoolPeriods, classId: ClassId, fetchedAt: FetchedAt)
    {
        PreparedAbsences = PreparedAbsences
    };
}
