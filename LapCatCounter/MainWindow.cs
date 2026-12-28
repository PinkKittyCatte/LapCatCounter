using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using LapCatCounter;
using LapCatCounter.Achievements;
using LapCatCounter.Statistics;
using LapCatCounter.Leaderboard;
using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;

namespace LapCatCounter;

public sealed class MainWindow : Window
{
    private enum TopStatsView
    {
        Combined,
        SatIn,
        SatOn,
    }

    private readonly Configuration cfg;
    private readonly LapTracker tracker;
    private readonly LapCatStatisticsManager statisticsManager;
    private readonly Action save;
    private readonly EmoteHook? emoteHook;
    private readonly LapCatCounterPlugin plugin;
    internal ToolWindow StatisticsWindow { get; }
    internal ToolWindow DebugWindow { get; }

    private readonly LeaderboardUi leaderboardUi = new();
    private readonly LapCatCounter.Calendar.LapCalendarUi calendarUi = new();
    private ImGuiDir previousMenuButtonPosition;
    private readonly TitleBarButton collapseButton;
    private string search = "";
    private int tableGeneration;
    private bool showOnlyRecent = false;
    private int recentMinutes = 60;
    private bool openResetPopupThisFrame;
    private TopStatsView topStatsView = TopStatsView.Combined;

    private bool openResetAllPopupThisFrame;
    private static bool resetAllModalOpen = true;

    private string? pendingResetKey;
    private DateTime? pendingResetAtUtc;
    private static bool resetModalOpen = true;
    private bool selectAchievementsTab;
    private string? focusedAchievementId;

