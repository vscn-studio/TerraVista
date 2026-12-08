using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace TerraVista;

internal sealed class TerraVistaSettingsDialog : GuiDialog
{
    private readonly ICoreClientAPI api;
    private readonly HorizonClient horizon;
    public const string Hotkey = "terravista-settings";
    public override string ToggleKeyCombinationCode => Hotkey;
    private enum Page { Terrain, Textures, Server }
    private const int Width = 480;
    private const int ContentTopInset = 30;
    private const double TabWidth = 82;
    private const double TabGap = 3;
    private static readonly string[] PageButtons = ["tab-terrain-button", "tab-textures-button", "tab-server-button"];
    private static readonly int[] Resolutions = [1, 2, 4, 8, 16, 32, 64, 128, 256];
    private Page page;
    private TerraVistaConfig client = null!;
    private ServerSettingsReply? server;
    private HorizonServerConfig? serverDraft;
    private int requestId;
    private string serverStatus = "";
    private GuiElementToggleButton? pressedPage;

    public TerraVistaSettingsDialog(ICoreClientAPI api, HorizonClient horizon) : base(api)
    {
        this.api = api;
        this.horizon = horizon;
    }

    private static string T(string key) => Lang.Get("terravista:" + key);

    public override void OnGuiOpened()
    {
        page = Page.Terrain;
        client = horizon.Settings.Normalized();
        server = null;
        serverDraft = null;
        horizon.ServerSettingsReceived += ReceiveServerSettings;
        ComposePage();
        base.OnGuiOpened();
    }

    public override void OnGuiClosed()
    {
        horizon.ServerSettingsReceived -= ReceiveServerSettings;
        requestId++; // A delayed read belongs to the dialog session that requested it.
        pressedPage = null;
        ClearComposers();
        base.OnGuiClosed();
    }

    private void SelectPage(int index)
    {
        page = (Page)index;
        if (page == Page.Server && server == null)
        {
            bool requested = horizon.RequestServerSettings(new() { Id = ++requestId });
            serverStatus = requested ? "server-loading" : "server-unavailable";
        }
        ComposePage();
    }

    private void ReceiveServerSettings(ServerSettingsReply reply)
    {
        if (reply.Id != requestId || reply.Result != SettingsResult.Read) return;
        server = reply;
        serverDraft = reply.Config with {};
        if (page == Page.Server) ComposePage();
    }

    private bool Apply()
    {
        if (!horizon.ApplySettings(client))
        {
            capi.TriggerIngameError(this, Hotkey, T("client-save-failed"));
            return true;
        }
        if (server is { CanEdit: true } && serverDraft != server.Config)
        {
            var update = new ServerSettingsRequest { Id = ++requestId, Revision = server.Revision, Update = serverDraft };
            if (!horizon.RequestServerSettings(update))
            {
                capi.TriggerIngameError(this, Hotkey, T("server-unavailable"));
                return true;
            }
        }
        return TryClose();
    }

