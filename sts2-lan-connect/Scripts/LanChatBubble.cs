using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Displays in-combat chat messages as native speech bubbles above the speaker's character.
internal static class LanChatBubble
{
    internal const int MaxBubbleChars = 48;
    private static readonly Dictionary<ulong, NSpeechBubbleVfx> ActiveBubbles = new();
    private static int _generation;

    internal static (string Formatted, int VisibleLength) FormatBubbleWithLength(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (string.Empty, 0);
        string trimmed = raw.Trim();
        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxBubbleChars) + 8);
        int visible = 0;
        bool truncated = false;
        foreach (Rune rune in trimmed.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (visible + rune.Utf16SequenceLength > MaxBubbleChars)
            {
                truncated = true;
                break;
            }
            if (rune.Value == '[')
                builder.Append("[lb]");
            else
                builder.Append(rune);
            visible += rune.Utf16SequenceLength;
        }
        if (truncated) { builder.Append('…'); visible++; }
        string formatted = builder.ToString().Trim();
        return formatted.Length == 0 ? (string.Empty, 0) : (formatted, visible);
    }

    internal static string FormatBubbleText(string? raw) => FormatBubbleWithLength(raw).Formatted;

    internal static double ComputeDurationSeconds(string text) =>
        ComputeDurationForVisibleLength(FormatBubbleWithLength(text).VisibleLength);

    private static double ComputeDurationForVisibleLength(int visibleLength) =>
        Math.Clamp(2.6 + visibleLength * 0.08, 3.0, 6.5);

    internal static void ShowForPlayer(ulong senderNetId, string text)
    {
        if (senderNetId == 0) return;
        var (formatted, visibleLength) = FormatBubbleWithLength(text);
        if (formatted.Length == 0) return;
        double duration = ComputeDurationForVisibleLength(visibleLength);
        int gen = Volatile.Read(ref _generation);
        try
        {
            Callable.From(() => ShowOnMainThread(senderNetId, formatted, duration, gen)).CallDeferred();
        }
        catch
        {
            // Visual chat bubbles must never interrupt chat sync or gameplay.
        }
    }

    internal static void Clear()
    {
        Interlocked.Increment(ref _generation);
        try
        {
            Callable.From(ClearOnMainThread).CallDeferred();
        }
        catch { }
    }

    private static void ClearOnMainThread()
    {
        try
        {
            foreach (var bubble in ActiveBubbles.Values)
            {
                if (GodotObject.IsInstanceValid(bubble))
                {
                    bubble.Hide();
                    bubble.QueueFree();
                }
            }
        }
        catch { }
        ActiveBubbles.Clear();
    }

    private static void ShowOnMainThread(ulong senderNetId, string formatted, double duration, int generation)
    {
        if (generation != Volatile.Read(ref _generation)) return;
        try
        {
            NCombatRoom? room = NCombatRoom.Instance;
            if (room is null || !GodotObject.IsInstanceValid(room) || !room.IsInsideTree()) return;

            Creature? speaker = FindSpeaker(room, senderNetId);
            if (speaker is null) return;

            if (ActiveBubbles.TryGetValue(senderNetId, out var existing) && GodotObject.IsInstanceValid(existing))
            {
                existing.Hide();
                existing.QueueFree();
            }
            ActiveBubbles.Remove(senderNetId);

            NSpeechBubbleVfx? bubble = NSpeechBubbleVfx.Create(formatted, speaker, duration, VfxColor.White);
            if (bubble is null || !GodotObject.IsInstanceValid(bubble)) return;

            if (bubble.GetParent() is null)
            {
                Node container = room.CombatVfxContainer is { } vfx && GodotObject.IsInstanceValid(vfx) ? vfx : room;
                container.AddChild(bubble);
            }

            ActiveBubbles[senderNetId] = bubble;
            bubble.TreeExiting += () =>
            {
                if (ActiveBubbles.TryGetValue(senderNetId, out var current) && ReferenceEquals(current, bubble))
                    ActiveBubbles.Remove(senderNetId);
            };
        }
        catch
        {
            // Never disrupt combat if a creature node or VFX scene is mid-transition.
        }
    }

    private static Creature? FindSpeaker(NCombatRoom room, ulong senderNetId)
    {
        foreach (NCreature node in room.CreatureNodes)
        {
            if (GodotObject.IsInstanceValid(node) && node.Entity?.Player?.NetId == senderNetId)
                return node.Entity;
        }
        if (RunManager.Instance?.DebugOnlyGetState() is { } state)
        {
            var player = state.Players.FirstOrDefault(p => p.NetId == senderNetId);
            if (player?.Creature is { } creature && room.GetCreatureNode(creature) is { } node && GodotObject.IsInstanceValid(node))
                return creature;
        }
        return null;
    }
}
