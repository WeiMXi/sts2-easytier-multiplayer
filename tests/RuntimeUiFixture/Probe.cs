using Godot;
using Sts2LanConnect.Scripts;
using Stopwatch = System.Diagnostics.Stopwatch;

public partial class Probe : Node
{
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        GD.Print("PASS ", name);
    }

    // Original traversal shape with a cheap selector and no game-specific work.
    private static void Scan(Node node, Action<Node> visit)
    {
        if (node is Button) visit(node);
        if (node.GetChildCount() == 0) return;
        foreach (var child in node.GetChildren()) Scan(child, visit);
    }

    private static void Measure(string label, Action action)
    {
        action();
        var durations = new double[31];
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < durations.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            action();
            durations[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        bytes = (GC.GetAllocatedBytesForCurrentThread() - bytes) / durations.Length;
        Array.Sort(durations);
        GD.Print($"MEASURE {label} median_us={durations[15]:F1} p95_us={durations[29]:F1} managed_bytes_per_visit={bytes}");
    }

    public override async void _Ready()
    {
        var tree = GetTree();
        var index = new RuntimeUiIndex(static node => node is Button);
        try
        {
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            var label = new Label();
            HudInitialText.Initialize(label, "队友 A");
            Check(label.Text == "", "CJK text waits for theme");
            AddChild(label);
            Check(label.Text == "队友 A" && label.GetCombinedMinimumSize().X > 0, "initial text ready before first layout");
            label.Text = "更新";
            RemoveChild(label);
            label.RequestReady();
            AddChild(label);
            Check(label.Text == "更新", "re-entry preserves updated text");
            var early = new Label();
            HudInitialText.Initialize(early, "初始");
            early.Text = "最新";
            AddChild(early);
            Check(early.Text == "最新", "pre-mount update wins");
            var panel = new VBoxContainer();
            var check = new CheckBox { Text = "启用", ButtonPressed = true };
            var option = new OptionButton();
            option.AddItem("第一");
            option.AddItem("第二");
            option.Select(1);
            var caption = new Label { Text = "设置" };
            panel.AddChild(check);
            panel.AddChild(option);
            panel.AddChild(caption);
            HudInitialText.PreparePanel(panel);
            Check(option.Selected == 1 && option.Text == "第二", "selection retained while preparing settings");
            AddChild(panel);
            Check(check.ButtonPressed && check.Text == "启用" && caption.Text == "设置", "settings captions and toggle restored");
            panel.Free();
            var root = new Node();
            AddChild(root);
            for (int i = 0; i < 200; i++)
            {
                var branch = new Node();
                root.AddChild(branch);
                for (int j = 0; j < 20; j++) branch.AddChild(new Node());
                if (i < 16) branch.AddChild(new Button());
            }
            index.Attach(tree);
            index.Attach(tree);
            int seen = 0;
            Action<Node> count = _ => seen++;
            index.Visit(count);
            Check(seen == 16, "existing controls seeded once");
            Measure("full_scan", () => { seen = 0; Scan(root, count); });
            Check(seen == 16, "baseline visits the same controls");
            Measure("indexed", () => { seen = 0; index.Visit(count); });
            Check(seen == 16, "steady refresh visits only selected controls");
            var dynamicButton = new Button();
            root.AddChild(dynamicButton);
            seen = 0;
            index.Visit(node =>
            {
                seen++;
                if (node == dynamicButton) root.RemoveChild(node);
            });
            Check(seen == 17, "added control can remove itself during refresh");
            seen = 0;
            index.Visit(count);
            Check(seen == 16, "detached control no longer refreshed");
            root.AddChild(dynamicButton);
            seen = 0;
            index.Visit(count);
            Check(seen == 17, "re-entered control observed exactly once");
            dynamicButton.QueueFree();
            seen = 0;
            index.Visit(count);
            Check(seen == 16, "queued deletion skipped before end of frame");
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            index.Detach();
            root.AddChild(new Button());
            seen = 0;
            index.Visit(count);
            Check(seen == 0, "detach clears references and unsubscribes callbacks");
            tree.Quit();
        }
        catch (Exception e)
        {
            GD.PrintErr(e.ToString());
            tree.Quit(1);
        }
        finally { index.Detach(); }
    }
}
