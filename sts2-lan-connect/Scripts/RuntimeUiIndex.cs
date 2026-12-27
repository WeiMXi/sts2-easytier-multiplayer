using Godot;

namespace Sts2LanConnect.Scripts;

// SceneTree callbacks only update membership. UI changes happen on a later tick,
// outside Godot's enter/exit callbacks, and may themselves add or remove nodes.
internal sealed class RuntimeUiIndex(Func<Node, bool> accepts)
{
    private readonly HashSet<Node> targets = new();
    private readonly List<Node> snapshot = new();
    private SceneTree? tree;

    internal void Attach(SceneTree source)
    {
        if (ReferenceEquals(source, tree)) return;
        Detach();
        tree = source;
        source.NodeAdded += Added;
        source.NodeRemoved += Removed;
        Seed(source.Root);
    }

    private void Seed(Node node)
    {
        Added(node);
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++) Seed(node.GetChild(i));
    }

    private void Added(Node node)
    {
        if (accepts(node)) targets.Add(node);
    }

    private void Removed(Node node) => targets.Remove(node);

    internal void Visit(Action<Node> refresh)
    {
        snapshot.Clear();
        foreach (var node in targets) snapshot.Add(node);
        try
        {
            foreach (var node in snapshot)
                if (targets.Contains(node) && GodotObject.IsInstanceValid(node) &&
                    node.IsInsideTree() && node.IsNodeReady() && !node.IsQueuedForDeletion())
                    refresh(node);
        }
        finally { snapshot.Clear(); }
    }

    internal void Detach()
    {
        if (tree != null && GodotObject.IsInstanceValid(tree))
        {
            tree.NodeAdded -= Added;
            tree.NodeRemoved -= Removed;
        }
        tree = null;
        targets.Clear();
    }
}
