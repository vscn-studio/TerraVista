using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Run only in a dedicated singleplayer profile with the indicated settings fixture.
public sealed class SettingsProbe : ModSystem
{
    private ICoreClientAPI api = null!;
    private ClientMain game = null!;
    private string mode = "";
    private string? screenshot;
    private GuiComposer Window => api.Gui.OpenedGuis.Single(d => d.GetType().FullName == "TerraVista.TerraVistaSettingsDialog").SingleComposer;
    private static string Config(string file) => Path.Combine(GamePaths.ModConfig, file + ".json");
    private static JsonNode Json(string file) => JsonNode.Parse(File.ReadAllText(Config(file)))!;
    private static object? Field(object obj, string name) => obj.GetType().GetField(name,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(obj);
    private static void Check(bool value, string description)
    {
        if (!value) throw new InvalidDataException(description);
    }

    public override void StartClientSide(ICoreClientAPI client)
    {
        mode = Environment.GetEnvironmentVariable("TERRAVISTA_SETTINGS_TEST") ?? "";
        if (mode is not ("hud" or "palette" or "admin" or "readonly" or "unavailable" or "preload" or "preload-readonly" or "preload-disabled" or "preload-legacy")) return;
        api = client;
        game = (ClientMain)api.World;
        bool testPreload = mode.StartsWith("preload", StringComparison.Ordinal);
        var steps = (mode switch {
            "hud" => ExerciseHud(),
            "palette" => ExercisePalette(),
            _ when testPreload => ExercisePreload(),
            _ => Exercise()
        }).GetEnumerator();
        var elapsed = Stopwatch.StartNew();
        bool done = false;
        api.Event.RegisterRenderer(new DummyRenderer { RenderOrder = 2.04, RenderRange = 100000, action = _ =>
        {
            if (done || api.World.Player?.Entity == null) return;
            var creation = api.Gui.OpenedGuis.FirstOrDefault(d => d.GetType().Name == "GuiDialogCreateCharacter");
            if (creation != null) creation.GetType().GetMethod("OnConfirm", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(creation, null);
            else if (game.IsPaused && game.BlocksReceivedAndLoaded) api.PauseGame(false);
            if (screenshot == null) return;
            using var bmp = api.Render.GrabScreenshot(api.Render.FrameWidth, api.Render.FrameHeight, false, true);
            bmp.Save(Path.Combine(GamePaths.DataPath, screenshot + ".png"));
            screenshot = null;
        }}, EnumRenderStage.Done, "settings-test");
        api.Event.RegisterGameTickListener(_ =>
        {
            if (done || !game.BlocksReceivedAndLoaded || game.IsPaused || api.World.Player?.Entity == null) return;
            string result;
            try
            {
                if (elapsed.Elapsed.TotalMinutes > 2) throw new TimeoutException("Settings probe timed out.");
                if (steps.MoveNext()) return;
                result = "PASS " + mode;
            }
            catch (Exception e) { result = "FAIL " + e; }
            done = true;
            steps.Dispose();
            string file = testPreload || mode is "hud" or "palette" ? "result.txt" : "settings-result.txt";
            OverviewProbe.ExitAfterSave(game, () => File.WriteAllText(Path.Combine(GamePaths.DataPath, file), result));
        }, 150);
    }

    private GuiDialog SettingsDialog => (GuiDialog)Field(api.ModLoader.Systems.Single(s =>
        s.GetType().FullName == "TerraVista.TerraVistaSystem"), "settingsDialog")!;
    private void OpenSettings()
    {
        if (!SettingsDialog.IsOpened()) SettingsDialog.TryOpen();
    }
    private void CloseSettings() { if (SettingsDialog.IsOpened()) SettingsDialog.TryClose(); }
    private void Press(string key, GlKeys button = GlKeys.Enter)
    {
        var element = Window.GetElement(key);
        element.OnFocusGained();
        element.OnKeyDown(api, new KeyEvent { KeyCode = (int)button });
    }
    private void Click(string key)
    {
        var bounds = Window.GetElement(key).Bounds;
        int x = (int)(bounds.renderX + bounds.OuterWidth / 2);
        int y = (int)(bounds.renderY + bounds.OuterHeight / 2);
        SettingsDialog.OnMouseDown(new MouseEvent(x, y, EnumMouseButton.Left, 0));
        SettingsDialog.OnMouseUp(new MouseEvent(x, y, EnumMouseButton.Left, 0));
    }
    private void Tab(int index) => Click(index switch { 0 => "tab-terrain-button", 1 => "tab-textures-button", _ => "tab-server-button" });
    private string Message(string key) => Window.GetStaticText(key).GetText();
    private void Log(string value) => File.AppendAllText(Path.Combine(GamePaths.DataPath, "settings-test.txt"), value + Environment.NewLine);

    private IEnumerable<int> ExerciseHud()
    {
        void ToggleV(bool control)
        {
            if (control) game.OnKeyDown(new KeyEvent { KeyCode = (int)GlKeys.ControlLeft, CtrlPressed = true });
            game.OnKeyDown(new KeyEvent { KeyCode = (int)GlKeys.V, CtrlPressed = control });
            game.OnKeyUp(new KeyEvent { KeyCode = (int)GlKeys.V, CtrlPressed = control });
            if (control) game.OnKeyUp(new KeyEvent { KeyCode = (int)GlKeys.ControlLeft });
        }
        GuiDialog? Hud() => api.Gui.OpenedGuis.FirstOrDefault(d => d.GetType().Name == "HorizonDiagnosticsDialog");
        while (game.DialogsOpened != 0 || !api.Input.MouseGrabbed) yield return 0;
        ToggleV(true);
        yield return 0;
        var hud = Hud();
        Check(hud?.IsOpened() == true && !SettingsDialog.IsOpened(), "Ctrl+V failed to open only diagnostics");
        Check(game.DialogsOpened == 0 && api.Input.MouseGrabbed && !hud!.Focusable &&
            !hud.ShouldReceiveKeyboardEvents() && !hud.ShouldReceiveMouseEvents(), "HUD took input focus or released the mouse");
        var bounds = hud!.SingleComposer.GetDynamicText("terravista-debug-text").Bounds;
        Check(bounds.renderX >= 0 && bounds.renderY >= 0 && bounds.renderX + bounds.OuterWidth <= api.Render.FrameWidth + 1 &&
            bounds.renderY + bounds.OuterHeight <= api.Render.FrameHeight + 1, "HUD extends beyond the viewport");
        game.OnKeyDown(new KeyEvent { KeyCode = (int)GlKeys.W });
        yield return 0;
        bool forward = api.World.Player.Entity.Controls.Forward;
        game.OnKeyUp(new KeyEvent { KeyCode = (int)GlKeys.W });
        Check(forward, "Movement was blocked while viewing diagnostics");
        ToggleV(true);
        yield return 0;
        Check(Hud()?.IsOpened() != true && game.DialogsOpened == 0 && api.Input.MouseGrabbed, "Ctrl+V failed to dismiss diagnostics cleanly");
        ToggleV(false);
        yield return 0;
        Check(SettingsDialog.IsOpened(), "Unmodified V failed to open settings");
        CloseSettings();
    }

    private IEnumerable<int> ExercisePalette()
    {
        var system = api.ModLoader.Systems.Single(s => s.GetType().FullName == "TerraVista.TerraVistaSystem");
        var client = Field(system, "horizon")!;
        object? renderer;
        while ((renderer = Field(client, "renderer")) == null) yield return 0;
        foreach (int wait in SpritePaletteCheck.Run(api, Field(renderer, "materials")!)) yield return wait;
    }

    private IEnumerable<int> ExercisePreload()
    {
        OpenSettings(); Tab(2);
        while (Message("server-status") == Lang.Get("terravista:server-loading")) yield return 0;
        if (mode == "preload-legacy")
        {
            Check(Window.GetElement("server-radius") != null && Window.GetElement("preload-start") == null &&
                Message("preload-unavailable") == Lang.Get("terravista:preload-unsupported"), "Legacy settings server lost its config or exposed an unsupported control");
            CloseSettings();
            yield break;
        }
        Check(Window.GetElement("preload-bar") != null, "Missing progress bar");
        var initial = File.ReadAllText(Config("terravista-server"));
        var blocks = api.World.BlockAccessor;
        long full = (long)(blocks.MapSizeX / 32) * (blocks.MapSizeZ / 32);
        string Counts() => Window.GetDynamicText("preload-counts").GetText();
        float Percent() => Window.GetStatbar("preload-bar").GetValue();
        bool Enabled(string key) => Window.GetButton(key).Enabled;
        void Radius(string value) => Window.GetNumberInput("preload-area-input").SetValue(value);
        if (mode is "preload-readonly" or "preload-disabled")
        {
            bool readOnly = mode == "preload-readonly";
            Check(!Enabled("preload-start") && !Enabled("preload-pause"), "Unavailable actions must be disabled");
            if (readOnly) Check(!Window.GetNumberInput("preload-area-input").Enabled && Window.GetElement("server-access") != null, "Read-only access");
            else Check(Window.GetDynamicText("preload-state").GetText() == Lang.Get("terravista:preload-disabled"), "Server did not show the active generation policy");
            // Exercise the server's permission/config check even when the UI blocks the action.
            var system = api.ModLoader.Systems.Single(s => s.GetType().FullName == "TerraVista.TerraVistaSystem");
            var horizon = Field(system, "horizon")!;
            var send = horizon.GetType().GetMethod("RequestServerSettings")!;
            var type = send.GetParameters()[0].ParameterType;
            var request = Activator.CreateInstance(type, nonPublic: true)!;
            type.GetProperty("Id")!.SetValue(request, Field(SettingsDialog,"requestId"));
            var action = type.GetProperty("PreloadAction")!;
            action.SetValue(request, Enum.Parse(action.PropertyType, "Start"));
            Check((bool)send.Invoke(horizon, [request])!, "Settings channel disconnected");
            while (true)
            {
                var reply = Field(SettingsDialog, "server")!;
                var live = reply.GetType().GetProperty("Preload")!.GetValue(reply)!;
                if (live.GetType().GetProperty("Error")!.GetValue(live) is string error)
                {
                    Check(error == (readOnly ? "preload-denied" : "preload-disabled") &&
                        live.GetType().GetProperty("State")!.GetValue(live)!.ToString() == "Idle", "Server accepted a prohibited start");
                    break;
                }
                yield return 0;
            }
            CloseSettings();
            yield break;
        }
        Check(Enabled("preload-start") && !Enabled("preload-pause") && Percent() == 0 &&
            Counts() == Lang.Get("terravista:preload-map-columns", full), "Idle map count and controls");
        var bar = Window.GetStatbar("preload-bar").Bounds;
        foreach (string key in new[] {"preload-start","preload-pause"})
        {
            var button = Window.GetButton(key).Bounds;
            Check(button.renderX + button.OuterWidth <= bar.renderX, "The action buttons must be left of the bar");
        }
        Radius("-1"); Check(!Enabled("preload-start"), "Invalid radius enabled Start");
        Radius("192");
        Press("server-columns", GlKeys.Right);
        int draft = Window.GetSlider("server-columns").GetValue();
        var composer = Window;
        Click("preload-start");
        while (!Enabled("preload-pause") || Percent() == 0) yield return 0;
        Check(ReferenceEquals(Window, composer) && Window.GetSlider("server-columns").GetValue() == draft &&
            !Window.GetNumberInput("preload-area-input").Enabled && !Enabled("preload-start"), "Polling replaced the draft or running controls");
        Log("Running " + Counts());
        screenshot = "settings-preload-running";
        while (screenshot != null) yield return 0;
        Click("preload-pause");
        while (!Enabled("preload-start")) yield return 0;
        float paused = Percent();
        Check(!Enabled("preload-pause") && paused is > 0 and < 100, "Pause did not preserve partial progress");
        Log("Paused " + Counts());
        Tab(0); Tab(2);
        Check(Window.GetNumberInput("preload-area-input").GetText() == "192" && Window.GetSlider("server-columns").GetValue() == draft,
            "Scope or draft lost after switching pages");
        Click("preload-start");
        while (!Enabled("preload-pause") || Percent() <= paused) yield return 0;
        api.SendChatMessage("/terravista preload stop");
        while (!Enabled("preload-start")) yield return 0;
        Log("Resumed in the window and paused via chat " + Counts());
        api.SendChatMessage("/terravista preload start 32");
        while (Percent() != 100) yield return 0;
        Check(Counts() == Lang.Get("terravista:preload-counts",9,9,0) &&
            Window.GetNumberInput("preload-area-input").GetText() == "32" && !Enabled("preload-start"), "Chat job and UI completion disagree");
        CloseSettings(); OpenSettings(); Tab(2);
        while (Window.GetElement("preload-bar") == null) yield return 0;
        Check(Percent() == 100 && initial == File.ReadAllText(Config("terravista-server")), "Reopening lost progress or wrote the settings draft");
        Radius("0"); Click("preload-start");
        while (!Enabled("preload-pause")) yield return 0;
        CloseSettings();
        for (int i=0;i<12;i++) yield return 0;
        OpenSettings(); Tab(2);
        while (Window.GetElement("preload-bar") == null || !Enabled("preload-pause") || Percent() <= 0) yield return 0;
        Click("preload-pause");
        while (!Enabled("preload-start")) yield return 0;
        var snapshot = Field(SettingsDialog, "server")!;
        var progress = snapshot.GetType().GetProperty("Preload")!.GetValue(snapshot)!;
        Check((long)progress.GetType().GetProperty("Total")!.GetValue(progress)! == full, "Zero radius did not select the whole world");
        Log("Full map, progress retained while closed " + Counts());
        CloseSettings();
    }

    private IEnumerable<int> Exercise()
    {
        OpenSettings();
        screenshot = "settings-terrain";
        while (screenshot != null) yield return 0;
        if (mode != "admin")
        {
            Tab(2);
            while (Message("server-status") == Lang.Get("terravista:server-loading")) yield return 0;
            if (mode == "readonly")
            {
                Check(Message("server-access") == Lang.Get("terravista:server-readonly"), "Read-only notice");
                Check(Message("server-radius-value").StartsWith("1024") && Message("server-columns-value") == "3", "Saved server values after restart");
                Check(Message("server-assist-value") == Lang.Get("terravista:enabled") && Message("server-generate-value") == Lang.Get("terravista:enabled"), "Server switches after restart");
                Check(Message("server-status") == Lang.Get("terravista:server-restart"), "Saved settings active after restart");
            }
            else Check(Message("server-status") == Lang.Get("terravista:server-unavailable"), "Absent settings channel");
            Check(Window.GetElement("server-assist") == null, "Inaccessible server switch");
            string before = File.Exists(Config("terravista-server")) ? File.ReadAllText(Config("terravista-server")) : "";
            Tab(0); Press("assist"); Press("apply");
            Check((bool)Json("terravista")["UseServerAssistance"]!, "Client settings on a restricted server");
            Check(before == (File.Exists(Config("terravista-server")) ? File.ReadAllText(Config("terravista-server")) : ""), "Client wrote to server file");
            yield break;
        }

        Tab(2); CloseSettings(); OpenSettings();
        for (int i = 0; i < 4; i++) yield return 0;
        Tab(2);
        Check(Message("server-status") == Lang.Get("terravista:server-loading"), "A closed session supplied the reopened server page");
        Tab(0);
        string initial = File.ReadAllText(Config("terravista")), initialServer = File.ReadAllText(Config("terravista-server"));
        Check(Window.GetSlider("distance").GetValue() == 511 && Window.GetSlider("preload").GetValue() == 127, "Legacy distances");
        Check(Window.GetToggleButton("tab-terrain-button").On && !Window.GetToggleButton("tab-textures-button").On &&
            !Window.GetToggleButton("tab-server-button").On, "Title-bar page selection");
        Check(Window.GetElement("hint-radius") is GuiElementHoverText && !Window.GetSlider("distance").ShowTextWhenResting,
            "Setting tooltips and hidden slider values");
        Check(Window.GetSwitch("full-world").On == false, "Full-world loading default");
        Press("distance", GlKeys.Right);
        Tab(1);
        Check(Window.GetToggleButton("tab-textures-button").On && Window.GetElement("hint-texture-max") is GuiElementHoverText,
            "Texture title button and setting tooltip");
        Check(Window.GetSwitch("texture-enabled").On && Window.GetSwitch("texture-cache").On &&
            Window.GetDropDown("texture-max").SelectedValue == "0" && Window.GetDropDown("texture-min").SelectedValue=="1",
            "Missing settings did not select 1x1 through native");
        screenshot="settings-native";
        while (screenshot!=null) yield return 0;
        Press("texture-enabled"); Press("texture-cache"); Press("texture-distance"); Press("texture-mipmaps");
        Press("texture-min", GlKeys.End); Press("texture-max", GlKeys.Down);
        Check(Window.GetDropDown("texture-min").SelectedValue == "1", "Minimum follows maximum");
        Tab(2); Tab(0);
        Check(Window.GetSlider("distance").GetValue() == 512, "Terrain draft");
        Tab(1);
        Check(!Window.GetSwitch("texture-enabled").On && !Window.GetSwitch("texture-cache").On &&
            Window.GetDropDown("texture-max").SelectedValue == "1", "Texture draft");
        Tab(2);
        while (Window.GetElement("server-radius") == null) yield return 0;
        Check(!Window.GetSwitch("server-assist").On && !Window.GetSwitch("server-generate").On &&
            Window.GetSlider("server-radius").GetValue() == 1023, "Server read with assistance off");
        Press("server-assist"); Press("server-radius", GlKeys.Right); Press("cancel");
        Check(initial == File.ReadAllText(Config("terravista")) && initialServer == File.ReadAllText(Config("terravista-server")), "Cancel wrote settings");
        Log("Cross-tab drafts, legacy values, disabled assistance and Cancel passed.");

        OpenSettings(); Press("distance", GlKeys.Right); Press("preload", GlKeys.Right); Press("full-world"); Tab(1);
        for (int i=0;i<5;i++) Press("texture-max", GlKeys.Down);
        Press("texture-min", GlKeys.Down);
        Press("texture-distance"); Press("texture-mipmaps");
        screenshot = "settings-textures";
        while (screenshot != null) yield return 0;
        Tab(2);
        while (Window.GetElement("server-radius") == null) yield return 0;
        Press("server-assist"); Press("server-generate"); Press("server-radius", GlKeys.Right); Press("server-columns", GlKeys.Right);
        screenshot = "settings-server";
        while (screenshot != null) yield return 0;
        var system = api.ModLoader.Systems.Single(s => s.GetType().FullName == "TerraVista.TerraVistaSystem");
        var horizon = Field(system, "horizon")!;
        var stream = Field(horizon, "stream")!;
        var renderer = Field(horizon, "renderer")!;
        string Stats() => (string)horizon.GetType().GetMethod("Statistics")!.Invoke(horizon, null)!;
        Press("apply");
        var client = Json("terravista");
        var texture = client["TextureOptimization"]!;
        Check((int)client["HorizonDistanceBlocks"]! == 512 && (int)client["PreloadDistanceBlocks"]! == 128 &&
            (bool)client["FullWorldLoad"]! &&
            (bool)texture["Enabled"]! && (bool)texture["CacheProcessedTextures"]! && !(bool)texture["GenerateMipmaps"]! &&
            !(bool)texture["DistanceBasedScaling"]! && (int)texture["MaxTextureResolution"]! == 16 && (int)texture["MinTextureResolution"]! == 2, "Client JSON");
        while (!(bool)Json("terravista-server")["EnableWorldgenAssistance"]!) yield return 0;
        var server = Json("terravista-server");
        Check((bool)server["GenerateMissingColumns"]! && (int)server["MaxDistanceBlocks"]! == 1024 && (int)server["ConcurrentColumns"]! == 3, "Server JSON");
        OpenSettings(); Tab(2);
        while (Window.GetElement("server-radius") == null) yield return 0;
        Check(Message("server-status") == Lang.Get("terravista:server-pending") && Window.GetSlider("server-radius").GetValue() == 1024, "Server acknowledgement");
        Tab(1);
        Check(Window.GetDropDown("texture-max").SelectedValue == "16" && Window.GetDropDown("texture-min").SelectedValue == "2", "Reopened resolutions");
        Press("texture-cache"); CloseSettings();
        Check((bool)Json("terravista")["TextureOptimization"]!["CacheProcessedTextures"]!, "V saved an unapplied change");
        while (!Regex.IsMatch(Stats(), @"texture cache=[1-9][0-9]*/256 sprites")) yield return 0;
        Log(Stats());
        OpenSettings(); Tab(1); Press("texture-cache"); Press("apply");
        Check(Stats().Contains("texture cache=off") && !(bool)Json("terravista")["TextureOptimization"]!["CacheProcessedTextures"]!, "Disable a populated GPU cache");
        OpenSettings(); Tab(1); Press("texture-cache"); Press("apply");
        while (!Regex.IsMatch(Stats(), @"texture cache=[1-9][0-9]*/256 sprites")) yield return 0;
        Check(ReferenceEquals(stream, Field(horizon, "stream")) && ReferenceEquals(renderer, Field(horizon, "renderer")), "Replaced terrain worker or renderer");
        Log("Cache released and repopulated with the same terrain worker and renderer.");
        OpenSettings(); Tab(1); Press("texture-max",GlKeys.Home); Press("texture-max",GlKeys.Down); Press("apply");
        Check(Stats().Contains("material colours, 0 KiB allocated"),"Fixed 1x1 allocated a private atlas");
        foreach (int wait in SpritePaletteCheck.Run(api,Field(renderer,"materials")!)) yield return wait;
        Log("Foliage, ice, water and grass GPU palette levels matched the original atlas RGBA texels.");
        OpenSettings(); Tab(1); Press("texture-max",GlKeys.Home); Press("texture-distance"); Press("texture-mipmaps"); Press("apply");
        var adaptive=Json("terravista")["TextureOptimization"]!;
        Check((int)adaptive["MaxTextureResolution"]! == 0 && (int)adaptive["MinTextureResolution"]! == 1,
            "Restoring the native ceiling did not persist");
    }
}
