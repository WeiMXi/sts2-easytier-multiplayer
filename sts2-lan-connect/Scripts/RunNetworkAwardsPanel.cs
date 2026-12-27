using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Runs;
using Log = MegaCrit.Sts2.Core.Logging.Log;

namespace Sts2LanConnect.Scripts;

// Insert into the original scene's summary VBox, after its native children.
internal static class RunNetworkAwardsPanel
{
    private const string PanelName = "SpireLinkRunNetworkAwards";
    private const string NativeSummaryPath = "ScreenshakeContainer/CenterContainer/RunSummaryContainer/Container";

    private static readonly FieldInfo? NativeRunState = AccessTools.DeclaredField(typeof(NGameOverScreen), "_runState");

    private static bool _installed;

    internal static void Install()
    {
        if (_installed) return;
        try
        {
            var original = AccessTools.DeclaredMethod(typeof(NGameOverScreen), "OpenSummaryScreen");
            if (original is not null)
            {
                new Harmony("sts2_lan_connect.network_awards_ui").Patch(original,
                    postfix: new HarmonyMethod(typeof(RunNetworkAwardsPanel), nameof(SummaryOpened)));
                _installed = true;
            }
        }
        catch (Exception ex) { Log.Warn("SpireLink network awards view unavailable: " + ex.GetType().Name); }
    }

    private static void SummaryOpened(NGameOverScreen __instance) =>
        Callable.From(() => TryAppend(__instance, 0)).CallDeferred();