    public MainWindow(Configuration cfg, LapTracker tracker, LapCatStatisticsManager statisticsManager, Action save, EmoteHook emoteHook, LapCatCounterPlugin plugin)
        : base("Lap Cat Counter")
    {
        this.cfg = cfg;
        this.tracker = tracker;
        this.statisticsManager = statisticsManager;
        this.save = save;
        this.emoteHook = emoteHook;
        this.plugin = plugin;
        StatisticsWindow = new ToolWindow("Lap Cat Counter - Statistics", "lapcat.statistics", DrawStatisticsContent);
        DebugWindow = new ToolWindow("Lap Cat Counter - Debug", "lapcat.debug", DrawDebugContent);

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 460),
            MaximumSize = new Vector2(1200, 1000),
        };
        RespectCloseHotkey = true;
        ShowCloseButton = false;
        TitleBarButtons.Add(new TitleBarButton
        {
            Icon = FontAwesomeIcon.Times,
            IconOffset = new Vector2(2.5f,1),
            Priority = -1,
            Click = _ => IsOpen = false,
            ShowTooltip = () => ImGui.SetTooltip("Close"),
        });
        collapseButton = new TitleBarButton
        {
            Icon = FontAwesomeIcon.ChevronDown,
            IconOffset = new Vector2(2.5f,1),
            Priority = -2,
            Click = _ =>
            {
                var collapsed = !ImGui.IsWindowCollapsed();
                ImGui.SetWindowCollapsed(collapsed);
                collapseButton.Icon = collapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown;
            },
            ShowTooltip = () => ImGui.SetTooltip("Collapse"),
        };
        TitleBarButtons.Add(collapseButton);
    }

    public void OpenAchievements(string? achievementId = null)
    {
        if (!cfg.AchievementsEnabled) return;
        IsOpen = true;
        selectAchievementsTab = true;
        focusedAchievementId = achievementId;
    }

    public override void OnClose()
    {
        tableGeneration++;
        plugin.Leaderboard?.SetViewing(false);
        base.OnClose();
    }

    public override void PreDraw()
    {
        UiStyle.PushWindowDefaults();
        previousMenuButtonPosition = ImGui.GetStyle().WindowMenuButtonPosition;
        ImGui.GetStyle().WindowMenuButtonPosition = ImGuiDir.None;
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        ImGui.GetStyle().WindowMenuButtonPosition = previousMenuButtonPosition;
        UiStyle.PopWindowDefaults();
    }

    public override void Draw()
    {
        collapseButton.Icon = FontAwesomeIcon.ChevronDown;
        var leaderboardVisible = false;
        using var tabs = ImRaii.TabBar("lapcat.tabs", ImGuiTabBarFlags.None);
        if (tabs)
        {
            if (ImGui.TabItemButton("Join Discord",ImGuiTabItemFlags.Trailing))
                Util.OpenLink(LeaderboardProtocol.Discord);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Join the plugin support Discord.");

            using (var tab = ImRaii.TabItem("People"))
            if (tab)
                DrawPeopleTab();

            using (var tab = ImRaii.TabItem("Directions"))
            if (tab)
                DrawDirectionsTab();

            if (cfg.AchievementsEnabled)
            {
                var achievementFlags = selectAchievementsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                using var tab = ImRaii.TabItem("Achievements", achievementFlags);
                if (tab)
                {
                    selectAchievementsTab = false;
                    DrawAchievementsTab();
                }
            }

            if (cfg.CalendarEnabled)
            {
                using var tab = ImRaii.TabItem("Calendar");
                if (tab) calendarUi.Draw(statisticsManager.Statistics, cfg, plugin.Calendar);
            }

            if (cfg.LeaderboardEnabled)
            {
                using var tab = ImRaii.TabItem("Leaderboard");
                if (tab)
                {
                    leaderboardVisible = true;
                    leaderboardUi.DrawBoard(plugin.Leaderboard);
                }
            }

            using (var tab = ImRaii.TabItem("Settings"))
            if (tab)
                DrawSettingsTab();

        }

        plugin.Leaderboard?.SetViewing(leaderboardVisible);

        if (openResetPopupThisFrame)
        {
            ImGui.OpenPopup("lapcat.reset.modal");
            openResetPopupThisFrame = false;
        }

        if (openResetAllPopupThisFrame)
        {
            ImGui.OpenPopup("lapcat.resetall.modal");
            openResetAllPopupThisFrame = false;
        }

        DrawResetModal();
        DrawResetAllModal();
    }

    private void DrawTopCards()
    {
        var avail = ImGui.GetContentRegionAvail().X;
        var gap = 10f * ImGuiHelpers.GlobalScale;
        var cardW = (avail - gap * 2) / 3f;
        var cardH = 84f * ImGuiHelpers.GlobalScale;

        var currentPartner = string.IsNullOrWhiteSpace(tracker.CurrentBestCandidateKey) ? "None" : tracker.CurrentLapDisplayName;
        var sessionStarted = tracker.CurrentLapStartedUtc.HasValue
            ? tracker.CurrentLapStartedUtc.Value.ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture)
            : "Not active";

        string label1;
        string value1;
        string footer1;
        string label2;
        string value2;
        string footer2;
        string label4;
        string value4;
        string footer4;
        string label6;
        string value6;
        string footer6;

        switch (topStatsView)
        {
            case TopStatsView.SatIn:
                label1 = "Times I Sat In Laps";
                value1 = tracker.TotalTimesISatInTheirLaps.ToString(CultureInfo.InvariantCulture);
                footer1 = "All-time sit-in sessions";
                label2 = "Partners Sat In";
                value2 = cfg.People.Values.Count(p => p.TimesISatInTheirLap > 0).ToString(CultureInfo.InvariantCulture);
                footer2 = "People whose lap you used";
                label4 = "Time I Sat In Laps";
                value4 = UiWidgets.FormatDuration(tracker.TotalTimeISatInTheirLaps);
                footer4 = "All-time sit-in time";
                label6 = "Session Start";
                value6 = sessionStarted;
                footer6 = "Current sit-in tracking window";
                break;

            case TopStatsView.SatOn:
                label1 = "Times Sat In Mine";
                value1 = tracker.TotalTimesTheySatInMyLap.ToString(CultureInfo.InvariantCulture);
                footer1 = "All-time sat-on sessions";
                label2 = "Partners Sat On";
                value2 = cfg.People.Values.Count(p => p.TimesTheySatInMyLap > 0).ToString(CultureInfo.InvariantCulture);
                footer2 = "People who sat in your lap";
                label4 = "Time Sat In Mine";
                value4 = UiWidgets.FormatDuration(tracker.TotalTimeTheySatInMyLap);
                footer4 = "All-time sat-on time";
                label6 = "Session Start";
                value6 = sessionStarted;
                footer6 = "Current sat-on tracking window";
                break;

            default:
                label1 = "Total Sessions";
                value1 = tracker.TotalLaps.ToString(CultureInfo.InvariantCulture);
                footer1 = "All-time lap sessions";
                label2 = "Unique Partners";
                value2 = tracker.UniquePeople.ToString(CultureInfo.InvariantCulture);
                footer2 = "People in lap history";
                label4 = "Total Session Time";
                value4 = UiWidgets.FormatDuration(tracker.TotalLapTime);
                footer4 = "All-time lap time";
                label6 = "Longest Session";
                value6 = UiWidgets.FormatDuration(tracker.LongestLapTime);
                footer6 = "Personal record";
                break;
        }

        UiWidgets.StatCard(
            id: "top1",
            size: new Vector2(cardW, cardH),
            label: label1,
            value: value1,
            accent: new Vector4(0.78f, 0.66f, 0.98f, 1.00f),
            footer: footer1);

        ImGui.SameLine(0, gap);

        UiWidgets.StatCard(
            id: "top2",
            size: new Vector2(cardW, cardH),
            label: label2,
            value: value2,
            accent: ImGuiColors.TankBlue,
            footer: footer2);

        ImGui.SameLine(0, gap);

        UiWidgets.StatCard(
            id: "top3",
            size: new Vector2(cardW, cardH),
            label: "Current Partner",
            value: currentPartner,
            accent: ImGuiColors.HealerGreen,
            footer: $"{tracker.CurrentStatus}: {tracker.CurrentRole}");

        ImGui.Spacing();

        UiWidgets.StatCard(
            id: "top4",
            size: new Vector2(cardW, cardH),
            label: label4,
            value: value4,
            accent: new Vector4(0.98f, 0.75f, 0.86f, 1.00f),
            footer: footer4);

        ImGui.SameLine(0, gap);

        UiWidgets.StatCard(
            id: "top5",
            size: new Vector2(cardW, cardH),
            label: "Active Session",
            value: UiWidgets.FormatDuration(tracker.CurrentLapTime),
            accent: new Vector4(0.75f, 0.92f, 0.98f, 1.00f),
            footer: "Current uninterrupted session");

        ImGui.SameLine(0, gap);

        UiWidgets.StatCard(
            id: "top6",
            size: new Vector2(cardW, cardH),
            label: label6,
            value: value6,
            accent: new Vector4(0.85f, 0.98f, 0.75f, 1.00f),
            footer: footer6);

        ImGui.Spacing();
        using var summary = ImRaii.Group();

        ImGui.AlignTextToFramePadding();
        if (UiWidgets.SmallPillButton($"Toggle Stats: {GetTopStatsViewLabel()}", new Vector4(0.78f, 0.66f, 0.98f, 1.00f)))
            CycleTopStatsView();

        ImGui.SameLine(0, 12 * ImGuiHelpers.GlobalScale);
        ImGui.TextWrapped("Toggle between combined, sat-in, and sat-on totals.");
    }

    private string GetTopStatsViewLabel()
        => topStatsView switch
        {
            TopStatsView.SatIn => "I Sat In Laps",
            TopStatsView.SatOn => "They Sat In Mine",
            _ => "Combined",
        };

    private void CycleTopStatsView()
    {
        topStatsView = topStatsView switch
        {
            TopStatsView.Combined => TopStatsView.SatIn,
            TopStatsView.SatIn => TopStatsView.SatOn,
            _ => TopStatsView.Combined,
        };
    }

    private void DrawPeopleTab()
    {
        DrawTopCards();
        ImGui.Spacing();
        DrawSharedToolbar();
        ImGui.Spacing();

        var rows = ApplyPeopleFilters(tracker.TopPeople(int.MaxValue));

        var avail = ImGui.GetContentRegionAvail();
        using var table = ImRaii.Table($"lapcat.people.table.{tableGeneration}", 7,
            ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.NoSavedSettings |
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.BordersInnerH |
            ImGuiTableFlags.BordersOuter |
            ImGuiTableFlags.ScrollY |
            ImGuiTableFlags.SizingStretchProp,
            new Vector2(avail.X, avail.Y));

        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 40 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Sessions", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 90 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Last Lap", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 170 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 85 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 120 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Longest", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 100 * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();
        rows = ApplyTableSort(rows, directions: false);

        int idx = 0;
        foreach (var p in rows)
        {
            idx++;
            ImGui.TableNextRow();

            ImGui.TableSetColumnIndex(0);
            DrawPersonCellText(idx.ToString(CultureInfo.InvariantCulture));

            ImGui.TableSetColumnIndex(1);
            DrawPersonCellText(p.DisplayName);

            ImGui.TableSetColumnIndex(2);
            DrawPersonCellText(p.LapCount.ToString(CultureInfo.InvariantCulture));

            ImGui.TableSetColumnIndex(3);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2);
            DrawPersonCellText(FormatLastLap(p.LastLapUtc));
            ImGui.PopStyleColor();

            ImGui.TableSetColumnIndex(4);
            DrawPersonActions(p, idx);

            ImGui.TableSetColumnIndex(5);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2);
            DrawPersonCellText(UiWidgets.FormatDuration(TimeSpan.FromSeconds(p.TotalLapSeconds)));
            ImGui.PopStyleColor();

            ImGui.TableSetColumnIndex(6);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2);
            DrawPersonCellText(UiWidgets.FormatDuration(TimeSpan.FromSeconds(p.LongestLapSeconds)));
            ImGui.PopStyleColor();
        }
    }

    private void DrawDirectionsTab()
    {
        DrawTopCards();
        ImGui.Spacing();
        DrawSharedToolbar();
        ImGui.Spacing();

        var rows = ApplyPeopleFilters(tracker.TopPeople(int.MaxValue));

        var avail = ImGui.GetContentRegionAvail();
        using var table = ImRaii.Table($"lapcat.directions.table.{tableGeneration}", 8,
            ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.NoSavedSettings |
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.BordersInnerH |
            ImGuiTableFlags.BordersOuter |
            ImGuiTableFlags.ScrollY |
            ImGuiTableFlags.SizingStretchProp,
            new Vector2(avail.X, avail.Y));

        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 40 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("In Their Lap", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 100 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 120 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("In My Lap", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 100 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 120 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Last Lap", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 160 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 85 * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();
        rows = ApplyTableSort(rows, directions: true);

        int idx = 0;
        foreach (var p in rows)
        {
            idx++;
            ImGui.TableNextRow();

            ImGui.TableSetColumnIndex(0);
            DrawPersonCellText(idx.ToString(CultureInfo.InvariantCulture));

            ImGui.TableSetColumnIndex(1);
            DrawPersonCellText(p.DisplayName);

            ImGui.TableSetColumnIndex(2);
            DrawPersonCellText(p.TimesISatInTheirLap.ToString(CultureInfo.InvariantCulture));

            ImGui.TableSetColumnIndex(3);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2);
            DrawPersonCellText(UiWidgets.FormatDuration(TimeSpan.FromSeconds(p.TimeISatInTheirLapSeconds)));
            ImGui.PopStyleColor();

            ImGui.TableSetColumnIndex(4);
            DrawPersonCellText(p.TimesTheySatInMyLap.ToString(CultureInfo.InvariantCulture));

            ImGui.TableSetColumnIndex(5);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2);
            DrawPersonCellText(UiWidgets.FormatDuration(TimeSpan.FromSeconds(p.TimeTheySatInMyLapSeconds)));
            ImGui.PopStyleColor();

            ImGui.TableSetColumnIndex(6);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2);
            DrawPersonCellText(FormatLastLap(p.LastLapUtc));
            ImGui.PopStyleColor();

            ImGui.TableSetColumnIndex(7);
            DrawPersonActions(p, idx);
        }
    }

    private static void DrawPersonCellText(string text)
    {
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 6 * ImGuiHelpers.GlobalScale);
        ImGui.TextUnformatted(text);
    }

    private void DrawSharedToolbar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var available = ImGui.GetContentRegionAvail().X;
        var recentWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X
            + ImGui.CalcTextSize("Recent only").X + 2 * gap + 76 * scale + ImGui.CalcTextSize("minutes").X;
        var actionsWidth = ImGui.CalcTextSize("Copy totals").X + ImGui.CalcTextSize("Reset all...").X + 48 * scale + gap;
        var labelWidth = ImGui.CalcTextSize("Search").X + gap;
        var searchSpace = available - recentWidth - actionsWidth - labelWidth - 2 * gap - 16 * scale;
        var inline = searchSpace >= 120 * scale;
        using var toolbar = ImRaii.Group();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Search");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(80 * scale, Math.Min(300 * scale, inline
            ? searchSpace
            : available - labelWidth)));
        ImGui.InputTextWithHint("##lapcat.search","Search names...",ref search,120);
        if(inline) ImGui.SameLine();
        DrawRecentFilter();
        if(inline || available >= recentWidth + actionsWidth + gap)
            ImGui.SameLine();
        DrawToolbarActions();
    }

    private void DrawRecentFilter()
    {
        using var filter = ImRaii.Group();
        var onlyRecent = showOnlyRecent;
        if(ImGui.Checkbox("Recent only",ref onlyRecent)) showOnlyRecent = onlyRecent;
        ImGui.SameLine();
        using(ImRaii.Disabled(!showOnlyRecent))
        {
            ImGui.SetNextItemWidth(76 * ImGuiHelpers.GlobalScale);
            var minutes = recentMinutes;
            if(ImGui.InputInt("##lapcat.recent.minutes",ref minutes,0,0))
                recentMinutes = Math.Clamp(minutes,1,60 * 24 * 7);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("minutes");
        }
    }

    private void DrawToolbarActions()
    {
        using var actions = ImRaii.Group();
        if(UiWidgets.SmallPillButton("Copy totals",ImGuiColors.DalamudGrey2))
            ImGui.SetClipboardText(BuildTotalsText());
        ImGui.SameLine();
        if(UiWidgets.SmallPillButton("Reset all...",ImGuiColors.DalamudRed))
            openResetAllPopupThisFrame = true;
    }

    private System.Collections.Generic.List<Configuration.PersonStats> ApplyPeopleFilters(System.Collections.Generic.IReadOnlyList<Configuration.PersonStats> source)
    {
        var rows = source.ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            rows = rows
                .Where(p => p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            (p.Key?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        if (showOnlyRecent)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-Math.Abs(recentMinutes));
            rows = rows.Where(p => p.LastLapUtc >= cutoff).ToList();
        }

        return rows;
    }

    private static System.Collections.Generic.List<Configuration.PersonStats> ApplyTableSort(
        System.Collections.Generic.List<Configuration.PersonStats> rows, bool directions)
    {
        var specs = ImGui.TableGetSortSpecs();
        if (specs.SpecsCount == 0)
            return rows;

        var spec = specs.Specs;
        var descending = spec.SortDirection == ImGuiSortDirection.Descending;
        var column = spec.ColumnIndex;
        System.Collections.Generic.List<Configuration.PersonStats> Sort<T>(Func<Configuration.PersonStats, T> key,
            System.Collections.Generic.IComparer<T>? comparer = null)
            => (descending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer))
                .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Key, StringComparer.Ordinal).ToList();

        specs.SpecsDirty = false;
        if (column == 1)
            return Sort(p => p.DisplayName, StringComparer.OrdinalIgnoreCase);
        if (directions)
        {
            return column switch
            {
                2 => Sort(p => p.TimesISatInTheirLap),
                3 => Sort(p => p.TimeISatInTheirLapSeconds),
                4 => Sort(p => p.TimesTheySatInMyLap),
                5 => Sort(p => p.TimeTheySatInMyLapSeconds),
                6 => Sort(p => p.LastLapUtc),
                _ => rows,
            };
        }

        return column switch
        {
            2 => Sort(p => p.LapCount),
            3 => Sort(p => p.LastLapUtc),
            5 => Sort(p => p.TotalLapSeconds),
            6 => Sort(p => p.LongestLapSeconds),
            _ => rows,
        };
    }

    private void DrawPersonActions(Configuration.PersonStats p, int idx)
    {
        ImGui.PushID(p.Key ?? p.DisplayName ?? idx.ToString(CultureInfo.InvariantCulture));

        if (UiWidgets.SmallPillButton("Reset", ImGuiColors.DalamudRed))
        {
            pendingResetKey = p.Key;
            pendingResetAtUtc = DateTime.UtcNow;
            openResetPopupThisFrame = true;
        }

        ImGui.PopID();
    }

    private void DrawSettingsTab()
    {
        using var settingsSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing,new Vector2(10,10) * ImGuiHelpers.GlobalScale);
        using var settingsPage = ImRaii.Child("lapcat.settings.page",new Vector2(0,0),false);
        if (!settingsPage) return;
        using (UiWidgets.SettingsSection("Lap tracking"))
        {
            bool require = cfg.RequireSitEmote;
            if (ImGui.Checkbox("Require /sit or /groundsit before counting", ref require))
            {
                cfg.RequireSitEmote = require;
                save();
            }
        }
        using (UiWidgets.SettingsSection("Feature Removal"))
        {
            ImGui.TextWrapped("Uncheck a feature to hide its tab. Saved data is kept.");
            var enabled = cfg.AchievementsEnabled;
            if (ImGui.Checkbox("Achievements", ref enabled))
            {
                cfg.AchievementsEnabled = enabled;
                selectAchievementsTab = false;
                focusedAchievementId = null;
                if (enabled) statisticsManager.RefreshAchievements();
                save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Disabling achievements also silences achievement chat messages, toasts, and sounds.");
            var calendarEnabled = cfg.CalendarEnabled;
            if (ImGui.Checkbox("Calendar", ref calendarEnabled))
            {
                cfg.CalendarEnabled = calendarEnabled;
                save();
            }
            var leaderboardEnabled = cfg.LeaderboardEnabled;
            if (ImGui.Checkbox("Leaderboard", ref leaderboardEnabled))
            {
                cfg.LeaderboardEnabled = leaderboardEnabled;
                save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Hides the tab. Sharing is controlled separately under Online leaderboard.");
        }
        using (UiWidgets.SettingsSection("Achievement notifications"))
        {
            using var disabled = ImRaii.Disabled(!cfg.AchievementsEnabled);
            bool notifications = cfg.ShowAchievementNotifications;
            if (ImGui.Checkbox("Show achievement toasts", ref notifications))
            {
                cfg.ShowAchievementNotifications = notifications;
                save();
            }
            ImGui.TextUnformatted("Affects popup notifications only.");
    
        }
        leaderboardUi.DrawSettings(plugin.Leaderboard);
        using (UiWidgets.SettingsSection("Tools"))
        {
            if (ImGui.Button("Open statistics"))
                StatisticsWindow.IsOpen = true;
            if (ImGui.Button("Open debug"))
                DebugWindow.IsOpen = true;
        }
        using (UiWidgets.SettingsSection("Plugin updates"))
        {
            if (ImGui.Button("View update notes")) plugin.OpenUpdateNotes();
        }
    }


    private void DrawAchievementsTab()
    {
        DrawTopCards();
        ImGui.Spacing();
        ImGui.TextUnformatted("Achievements");
        ImGui.SameLine();
        var achievements = statisticsManager.Achievements;
        var unlockedCount = achievements.Definitions.Count(achievements.IsUnlocked);
        ImGui.TextColored(new Vector4(0.65f,0.84f,1f,1f),$"{unlockedCount}/{achievements.Definitions.Count}");
        ImGui.Separator();
        using var tabs = ImRaii.TabBar("lapcat.achievements.tabs");
        if (!tabs)
            return;

        using (var unlockedTab = ImRaii.TabItem("Unlocked",
                   focusedAchievementId is not null ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
        {
            if (unlockedTab)
            {
                foreach (var definition in statisticsManager.Achievements.Definitions)
                    if (statisticsManager.Achievements.IsUnlocked(definition))
                        DrawAchievement(definition, true);
                focusedAchievementId = null;
            }
        }

        using (var progressTab = ImRaii.TabItem("In Progress"))
        {
            if (progressTab)
            {
                foreach (var definition in statisticsManager.Achievements.Definitions)
                    if (!statisticsManager.Achievements.IsUnlocked(definition))
                        DrawAchievement(definition, false);
            }
        }
    }

    private void DrawAchievement(AchievementDefinition definition, bool unlocked)
    {
        using var id = ImRaii.PushId(definition.Id);
        var unlockedUtc = statisticsManager.Achievements.GetUnlockedUtc(definition);
        var isNew = unlockedUtc.HasValue && DateTime.UtcNow - unlockedUtc.Value <= TimeSpan.FromHours(2);
        ImGui.TextUnformatted($"{(unlocked ? "✓ " : "🔒 ")}{definition.Name}{(isNew ? "  NEW" : "")}");
        ImGui.TextColored(ImGuiColors.DalamudGrey2, definition.Description);

        var progress = Math.Min(statisticsManager.Achievements.GetProgress(definition), definition.Target);
        var progressText = definition.IsDuration
            ? $"{UiWidgets.FormatDuration(TimeSpan.FromSeconds(progress))} / {UiWidgets.FormatDuration(TimeSpan.FromSeconds(definition.Target))}"
            : $"{progress.ToString("N0", CultureInfo.InvariantCulture)} / {definition.Target.ToString("N0", CultureInfo.InvariantCulture)}";
        ImGui.TextUnformatted(progressText);
        if (unlockedUtc.HasValue)
            ImGui.TextColored(ImGuiColors.HealerGreen, $"Unlocked {unlockedUtc.Value.ToLocalTime():MMM d, yyyy h:mm tt}");
        if (string.Equals(focusedAchievementId, definition.Id, StringComparison.Ordinal))
            ImGui.SetScrollHereY(0.5f);
        ImGui.Separator();
    }

    private void DrawStatisticsContent()
    {
        DrawTopCards();
        ImGui.Spacing();
        var stats = statisticsManager.Statistics;
        ImGui.TextUnformatted("Lifetime Statistics");
        ImGui.Separator();
        using (var table = ImRaii.Table("lapcat.statistics.summary", 2,
                   ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Statistic", ImGuiTableColumnFlags.WidthStretch, 1.15f);
                ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch, 1.85f);
                DrawStatisticRow("Total Sits", stats.TotalRawSessions.ToString("N0", CultureInfo.InvariantCulture));
                if (cfg.AchievementsEnabled)
                    DrawStatisticRow("Achievement Sessions", stats.AchievementSessionCredits.ToString("N0", CultureInfo.InvariantCulture));
                DrawStatisticRow("I Sat In Their Lap", stats.TimesISatInTheirLaps.ToString("N0", CultureInfo.InvariantCulture));
                DrawStatisticRow("They Sat In My Lap", stats.TimesTheySatInMyLap.ToString("N0", CultureInfo.InvariantCulture));
                DrawStatisticRow("Credited Visits", stats.CreditedVisits.ToString("N0", CultureInfo.InvariantCulture));
                DrawStatisticRow("Unique LapCats", stats.UniqueLapCats.ToString("N0", CultureInfo.InvariantCulture));
                DrawStatisticRow("Total Lap Time", UiWidgets.FormatDuration(TimeSpan.FromSeconds(stats.TotalLapTimeSeconds)));
                DrawStatisticRow("Time In Their Laps", UiWidgets.FormatDuration(TimeSpan.FromSeconds(stats.TimeISatInTheirLapsSeconds)));
                DrawStatisticRow("Time Hosting LapCats", UiWidgets.FormatDuration(TimeSpan.FromSeconds(stats.TimeTheySatInMyLapSeconds)));
                DrawStatisticRow("Longest Session", UiWidgets.FormatDuration(TimeSpan.FromSeconds(stats.LongestSessionSeconds)));
                DrawStatisticRow("Current Streak", $"{stats.CurrentStreak} day(s)");
                DrawStatisticRow("Longest Streak", $"{stats.LongestStreak} day(s)");
                DrawStatisticRow("Days With LapCats", stats.DaysWithLapCats.ToString("N0", CultureInfo.InvariantCulture));
                DrawStatisticRow("First LapCat", FormatTimestamp(stats.FirstLapUtc));
                DrawStatisticRow("Most Recent", FormatTimestamp(stats.MostRecentLapUtc));
            }
        }
        if (cfg.AchievementsEnabled)
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey2))
                ImGui.TextWrapped("Session achievements can earn up to two credits per calendar day. Total Sits still counts every session.");
    }

    private static void DrawStatisticRow(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextColored(ImGuiColors.DalamudGrey, label);
        ImGui.TableSetColumnIndex(1);
        ImGui.TextWrapped(value);
    }

    private static string FormatTimestamp(DateTime? utc)
        => utc.HasValue
            ? utc.Value.ToLocalTime().ToString("MMM d, yyyy h:mm tt", CultureInfo.InvariantCulture)
            : "Tracking begins with this update";

    private void DrawDebugContent()
    {
        DrawTopCards();
        ImGui.Spacing();
        ImGui.TextUnformatted("Debug");
        ImGui.Separator();

        ImGui.TextUnformatted($"Hook ready: {(emoteHook?.HookReady ?? false)}");
        ImGui.TextUnformatted($"Detection active: {plugin.LastHookActive}");

        if (emoteHook?.LastRelevantEvent is { } evt)
        {
            var age = (DateTime.UtcNow - evt.TimestampUtc).TotalSeconds;
            ImGui.Spacing();
            ImGui.TextUnformatted("Recent Sit Event");
            ImGui.TextUnformatted($"emote={evt.EmoteId} age={age:0.00}s");
            ImGui.TextUnformatted($"instigator={evt.InstigatorName} target={evt.TargetName}");
            ImGui.TextUnformatted($"direction={(evt.InstigatorIsLocal ? "Local -> Target" : evt.TargetIsLocal ? "Other -> Local" : "Not local")}");
        }
        else
        {
            ImGui.Spacing();
            ImGui.TextUnformatted("Recent Sit Event");
            ImGui.TextUnformatted("No local sit event captured yet.");
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Detection Result");

        if (plugin.LastDebugInfo.HasValue)
        {
            var d = plugin.LastDebugInfo.Value;
            ImGui.TextUnformatted($"Partner: {(string.IsNullOrWhiteSpace(d.CandidateName) ? "None" : d.CandidateName)}");
            ImGui.TextUnformatted($"role={d.CurrentRole} status={d.CurrentStatus}");
            ImGui.TextUnformatted($"localMode={d.LocalMode}");
            ImGui.TextUnformatted($"partnerMode={d.PartnerMode}");
            ImGui.TextUnformatted($"state(local/partner)={d.LocalStateOk}/{d.PartnerStateOk}");
            ImGui.TextUnformatted($"dist3={d.Distance3D:0.00} horizXZ={d.HorizontalXZ:0.00} vertical={d.VerticalDelta:0.00}");
            ImGui.TextUnformatted($"checks(radius/xy/vertical)={d.PassRadius}/{d.PassXY}/{d.PassVertical}");
            ImGui.TextUnformatted($"stable={d.StableSeconds:0.00}/{cfg.StableSecondsToCount:0.00}");
            ImGui.TextUnformatted($"missing={d.MissingSeconds:0.00}/{cfg.SessionBreakGraceSeconds:0.00}");
            ImGui.TextUnformatted($"detectorReason={d.Reason}");
        }
        else
        {
            ImGui.TextUnformatted("No detector state available yet.");
        }
    }

    private void DrawResetModal()
    {
        using var popup = ImRaii.PopupModal("lapcat.reset.modal", ref resetModalOpen,
            ImGuiWindowFlags.AlwaysAutoResize);

        if (!popup) return;

        ImGui.TextUnformatted("Reset this person's lap count?");
        ImGui.Spacing();

        if (UiWidgets.SmallPillButton("Cancel", ImGuiColors.DalamudGrey2))
        {
            ImGui.CloseCurrentPopup();
            pendingResetKey = null;
            pendingResetAtUtc = null;
        }

        ImGui.SameLine();

        if (UiWidgets.SmallPillButton("Reset", ImGuiColors.DalamudRed))
        {
            if (!string.IsNullOrWhiteSpace(pendingResetKey))
            {
                tracker.ResetCurrent();
                cfg.People.Remove(pendingResetKey);
                statisticsManager.ResetCharacter(pendingResetKey);
                tracker.RecalculateTotalsFromPeople();
                save();
            }

            ImGui.CloseCurrentPopup();
            pendingResetKey = null;
            pendingResetAtUtc = null;
        }
    }

    private void DrawResetAllModal()
    {
        using var popup = ImRaii.PopupModal("lapcat.resetall.modal", ref resetAllModalOpen,
            ImGuiWindowFlags.AlwaysAutoResize);

        if (!popup) return;

        ImGui.TextUnformatted("Reset ALL lap counts?");
        ImGui.Spacing();
        ImGui.TextColored(ImGuiColors.DalamudGrey2, "This cannot be undone.");

        ImGui.Spacing();

        if (UiWidgets.SmallPillButton("Cancel", ImGuiColors.DalamudGrey2))
        {
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();

        if (UiWidgets.SmallPillButton("Reset ALL", ImGuiColors.DalamudRed))
        {
            cfg.People.Clear();
            tracker.ResetAllTotals();
            statisticsManager.ResetAll();
            save();
            ImGui.CloseCurrentPopup();
        }
    }

    private string BuildTotalsText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Lap Cat Counter Totals");
        sb.AppendLine($"Total Sessions: {tracker.TotalLaps}");
        sb.AppendLine($"Unique Partners: {tracker.UniquePeople}");
        sb.AppendLine($"I Sat In Laps: {tracker.TotalTimesISatInTheirLaps} ({UiWidgets.FormatDuration(tracker.TotalTimeISatInTheirLaps)})");
        sb.AppendLine($"They Sat In Mine: {tracker.TotalTimesTheySatInMyLap} ({UiWidgets.FormatDuration(tracker.TotalTimeTheySatInMyLap)})");
        sb.AppendLine();

        foreach (var p in tracker.TopPeople(200).OrderByDescending(x => x.LapCount))
            sb.AppendLine($"{p.DisplayName}: {p.LapCount}");

        return sb.ToString();
    }

    private static string FormatLastLap(DateTime utc)
    {
        if (utc == DateTime.MinValue)
            return "—";

        var now = DateTime.UtcNow;
        var delta = now - utc;

        if (delta.TotalSeconds < 60) return "just now";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes}m ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours}h ago";

        return utc.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture);
    }
}