    private void ComposePage()
    {
        var tabFont = CairoFont.WhiteDetailText();
        double tabStart = Width - 36 - 3 * TabWidth - 2 * TabGap;
        var bg = ElementStdBounds.DialogBackground().WithFixedPadding(GuiStyle.ElementToDialogPadding);
        var composer = capi.Gui.CreateCompo(Hotkey, ElementStdBounds.AutosizedMainDialog)
            .AddShadedDialogBG(bg).AddDialogTitleBar(T("settings-title"), () => TryClose())
            .AddToggleButton(T("tab-terrain"), tabFont, _ => SelectPage(0),
                ElementBounds.Fixed(tabStart, 4, TabWidth, 22), PageButtons[0])
            .AddToggleButton(T("tab-textures"), tabFont.Clone(), _ => SelectPage(1),
                ElementBounds.Fixed(tabStart + TabWidth + TabGap, 4, TabWidth, 22), PageButtons[1])
            .AddToggleButton(T("tab-server"), tabFont.Clone(), _ => SelectPage(2),
                ElementBounds.Fixed(tabStart + 2 * (TabWidth + TabGap), 4, TabWidth, 22), PageButtons[2])
            .BeginChildElements(bg);
        switch (page)
        {
            case Page.Terrain:
                AddSlider(composer, "distance", "radius", 74, client.HorizonDistanceBlocks, 256, TerraVistaConfig.MaxRadius,
                    v => client.HorizonDistanceBlocks = v);
                AddSlider(composer, "preload", "preload", 137, client.PreloadDistanceBlocks, 0, 4096,
                    v => client.PreloadDistanceBlocks = v);
                AddSwitch(composer, "assist", 206, client.UseServerAssistance, v => client.UseServerAssistance = v);
                AddSwitch(composer, "full-world", 243, client.FullWorldLoad, v => client.FullWorldLoad = v);
                AddNote(composer, T("full-world-hint"), 281);
                break;
            case Page.Textures:
                AddTextures(composer, client.TextureOptimization);
                break;
            case Page.Server:
                AddServer(composer);
                break;
        }
        composer.AddSmallButton(Lang.Get("Cancel"), TryClose, ElementBounds.Fixed(0, ContentY(335), 100, 28), key: "cancel")
            .AddSmallButton(T("apply"), Apply, ElementBounds.Fixed(Width-100, ContentY(335), 100, 28), key: "apply")
            .EndChildElements();
        composer.OnComposed += () =>
        {
            for (int i = 0; i < PageButtons.Length; i++)
                composer.GetToggleButton(PageButtons[i]).SetValue((int)page == i);
        };
        SingleComposer = composer.Compose();
    }

    public override void OnMouseDown(MouseEvent args)
    {
        foreach (var key in PageButtons)
        {
            var button = SingleComposer?.GetToggleButton(key);
            if (button?.IsPositionInside(args.X, args.Y) != true) continue;
            pressedPage = button;
            button.OnMouseDownOnElement(api, args);
            args.Handled = true;
            return;
        }
        base.OnMouseDown(args);
    }

    public override void OnMouseUp(MouseEvent args)
    {
        if (pressedPage is { } button)
        {
            pressedPage = null;
            button.OnMouseUp(api, args);
            args.Handled = true;
            return;
        }
        base.OnMouseUp(args);
    }

    private static void AddHoverLabel(GuiComposer composer, string key, ElementBounds bounds)
    {
        composer.AddStaticText(T(key), CairoFont.WhiteSmallText(), bounds, key: "label-" + key)
            .AddHoverText(T(key + "-hint"), CairoFont.WhiteDetailText(), 320, bounds.FlatCopy(), "hint-" + key);
    }

    private static void AddSwitch(GuiComposer composer, string key, int y, bool value, Action<bool> change)
    {
        AddHoverLabel(composer, key, ElementBounds.Fixed(0, ContentY(y+3), Width-40, 28));
        composer.AddSwitch(change, ElementBounds.Fixed(Width-32, ContentY(y), 30, 30), key);
        composer.GetSwitch(key).SetValue(value);
    }

    private static void AddSlider(GuiComposer composer, string key, string label, int y, int value, int min, int max,
        Action<int> change, bool blocks = true)
    {
        AddHoverLabel(composer, label, ElementBounds.Fixed(0, ContentY(y), Width, 24));
        composer.AddSlider(v => { value = v; change(v); return true; }, ElementBounds.Fixed(0, ContentY(y+28), Width, 22), key);
        var slider = composer.GetSlider(key);
        slider.ShowTextWhenResting = false;
        // A command or hand-edited JSON can specify a distance between chunk boundaries.
        int step = blocks && value % 32 == 0 ? 32 : 1;
        composer.OnComposed += () => slider.SetValues(value, min, max, step, blocks ? T("blocks") : "");
    }

