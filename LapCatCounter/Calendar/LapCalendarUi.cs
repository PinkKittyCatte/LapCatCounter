using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LapCatCounter.Statistics;

namespace LapCatCounter.Calendar;

internal sealed class LapCalendarUi
{
    private DateOnly month = LapCalendarMonth.First(DateOnly.FromDateTime(DateTime.Now));
    private List<string>? source;
    private DateOnly cachedToday;
    private string trackingStart = "";
    private LapCalendarHistory? history;
    private CalendarJournal? journalSource;
    private int journalRevision = -1;
    private static readonly Vector4 Accent = new(0.78f, 0.66f, 0.98f, 1f);

    public void Draw(LapCatStatistics statistics, Configuration config, CalendarJournal? journal)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (history is null || !ReferenceEquals(source, statistics.DistinctLapDays) || cachedToday != today
            || trackingStart != config.CalendarTrackingStartedLocalDay || !ReferenceEquals(journalSource, journal)
            || journalRevision != (journal?.Revision ?? -1))
        {
            source = statistics.DistinctLapDays;
            cachedToday = today;
            trackingStart = config.CalendarTrackingStartedLocalDay;
            journalSource = journal;
            journalRevision = journal?.Revision ?? -1;
            history = new LapCalendarHistory(journal is null ? source : source.Concat(journal.RecordedDays), trackingStart, today);
        }
        var earliestMonth = LapCalendarMonth.First(history.Earliest);
        var currentMonth = LapCalendarMonth.First(today);
        if (month < earliestMonth) month = earliestMonth;
        if (month > currentMonth) month = currentMonth;
        var culture = CultureInfo.CurrentCulture;
        var scale = ImGuiHelpers.GlobalScale;
        using var page = ImRaii.Child("lapcat.calendar.page", new Vector2(0,0), false);
        if (!page) return;
        using (ImRaii.Disabled(month <= earliestMonth))
            if (ImGui.Button("<##calendar.previous")) month = month.AddMonths(-1);
        ImGui.SameLine();
        if (ImGui.Button("This month")) month = currentMonth;
        ImGui.SameLine();
        using (ImRaii.Disabled(month >= currentMonth))
            if (ImGui.Button(">##calendar.next")) month = month.AddMonths(1);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Accent, month.ToString("MMMM yyyy", culture));
        ImGui.Spacing();
        ImGui.TextUnformatted($"{history.ActiveDaysInMonth(month)} recorded lap days this month");
        ImGui.TextWrapped("Highlighted dates have lap activity. Hover said dates for details.");
        if (journal is null) ImGui.TextWrapped("Daily calendar recording is unavailable. Check the plugin log for details.");
        ImGui.Spacing();
        var firstDay = culture.DateTimeFormat.FirstDayOfWeek;
        var offset = LapCalendarMonth.Offset(month, firstDay);
        var count = LapCalendarMonth.DayCount(month);
        var weeks = LapCalendarMonth.WeekCount(month, firstDay);
        var rowHeight = Math.Clamp((ImGui.GetContentRegionAvail().Y - 100 * scale) / weeks, 46 * scale, 90 * scale);
        using (var table = ImRaii.Table("lapcat.calendar.month", 7, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings))
        {
            if (table)
            {
                for (var column = 0; column < 7; column++)
                    ImGui.TableSetupColumn(culture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(((int)firstDay + column) % 7)));
                ImGui.TableHeadersRow();
                for (var slot = 0; slot < weeks * 7; slot++)
                {
                    if (slot % 7 == 0) ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(slot % 7);
                    var day = slot - offset + 1;
                    if (day < 1 || day > count)
                    {
                        ImGui.Dummy(new Vector2(0, rowHeight));
                        continue;
                    }
                    var date = new DateOnly(month.Year, month.Month, day);
                    var active = history.WasActive(date);
                    var future = date > today;
                    var beforeHistory = date < history.Earliest;
                    var fill = active ? new Vector4(0.37f,0.28f,0.50f,1f) : new Vector4(0.19f,0.17f,0.24f,0.9f);
                    using var normal = ImRaii.PushColor(ImGuiCol.Button, fill);
                    using var hovered = ImRaii.PushColor(ImGuiCol.ButtonHovered, fill);
                    using var pressed = ImRaii.PushColor(ImGuiCol.ButtonActive, fill);
                    using var text = ImRaii.PushColor(ImGuiCol.Text, future || beforeHistory
                        ? new Vector4(0.48f,0.46f,0.52f,1f) : new Vector4(0.95f,0.93f,0.98f,1f));
                    var daily = journal?.GetDay(date);
                    var hasDailyCounts = journal is not null && date >= DateOnly.FromDateTime(journal.StartedLocal) && !future;
                    var label = day.ToString(culture) + (hasDailyCounts ? "\n" + (daily?.Sessions ?? 0).ToString(culture) + " laps" : "");
                    ImGui.Button(label + "##calendar.day." + day,
                        new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), rowHeight));
                    if (date == today)
                        ImGui.GetWindowDrawList().AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
                            ImGui.ColorConvertFloat4ToU32(new Vector4(0.65f,0.84f,1f,1f)), 10 * scale, ImDrawFlags.None, 2 * scale);
                    if (ImGui.IsItemHovered())
                    {
                        var detail = future ? "Future date." : active ? "A lap session started on this date."
                            : date < history.TrackingStarted ? "No activity found. Hostory prior to v1.1.3.2 may be incomplete."
                            : "No lap session starts recorded on this date.";
                        if (hasDailyCounts)
                        {
                            detail = $"Sessions started: {daily?.Sessions ?? 0}\nYou sat in laps: {daily?.SatIn ?? 0}\nOthers sat in yours: {daily?.Hosted ?? 0}"
                                + "\nCompleted session time: " + UiWidgets.FormatDuration(TimeSpan.FromTicks(daily?.DurationTicks ?? 0));
                            if (date == DateOnly.FromDateTime(journal!.StartedLocal))
                                detail += "\nPartial day: recording began at " + journal.StartedLocal.ToString("t", culture) + ".";
                        }
                        else if (!future) detail += "\nExact daily totals are unavailable for this date.";
                        ImGui.SetTooltip(date.ToString("D", culture) + "\n" + detail);
                    }
                }
            }
        }
        ImGui.Spacing();
        ImGui.TextWrapped("Earliest retained history: " + history.Earliest.ToString("d", culture)
            + ". Calendar tracking began: " + history.TrackingStarted.ToString("d", culture) + ".");
    }
}
