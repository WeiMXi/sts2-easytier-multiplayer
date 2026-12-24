using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sts2LanConnect.Scripts;

// Independent of Godot scene nodes so replacing telemetry never resets the view.
internal sealed class EasyTierGraphCamera
{
    internal float Zoom { get; private set; } = 1;
    internal Vector2 Offset { get; private set; }
    internal Dictionary<uint, Vector2> NodeOffsets { get; } = new();
    private Vector2 _viewport, _content;
    private bool _fit = true;

    internal void Reset()
    {
        NodeOffsets.Clear();
        _fit = true;
        Fit();
    }

    internal void Resize(Vector2 viewport, Vector2 content)
    {
        _viewport = viewport;
        _content = content;
        if (_fit) Fit();
        else Clamp();
    }

    internal void Pan(Vector2 delta)
    {
        _fit = false;
        Offset += delta;
        Clamp();
    }

    internal void ZoomAt(Vector2 point, float factor)
    {
        if (factor <= 0 || !float.IsFinite(factor)) return;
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
