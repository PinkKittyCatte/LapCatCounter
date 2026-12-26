using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace LapCatCounter.Calendar;

internal sealed class CalendarDayTotals
{
    public long Sessions { get; set; }
    public long SatIn { get; set; }
    public long Hosted { get; set; }
    public long DurationTicks { get; set; }
}

internal sealed class CalendarJournalData
{
    public int Format { get; set; } = 1;
    public DateTime StartedUtc { get; set; }
    public Dictionary<string, CalendarDayTotals> Days { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class CalendarJournal
{
    private readonly string path;
    private readonly TimeZoneInfo timeZone;
    private readonly CalendarJournalData data;
    private DateTime? activeStart;
    public int Revision { get; private set; }
    public DateTime StartedLocal => TimeZoneInfo.ConvertTimeFromUtc(data.StartedUtc, timeZone);
    public IEnumerable<string> RecordedDays => data.Days.Keys;
    public CalendarDayTotals? GetDay(DateOnly date)
        => data.Days.TryGetValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), out var day) ? day : null;

    public CalendarJournal(string directory, DateTime nowUtc, TimeZoneInfo? timeZone = null)
    {
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
        path = Path.Combine(directory, "LapCalendar.json");
        if (File.Exists(path))
        {
            data = JsonSerializer.Deserialize<CalendarJournalData>(File.ReadAllText(path))
                ?? throw new IOException("Calendar file is empty; the original file was preserved.");
            if (data.Format != 1 || data.StartedUtc.Kind != DateTimeKind.Utc || data.Days is null)
                throw new IOException("Unsupported calendar file; the original file was preserved.");
            foreach (var pair in data.Days)
                if (!DateOnly.TryParseExact(pair.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || pair.Value is null || pair.Value.Sessions < 0 || pair.Value.SatIn < 0 || pair.Value.Hosted < 0
                    || pair.Value.DurationTicks < 0 || pair.Value.SatIn > pair.Value.Sessions || pair.Value.Hosted > pair.Value.Sessions)
                    throw new IOException("Invalid calendar data; the original file was preserved.");
        }
        else
        {
            data = new CalendarJournalData { StartedUtc = AsUtc(nowUtc) };
            Save();
        }
    }

    public void SessionStarted(DateTime startedUtc, LapInteractionRole role)
    {
        if (role is not (LapInteractionRole.SittingInOtherLap or LapInteractionRole.OtherSittingInMyLap)) return;
        var start = AsUtc(startedUtc);
        if (start < data.StartedUtc) start = data.StartedUtc;
        if (activeStart == start) return;
        if (activeStart.HasValue) throw new InvalidOperationException("A calendar session is already active.");
        var day = GetOrAdd(TimeZoneInfo.ConvertTimeFromUtc(start, timeZone));
        day.Sessions = checked(day.Sessions + 1);
        if (role == LapInteractionRole.SittingInOtherLap) day.SatIn = checked(day.SatIn + 1);
        else day.Hosted = checked(day.Hosted + 1);
        Save();
        activeStart = start;
    }

    public void SessionEnded(TimeSpan duration, DateTime endedUtc)
    {
        if (!activeStart.HasValue) return;
        var end = AsUtc(endedUtc);
        var ticks = Math.Clamp(duration.Ticks, 0, end.Ticks);
        var start = end.AddTicks(-ticks);
        if (start < activeStart.Value) start = activeStart.Value;
        if (start < data.StartedUtc) start = data.StartedUtc;
        foreach (var segment in SplitByLocalDay(start, end, timeZone))
        {
            var day = GetOrAdd(segment.Date.ToDateTime(TimeOnly.MinValue));
            day.DurationTicks = checked(day.DurationTicks + segment.Ticks);
        }
        Save();
        activeStart = null;
    }

    internal static IEnumerable<(DateOnly Date, long Ticks)> SplitByLocalDay(DateTime startUtc, DateTime endUtc, TimeZoneInfo zone)
    {
        var cursor = AsUtc(startUtc);
        var end = AsUtc(endUtc);
        while (cursor < end)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(cursor, zone);
            var nextMidnight = DateTime.SpecifyKind(local.Date.AddDays(1), DateTimeKind.Unspecified);
            while (zone.IsInvalidTime(nextMidnight)) nextMidnight = nextMidnight.AddMinutes(1);
            var boundary = TimeZoneInfo.ConvertTimeToUtc(nextMidnight, zone);
            if (boundary <= cursor) throw new InvalidOperationException("Calendar day boundary did not advance.");
            var stop = boundary < end ? boundary : end;
            yield return (DateOnly.FromDateTime(local), (stop - cursor).Ticks);
            cursor = stop;
        }
    }

    private CalendarDayTotals GetOrAdd(DateTime local)
    {
        var key = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!data.Days.TryGetValue(key, out var day)) data.Days[key] = day = new();
        return day;
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(data));
        File.Move(path + ".tmp", path, true);
        Revision++;
    }

    private static DateTime AsUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.Kind == DateTimeKind.Local ? value.ToUniversalTime()
            : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
