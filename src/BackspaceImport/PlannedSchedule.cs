using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace BackspaceImport;

/// <summary>When a backup runs, as Backspace's <c>schedule</c> reads it:
/// daily, on some days of the week, or every so many hours.</summary>
public sealed class PlannedSchedule
{
    private const int EveryDay = 0b0111_1111;
    private static readonly string[] DayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    /// <summary><c>Daily</c>, <c>Weekly</c> or <c>Hourly</c>.</summary>
    public string Frequency { get; init; } = "Daily";
    public TimeSpan TimeOfDay { get; init; }
    /// <summary>Sunday is 1, Monday 2… Saturday 64.</summary>
    public int WeeklyDays { get; init; } = EveryDay;
    public int EveryHours { get; init; }

    /// <summary>A Web Edition schedule. <paramref name="note"/> is told what
    /// Backspace's schedules can't do.</summary>
    internal static PlannedSchedule? From(DuplicacyWebSetup.WebSchedule s, Action<string> note)
    {
        if (!DateTime.TryParseExact((s.Start ?? "").Replace(" ", ""), ["hh:mmtt", "h:mmtt", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) || s.Frequency <= 0)
        {
            note($"the times of schedule «{s.Name}» can't be read and are left out. Backspace's default is daily at 20:00.");
            return new PlannedSchedule { TimeOfDay = TimeSpan.FromHours(20) };
        }
        var days = WeekDays(s.Days);
        var time = start.TimeOfDay;
        if (s.Frequency >= 86400)
            return days == EveryDay ? new PlannedSchedule { TimeOfDay = time } : new PlannedSchedule { Frequency = "Weekly", TimeOfDay = time, WeeklyDays = days };

        var hours = Math.Max(1, s.Frequency / 3600);
        if (s.Frequency < 3600) note($"schedule «{s.Name}» ran it every {s.Frequency / 60} minutes; Backspace's shortest interval is an hour.");
        if (days != EveryDay) note($"schedule «{s.Name}» ran it only on {Names(days)}; in Backspace a backup every {(hours == 1 ? "hour" : $"{hours} hours")} runs on every day.");
        return new PlannedSchedule { Frequency = "Hourly", TimeOfDay = time, EveryHours = hours };
    }

    /// <summary>Web Edition's seven digits, Sunday, Saturday… down to Monday,
    /// as Backspace's bits. 0 when it never runs.</summary>
    internal static int WeekDays(string? days)
    {
        if (days is not { Length: 7 }) return EveryDay;
        var bits = days[0] == '1' ? 1 : 0;
        for (var i = 1; i < 7; i++)
            if (days[i] == '1') bits |= 1 << (7 - i);
        return bits;
    }

    private static string Names(int days) => string.Join(", ", DayNames.Where((_, i) => (days & (1 << i)) != 0));

    public override string ToString()
    {
        var time = TimeOfDay.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        return Frequency switch
        {
            "Weekly" => $"{Names(WeeklyDays)} at {time}",
            "Hourly" => (EveryHours == 1 ? "every hour" : $"every {EveryHours} hours") + $" from {time}",
            _ => $"daily at {time}",
        };
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["frequency"] = Frequency, ["timeOfDay"] = TimeOfDay.ToString("c", CultureInfo.InvariantCulture) };
        if (Frequency == "Weekly") json["weeklyDaysBitmask"] = WeeklyDays;
        if (Frequency == "Hourly") json["hourlyInterval"] = EveryHours;
        return json;
    }
}
