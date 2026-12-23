using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;

namespace LapCatCounter.Leaderboard;

internal sealed class LeaderboardUi
{
    private string server = "";
    private string username = "";
    private string recovery = "";
    private string confirmation = "";
    private bool showCode;
    private bool advanced;
    private bool forgetConfirmation;
    private bool removeConfirmation;
    private bool initialized;
    private static readonly Vector4 PastelBlue = new(0.65f,0.84f,1f,1f);

    public void DrawSettings(LeaderboardClient? client)
    {
        using (UiWidgets.SettingsSection("Online leaderboard"))
        {
            if (client is null)
            {
                ImGui.TextUnformatted("Leaderboard settings are unavailable.");
                return;
            }
            if (!initialized)
            {
                server = client.View.Settings.ServerUrl;
                username = client.View.Settings.PendingUsername;
                initialized = true;
            }
            ImGui.TextUnformatted(LeaderboardProtocol.Consent);
            var consent = client.Enabled;
            if (ImGui.Checkbox("I accept and enable the leaderboard",ref consent))
            {
                client.SetEnabled(consent);
                if (!consent) showCode = false;
            }
            if (consent)
            {
                ImGui.TextUnformatted("Choose a nickname. (I suggest it not be related to your characters) Updates every five minutes.");
                if ((client.Busy || client.View.ServerDown) && client.View.Action is not ("create" or "recover"))
                    Status(client);
                var profile = client.View.Settings;
                if (profile.Username.Length == 0)
                {
                    using (ImRaii.Disabled(client.Busy))
                    {
                        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
                        ImGui.InputTextWithHint("##leaderboard.username","Choose a unique username",ref username,24);
                        ImGui.SameLine();
                        if (UiWidgets.SmallPillButton("Join leaderboard",PastelBlue)) client.Create(username);
                        ErrorLine(client,"create");
                        UiWidgets.MutedText("3-24 letters, numbers, underscores or hyphens.");
                        ImGui.TextUnformatted("Already have a profile?");
                        ImGui.SetNextItemWidth(Math.Min(320 * ImGuiHelpers.GlobalScale,ImGui.GetContentRegionAvail().X - 16 * ImGuiHelpers.GlobalScale));
                        ImGui.InputTextWithHint("##leaderboard.recovery","Paste your recovery code",ref recovery,80,ImGuiInputTextFlags.Password);
                        if (UiWidgets.SmallPillButton("Recover profile",PastelBlue)) { client.Recover(recovery); recovery = ""; }
                        ErrorLine(client,"recover");
                    }
                }
                else
                {
                    ImGui.TextColored(PastelBlue,"Username: " + profile.Username);
                    ImGui.TextUnformatted("Recovery key");
                    var savedCode = profile.RecoveryCode;
                    var scale = ImGuiHelpers.GlobalScale;
                    var inline = ImGui.GetContentRegionAvail().X >= 420 * scale;
                    ImGui.SetNextItemWidth(Math.Max(80 * scale,Math.Min(400 * scale,
                        ImGui.GetContentRegionAvail().X - (inline ? 160 : 16) * scale)));
                    var flags = ImGuiInputTextFlags.ReadOnly;
                    if (!showCode) flags |= ImGuiInputTextFlags.Password;
                    ImGui.InputText("##leaderboard.saved-code",ref savedCode,80,flags);
                    if (inline) ImGui.SameLine();
                    if (UiWidgets.SmallPillButton(showCode ? "Hide key" : "Show key",PastelBlue)) showCode = !showCode;
                    ImGui.SameLine();
                    if (UiWidgets.SmallPillButton("Copy key",PastelBlue)) ImGui.SetClipboardText(profile.RecoveryCode);
                    ImGui.TextUnformatted("Keep this key safe. It is saved on this PC; anyone holding it can control your entry.");
                    ImGui.TextUnformatted("Recovery restores your online profile. Your local totals must exceed the saved online totals before they increase again.");
                }
            }
        }
        if (client is null) return;
        var settings = client.View.Settings;
        using var advancedSection = UiWidgets.SettingsSection("Advanced");
        ImGui.Checkbox("Advanced options",ref advanced);
        if(advanced)
        {
            ImGui.Spacing();
            using(ImRaii.Disabled(client.Busy))
            {
                ImGui.SetNextItemWidth(Math.Min(360*ImGuiHelpers.GlobalScale,ImGui.GetContentRegionAvail().X));
                ImGui.InputText("Service URL",ref server,240);
                if(UiWidgets.SmallPillButton("Save address",PastelBlue)) client.SetServer(server);
            }
            ImGui.TextUnformatted("Use an HTTPS service address. Saved profiles are tied to their original server.");
            ErrorLine(client,"server");
            if(settings.RecoveryCode.Length>0)
            {
                using(ImRaii.Disabled(client.Busy))
                {
                    if(ImGui.Button("Forget profile on this PC")) forgetConfirmation=!forgetConfirmation;
                    if(forgetConfirmation)
                    {
                        ImGui.TextUnformatted("Save the code elsewhere first. Forgetting removes the local code and turns online mode off; the server entry stays unchanged.");
                        if(ImGui.Button("Confirm forget locally")) { client.ForgetLocal(); forgetConfirmation=false; showCode=false; }
                    }
                }
            }
            if(settings.Username.Length>0)
            {
                using(ImRaii.Disabled(!client.Enabled||client.Busy))
                {
                    if(ImGui.Button("Remove online entry")) removeConfirmation=!removeConfirmation;
                    if(removeConfirmation)
                    {
                        ImGui.InputText("Type DELETE",ref confirmation,12);
                        using(ImRaii.Disabled(confirmation!="DELETE"))
                            if(ImGui.Button("Confirm online deletion")) { client.DeleteEntry(); removeConfirmation=false; confirmation=""; showCode=false; }
                    }
                }
            }
        }
    }