    private static void TryAppend(NGameOverScreen screen, int retries)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree() ||
                screen.GetNodeOrNull<VBoxContainer>(NativeSummaryPath) is not { } summary ||
                summary.GetNodeOrNull<Control>(PanelName) is not null) return;
            // The summary can outlive RunManager cleanup. Never substitute another run.
            if (NativeRunState?.GetValue(screen) is not RunState endedRun) return;
            var awards = RunNetworkAwards.SnapshotForLocalPlayer(endedRun);
            if (awards.Length == 0)
            {
                if (retries < 7)
                    screen.GetTree().CreateTimer(.35).Timeout += () => TryAppend(screen, retries + 1);
                return;
            }
            Append(summary, awards);
        }
        catch (Exception ex) { Log.Warn("SpireLink network awards rendering failed: " + ex.GetType().Name); }
    }

    internal static Control Append(VBoxContainer summary, IReadOnlyCollection<RunNetworkAwardResult> awards)
    {
        if (summary.GetNodeOrNull<Control>(PanelName) is { } existing) return existing;
        var section = new VBoxContainer { Name = PanelName, Theme = EasyTierOverlayStyle.Controls,
            MouseFilter = Control.MouseFilterEnum.Pass };
        section.AddThemeConstantOverride("separation", 6);

        var header = new HBoxContainer
        {
            Name = "NetworkAwardsHeader",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        header.AddThemeConstantOverride("separation", 10);
        header.AddChild(MakeCyberRule(new Color("#3bf0e480")));
        var title = new Label
        {
            Name = "NetworkAwardsTitle",
            Text = "◆ 四海联机 · 网络结算 ◆",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        title.AddThemeFontSizeOverride("font_size", 19);
        title.AddThemeColorOverride("font_color", new Color("#f3cf68"));
        title.AddThemeColorOverride("font_outline_color", new Color("#161114"));
        title.AddThemeConstantOverride("outline_size", 4);
        header.AddChild(title);
        header.AddChild(MakeCyberRule(new Color("#3bf0e480")));
        section.AddChild(header);

        var row = new HBoxContainer { Name = "NetworkAwardBadges", Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Pass };
        row.AddThemeConstantOverride("separation", 8);

        var hoverCard = new HoverCardHost(section);
        foreach (var award in awards.DistinctBy(x => x.Award).OrderBy(x => x.Award))
            row.AddChild(MakeBadge(award, hoverCard));
        section.AddChild(row);
        EasyTierOverlayFont.Apply(section);
        summary.AddChild(section);
        KeepClearOfActions(summary, section);
        return section;
    }

    private static Control MakeCyberRule(Color color)
    {
        var line = new ColorRect
        {
            Color = color,
            CustomMinimumSize = new Vector2(46, 2),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        return line;
    }

    private static void KeepClearOfActions(VBoxContainer summary, Control section)
    {
        // The game positions these buttons outside its summary VBox. Reserve
        // space for them when the awards make the summary taller.
        if (summary.GetParent()?.GetParent()?.GetParent()?.GetParent() is not Control screen ||
            screen.GetNodeOrNull<Control>("ScreenshakeContainer/Ui") is not { } ui) return;
        var buttons = new[] { "ContinueButton", "LeaderboardButton", "ViewRunButton", "MainMenuButton" }
            .Select(n => ui.GetNodeOrNull<Control>(n)).OfType<Control>().ToArray();
        if (buttons.Length == 0 || section.GetViewport() is not { } viewport) return;
        float centerLift = 0;
        var center = summary.GetParent()?.GetParent() as Control;
        var applied = new Dictionary<Control, float>();
        bool queued=false, active=true;
        void Queue()
        {
            if (!active || queued) return;
            queued = true;
            Callable.From(Apply).CallDeferred();
        }
        void Apply()
        {
            queued = false;
            if (!active || !GodotObject.IsInstanceValid(section) || !section.IsVisibleInTree() ||
                !GodotObject.IsInstanceValid(ui) || !GodotObject.IsInstanceValid(viewport)) return;
            var visible = buttons.Where(b=>GodotObject.IsInstanceValid(b) && b.IsVisibleInTree()).ToArray();
            if (visible.Length == 0) return;
            float scale = Math.Abs(ui.GetGlobalTransformWithCanvas().Y.Y);
            if (scale < .01f) return;
            float bottom = section.GetGlobalRect().End.Y;
            float earliest = visible.Min(b => b.GetGlobalRect().Position.Y - applied.GetValueOrDefault(b)*scale);
            float latest = visible.Max(b => b.GetGlobalRect().End.Y - applied.GetValueOrDefault(b)*scale);
            float needed = Math.Max(0,bottom + 14*scale - earliest);
            float room = Math.Max(0,viewport.GetVisibleRect().End.Y - 26*scale - latest);
            // An unusually short viewport can still need a small shift.
            if (needed - room > 1 && center is not null && GodotObject.IsInstanceValid(center))
            {
                float shift=(needed-room)/scale;
                center.OffsetTop -= shift; center.OffsetBottom -= shift;
                centerLift += shift;
            }
            float lift = Math.Min(needed,room) / scale;
            foreach (var button in visible)
            {
                float delta = lift - applied.GetValueOrDefault(button);
                if (Math.Abs(delta) <= .5f) continue;
                button.OffsetTop += delta;
                button.OffsetBottom += delta;
                applied[button] = lift;
            }
        }
        void Resized()
        {
            if (center is not null && GodotObject.IsInstanceValid(center))
            {
                center.OffsetTop += centerLift; center.OffsetBottom += centerLift;
                centerLift = 0;
            }
            Queue();
        }
        section.ItemRectChanged += Queue;
        viewport.SizeChanged += Resized;
        foreach (var button in buttons) button.VisibilityChanged += Queue;
        section.TreeExiting += () =>
        {
            active=false;
            if (center is not null && GodotObject.IsInstanceValid(center))
            {
                center.OffsetTop += centerLift; center.OffsetBottom += centerLift;
            }
            if (GodotObject.IsInstanceValid(viewport)) viewport.SizeChanged -= Resized;
            foreach (var button in buttons)
            {
                if (!GodotObject.IsInstanceValid(button)) continue;
                button.VisibilityChanged -= Queue;
                float lift=applied.GetValueOrDefault(button);
                button.OffsetTop-=lift; button.OffsetBottom-=lift;
            }
        };
        Queue();
    }

    private static Control MakeBadge(RunNetworkAwardResult award, HoverCardHost hoverCard)
    {
        Color accent = RunNetworkAwardCatalog.AccentColor(award.Award);
        var slot = new PanelContainer
        {
            Name = award.Award.ToString(),
            CustomMinimumSize = new Vector2(64, 64),
            PivotOffset = new Vector2(32, 32),
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        var idleStyle = MakeBadgeFrame(new Color("#121d2690"), new Color(accent.R, accent.G, accent.B, 0.30f), shadow: 2);
        var hoverStyle = MakeBadgeFrame(new Color("#182c38d8"), new Color(accent.R, accent.G, accent.B, 0.92f), shadow: 8, shadowColor: new Color(accent.R, accent.G, accent.B, 0.35f));
        slot.AddThemeStyleboxOverride("panel", idleStyle);

        var icon = new TextureRect
        {
            Name = "Icon",
            Texture = RunNetworkAwardIcons.Get(award.Award),
            CustomMinimumSize = new Vector2(56, 56),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        slot.AddChild(icon);

        slot.MouseEntered += () =>
        {
            slot.AddThemeStyleboxOverride("panel", hoverStyle);
            slot.Scale = new Vector2(1.12f, 1.12f);
            hoverCard.Show(slot, award);
        };
        slot.MouseExited += () =>
        {
            slot.AddThemeStyleboxOverride("panel", idleStyle);
            slot.Scale = Vector2.One;
            hoverCard.Hide(slot);
        };
        return slot;
    }

    private static StyleBoxFlat MakeBadgeFrame(Color fill, Color border, int shadow, Color? shadowColor = null) => new()
    {
        BgColor = fill,
        BorderColor = border,
        BorderWidthLeft = 2,
        BorderWidthRight = 2,
        BorderWidthTop = 2,
        BorderWidthBottom = 2,
        CornerRadiusTopLeft = 10,
        CornerRadiusTopRight = 10,
        CornerRadiusBottomLeft = 10,
        CornerRadiusBottomRight = 10,
        ContentMarginLeft = 3,
        ContentMarginRight = 3,
        ContentMarginTop = 3,
        ContentMarginBottom = 3,
        ShadowSize = shadow,
        ShadowColor = shadowColor ?? new Color("#05090d80"),
    };

    // Official STS2-inspired beveled slate hover card with Cyberpunk neon accents.
    private sealed class HoverCardHost
    {
        private readonly Control _owner;
        private CanvasLayer? _layer;
        private PanelContainer? _outer;
        private ColorRect? _accentBar;
        private Label? _title;
        private Label? _desc;
        private PanelContainer? _metricBox;
        private Label? _metric;
        private Control? _anchor;

        internal HoverCardHost(Control owner)
        {
            _owner = owner;
            _owner.TreeExiting += DisposeLayer;
        }

        internal void Show(Control anchor, RunNetworkAwardResult award)
        {
            if (!GodotObject.IsInstanceValid(_owner) || !_owner.IsInsideTree()) return;
            EnsureBuilt();
            if (!GodotObject.IsInstanceValid(_outer) || !GodotObject.IsInstanceValid(_title) ||
                !GodotObject.IsInstanceValid(_desc) || !GodotObject.IsInstanceValid(_accentBar)) return;

            _anchor = anchor;
            Color accent = RunNetworkAwardCatalog.AccentColor(award.Award);
            _accentBar!.Color = accent;
            _title!.Text = RunNetworkAwardCatalog.Title(award.Award);
            _desc!.Text = RunNetworkAwardCatalog.Description(award.Award);

            bool hasValue = !string.IsNullOrWhiteSpace(award.Value);
            if (GodotObject.IsInstanceValid(_metricBox) && GodotObject.IsInstanceValid(_metric))
            {
                _metricBox!.Visible = hasValue;
                if (hasValue)
                {
                    _metric!.Text = $"▸ {award.Value}";
                    _metric.AddThemeColorOverride("font_color", accent);
                    _metricBox.AddThemeStyleboxOverride("panel", MakeMetricStyle(accent));
                }
            }

            _outer!.Visible = true;
            _outer.ResetSize();
            Callable.From(() => PositionAbove(anchor)).CallDeferred();
        }

        internal void Hide(Control anchor)
        {
            if (!ReferenceEquals(_anchor, anchor)) return;
            _anchor = null;
            if (GodotObject.IsInstanceValid(_outer)) _outer!.Visible = false;
        }

        private void PositionAbove(Control anchor)
        {
            if (!ReferenceEquals(_anchor, anchor) || !GodotObject.IsInstanceValid(_outer) ||
                !GodotObject.IsInstanceValid(anchor) || !anchor.IsInsideTree()) return;
            var viewport = anchor.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
            var anchorRect = anchor.GetGlobalRect();
            Vector2 cardSize = _outer!.GetCombinedMinimumSize();
            cardSize.X = Math.Max(cardSize.X, 240f);
            _outer.Size = cardSize;
            var (x, y) = EasyTierHudText.ClampTooltipAboveOrBelow(
                anchorRect.Position.X, anchorRect.Position.Y, anchorRect.Size.X, anchorRect.Size.Y,
                cardSize.X, cardSize.Y, viewport.X, viewport.Y, 12f);
            _outer.Position = new Vector2(x, y);
        }

        private void EnsureBuilt()
        {
            if (GodotObject.IsInstanceValid(_outer)) return;
            if (Engine.GetMainLoop() is not SceneTree tree) return;
            DisposeLayer();

            var layer = new CanvasLayer { Name = "SpireLinkAwardTooltipLayer", Layer = 70 };
            var outer = new PanelContainer
            {
                Name = "SpireLinkAwardTooltip",
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                CustomMinimumSize = new Vector2(248, 0),
            };
            outer.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color("#1c323df5"),
                BorderColor = new Color("#569cb0"),
                BorderWidthLeft = 2,
                BorderWidthRight = 2,
                BorderWidthTop = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 7,
                CornerRadiusTopRight = 7,
                CornerRadiusBottomLeft = 7,
                CornerRadiusBottomRight = 7,
                ContentMarginLeft = 3,
                ContentMarginRight = 3,
                ContentMarginTop = 3,
                ContentMarginBottom = 3,
                ShadowSize = 12,
                ShadowColor = new Color("#050a0ec8"),
            });

            var inner = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            inner.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color("#12212af7"),
                BorderColor = new Color("#0a141b"),
                BorderWidthLeft = 2,
                BorderWidthRight = 2,
                BorderWidthTop = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 5,
                CornerRadiusTopRight = 5,
                CornerRadiusBottomLeft = 5,
                CornerRadiusBottomRight = 5,
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 10,
                ContentMarginBottom = 12,
            });

            var box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            box.AddThemeConstantOverride("separation", 6);

            var accentBar = new ColorRect
            {
                CustomMinimumSize = new Vector2(0, 2),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Color = new Color("#3bf0e4")
            };
            var title = new Label
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            title.AddThemeFontSizeOverride("font_size", 20);
            title.AddThemeColorOverride("font_color", new Color("#f3cf68"));
            title.AddThemeColorOverride("font_outline_color", new Color("#0d151b"));
            title.AddThemeConstantOverride("outline_size", 3);

            var desc = new Label
            {
                CustomMinimumSize = new Vector2(220, 0),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            desc.AddThemeFontSizeOverride("font_size", 16);
            desc.AddThemeColorOverride("font_color", new Color("#edf5f8"));

            var metricBox = new PanelContainer
            {
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            var metric = new Label
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            metric.AddThemeFontSizeOverride("font_size", 14);
            metricBox.AddChild(metric);

            box.AddChild(accentBar);
            box.AddChild(title);
            box.AddChild(desc);
            box.AddChild(metricBox);
            inner.AddChild(box);
            outer.AddChild(inner);
            EasyTierOverlayFont.Apply(outer);
            layer.AddChild(outer);
            tree.Root.AddChild(layer);

            _layer = layer;
            _outer = outer;
            _accentBar = accentBar;
            _title = title;
            _desc = desc;
            _metricBox = metricBox;
            _metric = metric;
        }

        private static StyleBoxFlat MakeMetricStyle(Color accent) => new()
        {
            BgColor = new Color("#0b151cc8"),
            BorderColor = new Color(accent.R, accent.G, accent.B, 0.45f),
            BorderWidthLeft = 2,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 3,
            ContentMarginBottom = 3,
        };

        private void DisposeLayer()
        {
            _anchor = null;
            if (GodotObject.IsInstanceValid(_layer)) _layer!.QueueFree();
            _layer = null;
            _outer = null;
            _accentBar = null;
            _title = null;
            _desc = null;
            _metricBox = null;
            _metric = null;
        }
    }
}
