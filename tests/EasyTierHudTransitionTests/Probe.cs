using Godot;
using MegaCrit.Sts2.Core.Nodes;
using System.Reflection;
using System.Runtime.Loader;

public partial class Probe : Node
{
    private const BindingFlags F = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static string Env(string key) => System.Environment.GetEnvironmentVariable(key)!;
    private static void Check(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        GD.Print("PASS ", label);
    }

    private async Task Frames(int count = 4)
    {
        for (int i = 0; i < count; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task<Image> Screen()
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        return GetViewport().GetTexture().GetImage();
    }

    private static bool HasLitPixels(Image frame, Rect2 box)
    {
        for (int y = (int)box.Position.Y + 4; y < box.End.Y - 4; y++)
        for (int x = (int)box.Position.X + 4; x < box.End.X - 4; x++)
        {
            Color pixel = frame.GetPixel(x, y);
            if (pixel.R + pixel.G + pixel.B > 0.20f) return true;
        }
        return false;
    }

    public override async void _Ready()
    {
        NGame? game = null;
        try
        {
            await Frames(2);
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_GAME_PCK"), false), "stock game assets mounted");
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_MOD_PCK"), false), "mod assets mounted");
            var ctx = AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly)!;
            ctx.Resolving += (c, name) =>
            {
                string dll = Path.Combine(Env("QUALITY_GAME"), name.Name + ".dll");
                return File.Exists(dll) ? c.LoadFromAssemblyPath(dll) : null;
            };
            var mod = ctx.LoadFromAssemblyPath(Env("QUALITY_MOD"));
            Type T(string name) => mod.GetType("Sts2LanConnect.Scripts." + name, true)!;
            object New(string name, params object?[] args) => args.Length == 0 ? Activator.CreateInstance(T(name), true)!
                : Activator.CreateInstance(T(name), F, null, args, null)!;
            V Local<V>(object obj, string name) => (V)obj.GetType().GetField(name, F)!.GetValue(obj)!;
            void Set(object obj, string field, object value) => obj.GetType().GetField(field, F)!.SetValue(obj, value);
            object? Invoke(object obj, string method, params object?[] args) => obj.GetType().GetMethods(F)
                .Single(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(obj, args);
            object? Static(string t, string method, params object?[] args) => T(t).GetMethods(F)
                .Single(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(null, args);
            bool fixedVersion = T("EasyTierNetworkHud").GetMethod("NativeTransitionBlocksHud", F) is not null;

            // Mirror the transition and roster's canvas ordering in res://scenes/game.tscn.
            var fakeRoster = new ColorRect
            {
                Color = Colors.White, Position = new Vector2(25, 220), Size = new Vector2(130, 20),
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            AddChild(fakeRoster);
            var transition = new NTransition { Color = Colors.Transparent, MouseFilter = Control.MouseFilterEnum.Ignore };
            transition.AddChild(new TextureRect { Name = "GradientTransition" });
            transition.AddChild(new ColorRect { Name = "SimpleTransition", Color = Colors.Transparent });
            AddChild(transition);
            transition.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            // Do not start the game or connect a real Steam account. Only the
            // exact native phase flags and scene hierarchy are driven here.
            game = new NGame(); typeof(NGame).GetProperty("Transition", F)!.SetValue(game, transition);
            typeof(NGame).GetProperty("Instance", F)!.SetValue(null, game);

            var hud = (CanvasLayer)New("EasyTierNetworkHud");
            AddChild(hud);
            hud.SetProcess(false);
            var endpoint = New("EasyTierHudEndpoint", "fixture", "fixture", 0UL, 4, false, true);
            Set(hud, "_source", endpoint); Set(hud, "_untilState", 720d);
            var root = Local<Control>(hud, "_root");
            var button = Local<Button>(hud, "_toggle");
            button.Text = "最高 42.0 ms  ·  F9";
            root.Show();
            Invoke(hud, "Toggle");
            Invoke(hud, "SetView", 1);
            var placement = new Vector2(290, 35);
            Set(hud, "_dockPlacement", placement);
            Set(hud, "_paintAfter", -1d);
            Invoke(hud, "Layout");
            var poll = Local<object>(hud, "_poll");
            Check((bool)Invoke(poll, "TryTake", true, false)!, "periodic snapshot slot reserved so the scene cannot spawn a snapshot");
            await Frames();
            var buttonBox = button.GetGlobalRect();
            Check(root.IsVisibleInTree() && HasLitPixels(await Screen(), buttonBox), "F9 and its numeric button actually render before loading");

            transition.Color = Colors.Black;
            typeof(NTransition).GetProperty("InTransition", F)!.SetValue(transition, true);
            transition.MouseFilter = Control.MouseFilterEnum.Stop;
            hud._Process(0d);
            await Frames();
            using (var black = await Screen())
            {
                Check(!HasLitPixels(black, fakeRoster.GetGlobalRect()), "stock transition already covers game-canvas roster content");
                if (!fixedVersion)
                {
                    Check(root.IsVisibleInTree() && HasLitPixels(black, buttonBox),
                        "TEST1 BASELINE REPRO: layer-45 F9 paints above the fully black loading mask");
                    GetTree().Quit(0);
                    return;
                }
                Check(!root.IsVisibleInTree() && !HasLitPixels(black, buttonBox),
                    "F9 root hidden and no button pixels remain on the black screen");
            }

            hud._UnhandledKeyInput(new InputEventKey { Keycode = Key.F9, Pressed = true });
            Check(Local<bool>(hud, "_open"), "F9 key cannot toggle hidden HUD during loading");
            float remaining = (float)(double)Local<double>(poll, "_remaining");
            hud._Process(4d);
            Check(Local<Task?>(hud, "_job") is null && remaining > 0, "hidden F9 does not submit a new snapshot query when its slot opens");
            // Reserve the now-ready snapshot slot to keep the restoration side of
            // the test network-free too.
            Check((bool)Invoke(poll, "TryTake", true, false)!, "snapshot slot becomes ready during hidden phase");
            var quickRoom = New("EasyTierRoom", "sts2-"+new string('a',24), new string('b',48));
            Static("LanQuickReloadProgress", "BeginHost", quickRoom);
            Static("LanQuickReloadProgress", "Tick");
            var quickPanel = (Control)T("LanQuickReloadProgress").GetField("_panel", F)!.GetValue(null)!;
            Check(quickPanel.IsVisibleInTree() && !root.IsVisibleInTree(),
                "intentional Quick SL progress remains visible while persistent F9 is hidden");
            T("LanQuickReloadProgress").GetField("_operation", F)!.SetValue(null, null);
            Static("LanQuickReloadProgress", "Tick");

            var stages = T("EasyTierConnectProgress").GetNestedType("Stage", F)!;
            using var progress = (IDisposable)Static("EasyTierConnectProgress", "Begin", false, Enum.Parse(stages, "GuestVersion"), null)!;
            Static("EasyTierConnectProgress", "Tick");
            var joinPanel = (Control)T("EasyTierConnectProgress").GetField("_panel", F)!.GetValue(null)!;
            Check(joinPanel.IsVisibleInTree() && !root.IsVisibleInTree(),
                "intentional join progress remains visible under the same gate");
            progress.Dispose();
            Static("EasyTierConnectProgress", "Tick");

            typeof(NTransition).GetProperty("InTransition", F)!.SetValue(transition, false); // Native fade-in releases this before the input blocker.
            transition.Color = new Color(0, 0, 0, .20f);
            hud._Process(0d);
            Check(!root.IsVisibleInTree(), "end of fade still hides F9 while stock transition blocks input");
            transition.Color = Colors.Transparent;
            transition.MouseFilter = Control.MouseFilterEnum.Ignore;
            hud._Process(0d);
            await Frames();
            Check(root.IsVisibleInTree() && Local<bool>(hud, "_open") && Local<int>(hud, "_tab") == 1 &&
                Local<Vector2?>(hud, "_dockPlacement") == placement && button.Text.StartsWith("最高 42.0 ms"),
                "after fade, same panel, tab, position and displayed metric return");
            Check(HasLitPixels(await Screen(), button.GetGlobalRect()), "restored network button renders again");
            hud._UnhandledKeyInput(new InputEventKey { Keycode = Key.F9, Pressed = true });
            Check(!Local<bool>(hud, "_open"), "F9 key resumes normal control after transition");
            hud._UnhandledKeyInput(new InputEventKey { Keycode = Key.F9, Pressed = true });
            await Frames();
            var panel = Local<Control>(hud, "_panel");
            var close = panel.FindChild("EasyTierNetworkClose", recursive: true, owned: false) as Button;
            Check(close is not null && close.IsVisibleInTree() && close.GetGlobalRect().End.X <= panel.GetGlobalRect().End.X,
                "explicit mouse close lives inside the panel header");
            var nativeMark = close!.GetNodeOrNull<TextureRect>("NativeCloseMark");
            Check(close.Size.X >= 48 && close.Size.Y >= 40 && close.Text == "" &&
                nativeMark?.Texture?.ResourcePath.EndsWith("/back_button_x.tres") == true,
                "large hit area uses the actual native close mark without a separate tile");
            using (var shot = await Screen())
            {
                Check(HasLitPixels(shot, close.GetGlobalRect()), "native close visually renders");
                if (System.Environment.GetEnvironmentVariable("QUALITY_PANEL_SCREEN") is { } preview)
                    Check(shot.SavePng(preview) == Error.Ok, "network panel preview saved");
            }
            // Click through Godot's GUI hit testing, not an artificial Pressed() call.
            var at = close!.GetGlobalRect().GetCenter();
            GetViewport().WarpMouse(at);
            Input.ParseInputEvent(new InputEventMouseMotion { Position=at, GlobalPosition=at });
            await Frames(2);
            foreach (bool pressed in new[] { true, false })
            {
                Input.ParseInputEvent(new InputEventMouseButton { Position=at, GlobalPosition=at, ButtonIndex=MouseButton.Left,
                    ButtonMask=pressed ? MouseButtonMask.Left : 0, Pressed=pressed });
                await Frames(2);
            }
            await Frames();
            Check(!Local<bool>(hud, "_open") && !panel.IsVisibleInTree() && button.IsVisibleInTree(),
                "close collapses the panel but keeps the F9 launcher");
            hud._UnhandledKeyInput(new InputEventKey { Keycode = Key.F9, Pressed = true });
            Check(Local<bool>(hud, "_open") && Local<int>(hud, "_tab") == 1 &&
                Local<Vector2?>(hud, "_dockPlacement") == placement, "opening again preserves the tab and position");
            Invoke(hud, "SetView", 2);
            Set(hud, "_wantsMini", true); Set(hud, "_miniBlend", 1f);
            Invoke(hud, "UpdateCompactPresentation", 0d);
            var miniClose = Local<Button>(hud, "_closeMini");
            Check(miniClose.IsVisibleInTree() && !panel.IsVisibleInTree(), "compact mode also exposes a close button");
            Check(miniClose.Size.X >= 48 && miniClose.GetNode<TextureRect>("NativeCloseMark").Texture == nativeMark!.Texture,
                "compact close uses the same native close mark");
            miniClose.EmitSignal(BaseButton.SignalName.Pressed);
            Check(!Local<bool>(hud, "_open") && !miniClose.IsVisibleInTree(), "compact close really closes instead of reopening");
            typeof(NTransition).GetProperty("InTransition", F)!.SetValue(transition, true);
            transition.Visible = false; // Native instant mode may skip drawing a mask.
            hud._Process(0d);
            Check(!root.IsVisibleInTree(), "native loading flag also hides dock in instant mode");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PushError(error.ToString());
            GetTree().Quit(1);
        }
        finally
        {
            typeof(NGame).GetProperty("Instance", F)!.SetValue(null, null);
            game?.Free();
        }
    }
}
