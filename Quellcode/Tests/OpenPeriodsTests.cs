using WebUntisAuswertung.Core;
using Xunit;

namespace WebUntisAuswertung.Tests;

public sealed class OpenPeriodsTests
{
    [Fact]
    public async Task ReadsAllPagesAndKeepsEachMissingStatus()
    {
        var first = new OpenPeriodPage(1, "first", true,
        [
            new("01.12.2026 10:00 - 10:45", "A", "ET", true, false),
            new("01.12.2026 10:45 - 11:30", "A", "ET", false, false)
        ]);
        var second = new OpenPeriodPage(2, "second", false,
        [
            new("01.12.2026 11:30 – 12:15", "B", "IT", false, true),
            new("30.11.2026 08:00 - 08:45", "C", "ET", true, true)
        ]);
        var page = first;
        var result = await OpenPeriodReader.ReadAsync((action, _) =>
        {
            if (action == "openPeriods") return Task.FromResult<ReportState?>(new() { OpenPeriods = page });
            Assert.Equal("nextOpenPeriods", action);
            page = second;
            return Task.FromResult<ReportState?>(new() { OpenPeriodsAdvanced = true });
        }, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Collection(result,
            row => { Assert.Equal("Lehrstoff", row.Missing); Assert.Equal(new TimeOnly(11, 30), row.Start); },
            row => { Assert.Equal("Abwesenheitskontrolle", row.Missing); Assert.Equal("10:00–10:45", row.TimeLabel); },
            row => { Assert.Equal("Abwesenheitskontrolle und Lehrstoff", row.Missing); Assert.Equal("30.11.2026", row.DateLabel); });
    }

    [Fact]
    public async Task SeparatesAnEmptyListFromAnInvalidOpenRow()
    {
        var result = await Read([]);
        Assert.Empty(Assert.IsType<OpenPeriod[]>(result));
        Assert.Null(await Read([new("Datum wird geladen", "A", "ET", false, true)]));

        static Task<OpenPeriod[]?> Read(OpenPeriodRow[] rows) => OpenPeriodReader.ReadAsync((_, _) =>
            Task.FromResult<ReportState?>(new() { OpenPeriods = new(1, "first", false, rows) }), CancellationToken.None);
    }
}