    private static void AddTextures(GuiComposer composer, TextureOptimizationSettings textures)
    {
        AddSwitch(composer, "texture-enabled", 70, textures.Enabled, v => textures.Enabled = v);
        AddSwitch(composer, "texture-cache", 105, textures.CacheProcessedTextures, v => textures.CacheProcessedTextures = v);
        AddResolution(composer, "texture-max", 141, [0,..Resolutions], textures.MaxTextureResolution, max =>
        {
            textures.MaxTextureResolution = max;
            int limit=max==0 ? Resolutions[^1] : max;
            int chosenMinimum=Math.Min(textures.MinTextureResolution,limit);
            int[] sizes = Resolutions.Where(v => v <= limit).ToArray();
            var minimum = composer.GetDropDown("texture-min");
            minimum.SetSelectedIndex(0);
            minimum.SetList(sizes.Select(v => v.ToString()).ToArray(), sizes.Select(SizeLabel).ToArray());
            minimum.SetSelectedIndex(Array.IndexOf(sizes, chosenMinimum));
            textures.MinTextureResolution=chosenMinimum;
        });
        AddResolution(composer, "texture-min", 176, Resolutions.Where(v => textures.MaxTextureResolution==0 || v <= textures.MaxTextureResolution).ToArray(),
            textures.MinTextureResolution, min => textures.MinTextureResolution = min);
        AddSwitch(composer, "texture-distance", 212, textures.DistanceBasedScaling, v => textures.DistanceBasedScaling = v);
        AddSwitch(composer, "texture-mipmaps", 247, textures.GenerateMipmaps, v => textures.GenerateMipmaps = v);
        AddNote(composer, T("texture-hint"), 287);
    }

    private static string SizeLabel(int size) => size==0 ? T("texture-native") : $"{size} × {size}";

    private static void AddResolution(GuiComposer composer, string key, int y, int[] sizes, int value, Action<int> change)
    {
        AddHoverLabel(composer, key, ElementBounds.Fixed(0, ContentY(y+3), Width-120, 28));
        composer.AddDropDown(sizes.Select(v => v.ToString()).ToArray(), sizes.Select(SizeLabel).ToArray(),
            Array.IndexOf(sizes, value), (v, _) => change(int.Parse(v)), ElementBounds.Fixed(Width-115, ContentY(y), 115, 28), key);
    }

    private void AddServer(GuiComposer composer)
    {
        if (server == null || serverDraft == null)
        {
            AddNote(composer, T(serverStatus), 78, "server-status");
            return;
        }
        var config = serverDraft;
        if (server.CanEdit)
        {
            AddSwitch(composer, "server-assist", 72, config.EnableWorldgenAssistance, v => config.EnableWorldgenAssistance = v);
            AddSwitch(composer, "server-generate", 109, config.GenerateMissingColumns, v => config.GenerateMissingColumns = v);
            AddSlider(composer, "server-radius", "server-radius", 154, config.MaxDistanceBlocks, 256, TerraVistaConfig.MaxRadius, v => config.MaxDistanceBlocks = v);
            AddSlider(composer, "server-columns", "server-columns", 217, config.ConcurrentColumns, 1, 6, v => config.ConcurrentColumns = v, false);
        }
        else
        {
            AddValue("server-assist", 72, T(config.EnableWorldgenAssistance ? "enabled" : "disabled"));
            AddValue("server-generate", 109, T(config.GenerateMissingColumns ? "enabled" : "disabled"));
            AddValue("server-radius", 146, config.MaxDistanceBlocks + T("blocks"));
            AddValue("server-columns", 183, config.ConcurrentColumns.ToString());
            AddNote(composer, T("server-readonly"), 228, "server-access");
        }
        AddNote(composer, T(server.RestartPending ? "server-pending" : "server-restart"), 281, "server-status");

        void AddValue(string key, int y, string value)
        {
            var font = CairoFont.WhiteSmallText();
            AddHoverLabel(composer, key, ElementBounds.Fixed(0, ContentY(y), Width-115, 27));
            composer.AddStaticText(value, font, ElementBounds.Fixed(Width-115, ContentY(y), 115, 27), key: key + "-value");
        }
    }

    private static void AddNote(GuiComposer composer, string text, int y, string? key = null) =>
        composer.AddStaticText(text, CairoFont.WhiteDetailText(), ElementBounds.Fixed(0, ContentY(y), Width, 45), key: key);

    private static int ContentY(int y) => y - ContentTopInset;
}
