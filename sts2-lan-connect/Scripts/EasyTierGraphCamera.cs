using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sts2LanConnect.Scripts;

// Independent of Godot scene nodes so replacing telemetry never resets the view.
internal sealed class EasyTierGraphCamera
{
    internal const float DragThresholdPx = 5f;
    internal const float MaxNodeOffset = 4000f;

    internal readonly record struct HitBox(uint Id, bool IsPlayer, float X, float Y, float Width, float Height)
    {
        internal bool Contains(Vector2 point) =>
            IsFinite(point) && point.X >= X && point.X < X + Width && point.Y >= Y && point.Y < Y + Height;
    }

    internal float Zoom { get; private set; } = 1;
    internal Vector2 Offset { get; private set; }
    internal Dictionary<uint, Vector2> NodeOffsets { get; } = new();
    private Dictionary<uint, ulong> _players = new();

    // Shared topology numbers can be reassigned after a player leaves.
    internal void BindPlayers(Dictionary<uint, ulong> players)
    {
        foreach (var (id, player) in _players)
            if (!players.TryGetValue(id, out var current) || current != player)
                NodeOffsets.Remove(id);
        foreach (var id in players.Keys)
            if (!_players.ContainsKey(id)) NodeOffsets.Remove(id);
        _players = players;
    }

    private Vector2 _viewport, _content;
    private bool _fit = true;

