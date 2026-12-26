using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace LapCatCounter;

internal sealed class ToolWindow : Window
{
    private readonly Action drawContent;

    public ToolWindow(string title, string id, Action drawContent)
        : base(title + "###" + id)
    {
        this.drawContent = drawContent;
        Size = new Vector2(720, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 300),
            MaximumSize = new Vector2(1200, 1000),
        };
        RespectCloseHotkey = true;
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
        using var content = ImRaii.Child("content", Vector2.Zero, false);
        if (content) drawContent();
    }
}
