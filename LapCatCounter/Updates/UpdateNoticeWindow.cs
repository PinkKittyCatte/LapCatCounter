using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace LapCatCounter.Updates;

internal sealed class UpdateNoticeWindow : Window
{
    private readonly Configuration config;
    private readonly Action save;
    private readonly ReleaseNotesHistory notes;
    private bool checkedOnLogin;
    private static readonly string[] DismissLabels =
    {
        "kthx", "sweet", "yeah yeah", "cool", "aight", "neat!", "don't curr", "back to laps", "k", "heck yeah", "understood-ish", "totally read that",
    };
    private string dismissLabel = "kthx";

    public override void OnOpen()
    {
        dismissLabel = DismissLabels[Random.Shared.Next(DismissLabels.Length)];
        base.OnOpen();
    }

    public UpdateNoticeWindow(Configuration config, Action save)
        : base("What's new in Lap Cat Counter###lapcat.update-notice", ImGuiWindowFlags.NoCollapse)
    {
        this.config = config;
        this.save = save;
        using var stream = typeof(UpdateNoticeWindow).Assembly.GetManifestResourceStream("LapCatCounter.ReleaseNotes.json")
            ?? throw new FileNotFoundException("Bundled release notes are missing.");
        using var reader = new StreamReader(stream);
        notes = ReleaseNotesHistory.Parse(reader.ReadToEnd());
        Size = new Vector2(590, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420, 260),
            MaximumSize = new Vector2(900, 800),
        };
        RespectCloseHotkey = true;
    }

    public void CheckForUpdate(bool loggedIn)
    {
        if (!loggedIn || checkedOnLogin) return;
        checkedOnLogin = true;
        if (ReleaseNotes.IsUnread(config.LastSeenUpdateVersion, notes.Latest.Version)) IsOpen = true;
    }

    public override void OnClose()
    {
        if (ReleaseNotes.IsUnread(config.LastSeenUpdateVersion, notes.Latest.Version))
        {
            config.LastSeenUpdateVersion = notes.Latest.Version;
            save();
        }
        base.OnClose();
    }

    public override void PreDraw()
    {
        UiStyle.PushWindowDefaults();
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        UiStyle.PopWindowDefaults();
    }

    public override void Draw()
    {
        ImGui.TextUnformatted("Release history");
        ImGui.Spacing();
        var footer = ImGui.GetFrameHeightWithSpacing() + 12 * ImGuiHelpers.GlobalScale;
        using (var content = ImRaii.Child("lapcat.update-notes", new Vector2(0, Math.Max(40 * ImGuiHelpers.GlobalScale,
                   ImGui.GetContentRegionAvail().Y - footer)), false))
        {
            if (content)
                foreach (var release in notes.Entries)
                {
                    using var section = UiWidgets.SettingsSection("Version " + release.Version);
                    ImGui.TextUnformatted(release.Title);
                    ImGui.Spacing();
                    foreach (var highlight in release.Highlights)
                    {
                        ImGui.Bullet();
                        ImGui.SameLine();
                        ImGui.TextUnformatted(highlight);
                    }
                }
        }
        var scale = ImGuiHelpers.GlobalScale;
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var buttonWidth = Math.Min(Math.Max(140 * scale, ImGui.CalcTextSize(dismissLabel).X + 32 * scale), availableWidth);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, (availableWidth - buttonWidth) / 2));
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 999 * scale);
        using var normal = ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.36f, 0.28f, 0.48f, 1f));
        using var hovered = ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.45f, 0.35f, 0.60f, 1f));
        using var active = ImRaii.PushColor(ImGuiCol.ButtonActive, new Vector4(0.51f, 0.40f, 0.68f, 1f));
        if (ImGui.Button(dismissLabel + "###lapcat.dismiss-update", new Vector2(buttonWidth, 0))) IsOpen = false;
    }
}
