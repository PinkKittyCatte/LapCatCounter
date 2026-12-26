using System;
using System.Collections.Generic;
using System.Globalization;

namespace LapCatCounter.Calendar;

internal sealed class LapCalendarHistory
{
    private readonly HashSet<DateOnly> days = new();
    public DateOnly TrackingStarted { get; }
    public DateOnly Earliest { get; private set; }

    public LapCalendarHistory(IEnumerable<string> recordedDays, string trackingStarted, DateOnly today)
    {
        TrackingStarted = TryDay(trackingStarted, out var start) && start <= today ? start : today;
        Earliest = TrackingStarted;
        foreach (var value in recordedDays)
            if (TryDay(value, out var date) && date <= today)
            {
                days.Add(date);
                if (date < Earliest) Earliest = date;
            }
    }

    public bool WasActive(DateOnly day) => days.Contains(day);
    public int ActiveDaysInMonth(DateOnly month)
    {
        var count = 0;
        foreach (var day in days)
            if (day.Year == month.Year && day.Month == month.Month) count++;
        return count;
    }

    private static bool TryDay(string value, out DateOnly date)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}

internal static class LapCalendarMonth
{
    public static DateOnly First(DateOnly date) => new(date.Year, date.Month, 1);
    public static int Offset(DateOnly month, DayOfWeek firstDay)
        => ((int)First(month).DayOfWeek - (int)firstDay + 7) % 7;
    public static int DayCount(DateOnly month) => DateTime.DaysInMonth(month.Year, month.Month);
    public static int WeekCount(DateOnly month, DayOfWeek firstDay)
        => (Offset(month, firstDay) + DayCount(month) + 6) / 7;
}
