namespace WebUntisAuswertung.Core;

internal enum OpenPeriodAction { Content, Attendance }

internal sealed record OpenPeriodForm(string? Content, string[] Absences, bool CanSubmit, bool HasSubmitControl);
