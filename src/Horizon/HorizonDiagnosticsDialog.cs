using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace TerraVista;

internal sealed class HorizonDiagnosticsDialog : HudElement
{
    private readonly ICoreClientAPI api;
    private readonly HorizonClient horizon;
    private GuiElementDynamicText? text;
    private long updateListener;

    internal HorizonDiagnosticsDialog(ICoreClientAPI api, HorizonClient horizon) : base(api)
    {
        this.api = api;
        this.horizon = horizon;
    }

    public override bool Focusable => false;
    public override double DrawOrder => 0.98;

    public override bool ShouldReceiveKeyboardEvents() => false;
    public override bool ShouldReceiveMouseEvents() => false;

    public override void OnGuiOpened()
    {
        SingleComposer = api.Gui.CreateCompo("terravista-debug-overlay",
                ElementBounds.Percentual(EnumDialogArea.LeftBottom, 0.88, 0.38)
                    .WithFixedAlignmentOffset(8, -8))
            .AddDynamicText("", CairoFont.WhiteSmallishText().WithStroke(ColorUtil.BlackArgbDouble, 1.5),
                ElementBounds.Fill, "terravista-debug-text")
            .Compose();
        text = SingleComposer.GetDynamicText("terravista-debug-text");
        horizon.SetDiagnosticsVisible(true);
        updateListener = api.Event.RegisterGameTickListener(UpdateText, 500);
        UpdateText(0);
        base.OnGuiOpened();
    }

    private void UpdateText(float dt)
    {
        text?.SetNewText(horizon.DebugStatistics());
    }

    internal void ToggleOverlay()
    {
        if (IsOpened()) TryClose();
        else TryOpen(withFocus: false);
    }

    public override void OnGuiClosed()
    {
        if (updateListener != 0) api.Event.UnregisterGameTickListener(updateListener);
        updateListener = 0;
        text = null;
        horizon.SetDiagnosticsVisible(false);
        ClearComposers();
        base.OnGuiClosed();
    }
}