    internal static bool IsFinite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);

    internal static bool TrySanitizeNodeOffset(Vector2 raw, out Vector2 sanitized)
    {
        if (!IsFinite(raw))
        {
            sanitized = Vector2.Zero;
            return false;
        }
        sanitized = new Vector2(
            Math.Clamp(raw.X, -MaxNodeOffset, MaxNodeOffset),
            Math.Clamp(raw.Y, -MaxNodeOffset, MaxNodeOffset));
        return true;
    }

    internal static bool TrySetNodeOffset(Dictionary<uint, Vector2> offsets, uint id, Vector2 raw, out Vector2 sanitized)
    {
        if (!TrySanitizeNodeOffset(raw, out sanitized))
            return false;
        if (sanitized == Vector2.Zero) offsets.Remove(id);
        else offsets[id] = sanitized;
        return true;
    }

    internal bool SetNodeOffset(uint id, Vector2 raw, out Vector2 sanitized) =>
        TrySetNodeOffset(NodeOffsets, id, raw, out sanitized);

    internal static void PruneNodeOffsets(Dictionary<uint, Vector2> offsets, IReadOnlySet<uint> validIds)
    {
        if (offsets.Count == 0) return;
        List<uint>? toRemove = null;
        List<(uint Id, Vector2 Clamped)>? toClamp = null;
        foreach (var (id, value) in offsets)
        {
            if (!validIds.Contains(id) || !TrySanitizeNodeOffset(value, out var clean) || clean == Vector2.Zero)
            {
                toRemove ??= new List<uint>();
                toRemove.Add(id);
            }
            else if (clean != value)
            {
                toClamp ??= new List<(uint, Vector2)>();
                toClamp.Add((id, clean));
            }
        }
        if (toRemove is not null)
            foreach (uint id in toRemove) offsets.Remove(id);
        if (toClamp is not null)
            foreach (var (id, clamped) in toClamp) offsets[id] = clamped;
    }

    internal void PruneNodeOffsets(IReadOnlySet<uint> validIds) =>
        PruneNodeOffsets(NodeOffsets, validIds);

    internal static bool TryScreenToGraph(Vector2 screenPoint, Vector2 graphPos, Vector2 graphScale, out Vector2 graphPoint)
    {
        if (!IsFinite(screenPoint) || !IsFinite(graphPos) || !IsFinite(graphScale) ||
            graphScale.X <= 0f || graphScale.Y <= 0f)
        {
            graphPoint = Vector2.Zero;
            return false;
        }
        Vector2 mapped = (screenPoint - graphPos) / graphScale;
        if (!IsFinite(mapped))
        {
            graphPoint = Vector2.Zero;
            return false;
        }
        graphPoint = mapped;
        return true;
    }

    internal static bool TryScreenDeltaToGraph(Vector2 screenDelta, Vector2 graphScale, out Vector2 graphDelta)
    {
        if (!IsFinite(screenDelta) || !IsFinite(graphScale) || graphScale.X <= 0f || graphScale.Y <= 0f)
        {
            graphDelta = Vector2.Zero;
            return false;
        }
        Vector2 mapped = screenDelta / graphScale;
        if (!IsFinite(mapped))
        {
            graphDelta = Vector2.Zero;
            return false;
        }
        graphDelta = mapped;
        return true;
    }

    internal static bool TryConsumeDragDelta(
        Vector2 pressed,
        Vector2 previous,
        Vector2 current,
        ref bool moved,
        out Vector2 delta,
        float threshold = DragThresholdPx)
    {
        delta = Vector2.Zero;
        if (!IsFinite(pressed) || !IsFinite(previous) || !IsFinite(current))
            return false;
        if (!moved)
        {
            if (Vector2.Distance(current, pressed) <= threshold)
                return false;
            moved = true;
            delta = current - pressed;
            return true;
        }
        delta = current - previous;
        return true;
    }

    internal static uint? HitTestTopNode(IReadOnlyList<HitBox> drawOrder, Vector2 point)
    {
        for (int i = drawOrder.Count - 1; i >= 0; i--)
            if (drawOrder[i].Contains(point)) return drawOrder[i].Id;
        return null;
    }

    internal static uint? HitTestTopPlayer(IReadOnlyList<HitBox> drawOrder, Vector2 point)
    {
        for (int i = drawOrder.Count - 1; i >= 0; i--)
            if (drawOrder[i].IsPlayer && drawOrder[i].Contains(point)) return drawOrder[i].Id;
        return null;
    }

    internal static uint? ResolveClickedPlayer(
        IReadOnlyList<HitBox> drawOrder, uint? pressedNodeId, Vector2 releasePoint, bool moved)
    {
        if (moved || pressedNodeId is not uint nodeId) return null;
        if (HitTestTopNode(drawOrder, releasePoint) != nodeId) return null;
        return HitTestTopPlayer(drawOrder, releasePoint) == nodeId ? nodeId : null;
    }

    internal void Reset()
    {
        NodeOffsets.Clear();
        _players.Clear();
        _fit = true;
        Fit();
    }

    internal void Resize(Vector2 viewport, Vector2 content)
    {
        if (!IsFinite(viewport) || !IsFinite(content)) return;
        _viewport = viewport;
        _content = content;
        if (_fit) Fit();
        else Clamp();
    }

    internal void Pan(Vector2 delta)
    {
        if (!IsFinite(delta)) return;
        _fit = false;
        Offset += delta;
        Clamp();
    }

    internal void ZoomAt(Vector2 point, float factor)
    {
        if (!IsFinite(point) || factor <= 0 || !float.IsFinite(factor)) return;
        float scale = Math.Clamp(Zoom * factor, 0.04f, 3.0f);
        var graphPoint = (point - Offset) / Zoom;
        _fit = false;
        Zoom = scale;
        Offset = point - graphPoint * Zoom;
        Clamp();
    }

    private void Fit()
    {
        if (_viewport.X <= 0 || _viewport.Y <= 0 || _content.X <= 0 || _content.Y <= 0) return;
        float fit = Math.Min(Math.Max(8, _viewport.X - 28) / _content.X, Math.Max(8, _viewport.Y - 28) / _content.Y);
        Zoom = Math.Clamp(fit, 0.04f, 1.0f);
        Offset = (_viewport - _content * Zoom) / 2;
    }

    private void Clamp()
    {
        if (_viewport.X <= 0 || _viewport.Y <= 0 || _content.X <= 0 || _content.Y <= 0) return;
        Offset = new Vector2(Limit(Offset.X, _viewport.X, _content.X * Zoom),
            Limit(Offset.Y, _viewport.Y, _content.Y * Zoom));
    }

    private static float Limit(float offset, float viewport, float graphic)
    {
        // Never let drag/zoom lose the entire canvas; keep a handle on either edge.
        float visible = Math.Min(36, Math.Min(viewport, graphic) / 2);
        return Math.Clamp(offset, visible - graphic, viewport - visible);
    }
}
