using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace TerraVista;

internal sealed class TerraVistaSettingsDialog(ICoreClientAPI api,TerraVistaConfig config,Action<int,bool,int> apply)
    : GuiDialog(api)
{
    public const string Hotkey="terravista-settings";
    public override string ToggleKeyCombinationCode=>Hotkey;

    public override void OnGuiOpened()
    {
        int distance=config.HorizonDistanceBlocks, preload=config.PreloadDistanceBlocks;
        bool assist=config.UseServerAssistance;
        var font=CairoFont.WhiteSmallText();
        var bg=ElementStdBounds.DialogBackground().WithFixedPadding(GuiStyle.ElementToDialogPadding);
        var composer=capi.Gui.CreateCompo(Hotkey,ElementStdBounds.AutosizedMainDialog)
            .AddShadedDialogBG(bg).AddDialogTitleBar(Lang.Get("terravista:settings-title"),()=>TryClose())
            .BeginChildElements(bg)
            .AddStaticText(Lang.Get("terravista:radius"),font,ElementBounds.Fixed(0,28,360,24))
            .AddSlider(v=>{ distance=v; return true; },ElementBounds.Fixed(0,56,360,22),"distance")
            .AddStaticText(Lang.Get("terravista:preload"),font,ElementBounds.Fixed(0,94,360,26))
            .AddSlider(v=>{ preload=v; return true; },ElementBounds.Fixed(0,124,360,22),"preload")
            .AddStaticText(Lang.Get("terravista:assist"),font,ElementBounds.Fixed(0,166,300,30))
            .AddSwitch(v=>assist=v,ElementBounds.Fixed(320,161,36,32),"assist")
            .AddSmallButton(Lang.Get("Cancel"),TryClose,ElementBounds.Fixed(0,214,100,28))
            .AddSmallButton(Lang.Get("terravista:apply"),()=>
            {
                apply(distance,assist,preload);
                return TryClose();
            },ElementBounds.Fixed(260,214,100,28),key:"apply")
            .EndChildElements().Compose();
        // Commands and older JSON files can contain distances between chunk boundaries.
        composer.GetSlider("distance").SetValues(distance,256,32768,distance%32==0 ? 32 : 1,Lang.Get("terravista:blocks"));
        composer.GetSlider("preload").SetValues(preload,0,4096,preload%32==0 ? 32 : 1,Lang.Get("terravista:blocks"));
        composer.GetSwitch("assist").SetValue(assist);
        SingleComposer=composer;
        base.OnGuiOpened();
    }

    public override void OnGuiClosed()
    {
        ClearComposers();
        base.OnGuiClosed();
    }
}
