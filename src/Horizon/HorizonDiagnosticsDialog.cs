using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal sealed class HorizonDiagnosticsDialog : GuiDialog
{
    private static readonly System.Reflection.FieldInfo DebugVisible =
        AccessTools.Field(typeof(HudDebugScreen), "displayFullDebugInfo")!;
    private readonly ICoreClientAPI api;
    private readonly HorizonClient horizon;
    private GuiComposer? composer;
    private GuiElementDynamicText? text;
    private long updateListener;

    internal HorizonDiagnosticsDialog(ICoreClientAPI api, HorizonClient horizon) : base(api)
    {
        this.api = api;
        this.horizon = horizon;
    }

    public override bool Focusable => false;
    public override double DrawOrder => 0.98;
    public override double InputOrder => 9999;
    public override string ToggleKeyCombinationCode => null!;

    public override void OnGuiOpened()
    {
        SingleComposer = api.Gui.CreateCompo("terravista-debug-overlay",
                ElementBounds.Fixed(EnumDialogArea.LeftBottom, 8, 8, 1050, 150)
                    .WithFixedAlignmentOffset(8, -8))
            .AddDynamicText("", CairoFont.WhiteSmallishText().WithStroke(ColorUtil.BlackArgbDouble, 1.5),
                ElementBounds.Fill, "terravista-debug-text")
            .Compose();
        composer = SingleComposer;
        text = SingleComposer.GetDynamicText("terravista-debug-text");
        updateListener = api.Event.RegisterGameTickListener(UpdateText, 500);
        UpdateText(0);
        base.OnGuiOpened();
    }

    private void UpdateText(float dt)
    {
        text?.SetNewText(horizon.DebugStatistics());
    }

    internal void FollowDebugScreen(object screen)
    {
        bool visible = DebugVisible.GetValue(screen) is true;
        if (visible && !IsOpened()) TryOpen();
        else if (!visible && IsOpened()) TryClose();
    }

    public override void OnGuiClosed()
    {
        if (updateListener != 0) api.Event.UnregisterGameTickListener(updateListener);
        updateListener = 0;
        text = null;
        composer = null;
        ClearComposers();
        base.OnGuiClosed();
    }
}
