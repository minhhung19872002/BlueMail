using System.Globalization;
using System.Text;
using BlueMail.Application.Features.Calendar;

namespace BlueMail.InteropTests;

/// <summary>RRULE expansion against python-dateutil's rrule (tests/interop/rrule_check.py in the tools container), in UTC.</summary>
public sealed class RecurrenceInteropTests
{
    private static readonly (string Start, string Rule)[] Cases =
    [
        ("20260105T090000", "FREQ=YEARLY;BYWEEKNO=20;BYDAY=MO"),
        ("20260101T090000", "FREQ=YEARLY;BYWEEKNO=1,-1;BYDAY=MO,FR"),
        ("20251229T090000", "FREQ=YEARLY;BYWEEKNO=53;BYDAY=MO,TH"),
        ("20260101T090000", "FREQ=YEARLY;INTERVAL=3;BYYEARDAY=1,100,200,-1"),
        ("20260101T090000", "FREQ=YEARLY;BYYEARDAY=60;BYMONTH=2,3"),
        ("20260902T090000", "FREQ=DAILY;BYHOUR=9,13,17;BYMINUTE=0,30;COUNT=40"),
        ("20260902T090000", "FREQ=WEEKLY;BYDAY=TU,TH;BYHOUR=8,16"),
        ("20260902T091500", "FREQ=DAILY;BYHOUR=10,7"),
        ("20260805T090000", "FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,SU;WKST=SU"),
        ("20260805T090000", "FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,SU;WKST=MO"),
        ("20260805T090000", "FREQ=WEEKLY;INTERVAL=3;BYDAY=MO,SA;WKST=WE"),
        ("20260130T090000", "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1"),
        ("20260113T090000", "FREQ=MONTHLY;BYDAY=FR;BYMONTHDAY=13"),
        ("20260101T090000", "FREQ=MONTHLY;BYDAY=MO;BYHOUR=9,15;BYSETPOS=2,-1"),
        ("20260101T090000", "FREQ=YEARLY;BYMONTH=1,7;BYDAY=2TU"),
        ("20260518T090000", "FREQ=YEARLY;BYDAY=20MO"),
        ("20261231T090000", "FREQ=YEARLY;BYDAY=-1TH,1FR"),
        ("20260105T090000", "FREQ=YEARLY;INTERVAL=2;BYDAY=MO;COUNT=60"),
        ("20260101T090000", "FREQ=MONTHLY;BYDAY=5FR"),
        ("20260902T090000", "FREQ=HOURLY;INTERVAL=3;COUNT=20"),
        ("20260902T090000", "FREQ=HOURLY;BYMINUTE=0,45;BYDAY=MO,FR;BYHOUR=8,9,17"),
        ("20260902T090000", "FREQ=HOURLY;INTERVAL=5;BYYEARDAY=245,-100"),
        ("20260902T090000", "FREQ=MINUTELY;INTERVAL=20;BYHOUR=9,10,11,12,13,14,15,16;COUNT=50"),
        ("20260902T090000", "FREQ=MINUTELY;INTERVAL=90;COUNT=40"),
        ("20260902T090000", "FREQ=MINUTELY;INTERVAL=7;BYMINUTE=0,14,28;BYMONTHDAY=2,3"),
    ];

    [Fact]
    public void Expansion_matches_python_dateutil()
    {
        var input = Encoding.ASCII.GetBytes(string.Join("\n", Cases.Select(c => c.Start + "|" + "RRULE:" + c.Rule)) + "\n");
        var (code, stdout, stderr) = ToolsContainer.ExecWithInput(input, "python3", ToolsContainer.InContainer("tests/interop/rrule_check.py"));
        code.Should().Be(0, stderr);
        var expected = stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < Cases.Length; i++)
        {
            var (start, rule) = Cases[i];
            var dt = DateTime.ParseExact(start, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            var at = new DateTimeOffset(dt, TimeSpan.Zero);
            var parsed = RecurrenceRule.Parse(rule);
            parsed.Should().NotBeNull(rule);
            var ours = Recurrence.Expand(at, TimeSpan.FromMinutes(1), parsed, TimeZoneInfo.Utc, at, new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero))
                .Take(60).Select(x => x.UtcDateTime.ToString("yyyyMMdd'T'HHmm", CultureInfo.InvariantCulture));
            string.Join(",", ours).Should().Be(expected[i], rule);
        }
    }
}