    public void DrawBoard(LeaderboardClient? client)
    {
        UiWidgets.SectionHeader("Total session time");
        if(client is null)
        {
            ImGui.TextWrapped("The leaderboard is unavailable.");
            return;
        }
        if(!client.Enabled || client.View.Settings.Username.Length==0)
            ImGui.TextWrapped("Public top 20. To share your own totals and show your rank, set up your profile in Settings.");
        else
            ImGui.TextWrapped("Top 20 by total lap time. Your entry is highlighted in blue.");
        if(client.View.ServerDown || client.View.ErrorCode.Length>0) Status(client);
        var board=client.View.Board;
        if(board is null) { ImGui.TextUnformatted(client.View.ServerDown ? "" : "Loading leaderboard..."); return; }
        if(board.Entries.Length==0) { ImGui.TextUnformatted("No entries yet."); return; }
        ImGui.Spacing();
        var scale = ImGuiHelpers.GlobalScale;
        var compact = ImGui.GetContentRegionAvail().X < 620 * scale;
        using var cellPadding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding,new Vector2(12,10) * scale);
        using var table=ImRaii.Table(compact ? "lapcat.leaderboard.compact" : "lapcat.leaderboard.columns",compact ? 2 : 4,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp,
            new Vector2(0,Math.Max(80 * scale,ImGui.GetContentRegionAvail().Y)));
        if(!table) return;
        ImGui.TableSetupScrollFreeze(0,1);
        ImGui.TableSetupColumn("Rank",ImGuiTableColumnFlags.WidthFixed,56 * scale);
        ImGui.TableSetupColumn("Username",ImGuiTableColumnFlags.WidthStretch,compact ? 1 : 0.35f);
        if(!compact)
        {
            ImGui.TableSetupColumn("Total time",ImGuiTableColumnFlags.WidthStretch,0.65f);
            ImGui.TableSetupColumn("Sessions",ImGuiTableColumnFlags.WidthFixed,94 * scale);
        }
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0,ImGui.ColorConvertFloat4ToU32(new Vector4(0.22f,0.19f,0.29f,1f)));
        var labels = compact ? new[]{"Rank","Player and lap time"} : new[]{"Rank","Username","Total time","Sessions"};
        for(var column=0;column<labels.Length;column++)
        {
            ImGui.TableSetColumnIndex(column);
            CenteredCell(labels[column],false);
        }
        var rowIndex = 0;
        foreach(var row in board.Entries)
        {
            ImGui.TableNextRow();
            var background = row.IsYou
                ? new Vector4(0.23f,0.36f,0.49f,1f)
                : rowIndex % 2 == 0
                    ? new Vector4(0.16f,0.14f,0.20f,0.98f)
                    : new Vector4(0.21f,0.18f,0.26f,0.98f);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0,ImGui.ColorConvertFloat4ToU32(background));
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1,0);
            rowIndex++;
            ImGui.TableSetColumnIndex(0);
            CenteredCell(row.Rank.ToString(System.Globalization.CultureInfo.InvariantCulture),row.IsYou);
            ImGui.TableSetColumnIndex(1);
            CenteredCell(row.Username,row.IsYou);
            if(compact)
                CenteredCell(LeaderboardDisplay.Summary(row.Seconds,row.Sessions),false);
            else
            {
                ImGui.TableSetColumnIndex(2);
                CenteredCell(LeaderboardDisplay.Duration(row.Seconds),false);
                ImGui.TableSetColumnIndex(3);
                CenteredCell(row.Sessions.ToString("N0",System.Globalization.CultureInfo.InvariantCulture),false);
            }
        }
    }

    private static void CenteredCell(string text,bool mine)
    {
        var available = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPosX();
        using var color = ImRaii.PushColor(ImGuiCol.Text,mine ? PastelBlue : new Vector4(0.94f,0.93f,0.97f,1f));
        var line = "";
        foreach(var word in text.Split(' '))
        {
            var candidate = line.Length==0 ? word : line+" "+word;
            if(line.Length>0 && ImGui.CalcTextSize(candidate).X>available)
            {
                ImGui.SetCursorPosX(start + Math.Max(0,(available-ImGui.CalcTextSize(line).X)/2));
                ImGui.TextUnformatted(line);
                line=word;
            }
            else line=candidate;
        }
        ImGui.SetCursorPosX(start + Math.Max(0,(available-ImGui.CalcTextSize(line).X)/2));
        ImGui.TextWrapped(line);
    }

    private static void ErrorLine(LeaderboardClient client,string action)
    {
        if(client.View.Action!=action||client.View.ErrorCode.Length==0) return;
        var detail=client.View.ErrorCode switch
        {
            "USERNAME_TAKEN" => "That username is taken. Choose another.",
            "SERVER_UNAVAILABLE" => "Server not reachable. Please try again later.",
            "INVALID_CODE" => "That recovery code was not recognized.",
            _ => client.View.Status,
        };
        ImGui.SetWindowFontScale(0.9f);
        ImGui.TextColored(new Vector4(1f,0.66f,0.7f,1f),detail+" ["+client.View.ErrorCode+"]");
        ImGui.SetWindowFontScale(1f);
    }
    private static void Cell(string text,bool mine)
    { if(mine) ImGui.TextColored(PastelBlue,text); else ImGui.TextUnformatted(text); }
    private static void Status(LeaderboardClient client)
    {
        ImGui.TextWrapped(client.View.Status);
        if(client.Busy) ImGui.TextUnformatted("Connecting...");
        if(client.View.ServerDown)
        {
            ImGui.TextWrapped("Previously loaded rows may be out of date.");
            if(ImGui.Button("Open support Discord")) Util.OpenLink(LeaderboardProtocol.Discord);
        }
    }
}
