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
        section.AddThemeConstantOverride("separation", 0);
        var title = new Label
        {
            Name = "NetworkAwardsTitle",
            Text = "四海联机·网络结算",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        title.AddThemeFontSizeOverride("font_size", 20);
        title.AddThemeColorOverride("font_color", new Color("#e8d4ad"));
        title.AddThemeColorOverride("font_outline_color", new Color("#201715"));
        title.AddThemeConstantOverride("outline_size", 3);
        section.AddChild(title);
        var row = new HBoxContainer { Name = "NetworkAwardBadges", Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Pass };
        row.AddThemeConstantOverride("separation", 4);
        foreach (var award in awards.DistinctBy(x => x.Award).OrderBy(x => x.Award))
            row.AddChild(MakeBadge(award));
        section.AddChild(row);
        summary.AddChild(section);
        KeepClearOfActions(summary, section);
        return section;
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
            if (!active || !GodotObject.IsInstanceValid(section) || !section.IsVisibleInTree()) return;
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
            if (needed - room > 1 && center is not null)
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

    private static Control MakeBadge(RunNetworkAwardResult award)
    {
        string title = RunNetworkAwardCatalog.Title(award.Award);
        string desc = RunNetworkAwardCatalog.Description(award.Award);
        return new TextureRect
        {
            Name = award.Award.ToString(),
            Texture = RunNetworkAwardIcons.Get(award.Award),
            CustomMinimumSize = new Vector2(58,58),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Stop,
            TooltipText = string.IsNullOrWhiteSpace(award.Value)
                ? $"{title}，{desc}" : $"{title}，{desc}\n{award.Value}",
        };
    }
}
