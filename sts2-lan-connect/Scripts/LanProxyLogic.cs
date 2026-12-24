using System;
using System.Collections.Generic;
using System.Linq;

namespace Sts2LanConnect.Scripts;

internal readonly record struct LanProxyPolicy(bool Enabled);

internal sealed class LanProxyBook
{
    internal const int MaxNotices = 24;
    internal const int MaxOptionIndex = 64;

    private readonly object _gate = new();
    private readonly HashSet<ulong> _takenOver = new();
    private readonly List<string> _notices = new();
    private LanProxyPolicy _policy;
    private int _version;
    private ulong _generation;

    internal LanProxyPolicy Policy { get { lock (_gate) return _policy; } }
    internal int Version { get { lock (_gate) return _version; } }
    internal ulong Generation { get { lock (_gate) return _generation; } }

    internal void Reset()
    {
        lock (_gate)
        {
            _takenOver.Clear();
            _notices.Clear();
            _policy = default;
            _generation++;
            _version++;
        }
    }

    internal bool SetPolicy(LanProxyPolicy policy)
    {
        lock (_gate)
        {
            if (_policy == policy) return false;
            _policy = policy;
            if (!policy.Enabled) _takenOver.Clear();
            _version++;
            return true;
        }
    }

    internal bool IsTakenOver(ulong playerId)
    {
        if (playerId == 0) return false;
        lock (_gate) return _policy.Enabled && _takenOver.Contains(playerId);
    }

    internal ulong[] SnapshotTakenOver()
    {
        lock (_gate) return _policy.Enabled ? _takenOver.Order().ToArray() : [];
    }

    internal bool SetTakeover(ulong targetPlayerId, bool active)
    {
        if (targetPlayerId == 0) return false;
        lock (_gate)
        {
            if (active && !_policy.Enabled) return false;
            bool changed = active ? _takenOver.Add(targetPlayerId) : _takenOver.Remove(targetPlayerId);
            if (changed) _version++;
            return changed;
        }
    }

    internal bool ClearPlayer(ulong playerId) => SetTakeover(playerId, false);

    internal static bool CanHostControl(bool featureEnabled, bool isHost, ulong hostNetId, ulong targetNetId) =>
        featureEnabled && isHost && hostNetId != 0 && targetNetId != 0 && targetNetId != hostNetId;

    internal static bool ValidateChoiceSelection(int candidateCount, int minSelect, int maxSelect, bool canSkip,
        IReadOnlyList<int>? selectedIndices, out string error)
    {
        error = string.Empty;
        if (candidateCount < 0)
        {
            error = "没有可选项。";
            return false;
        }
        int count = selectedIndices?.Count ?? 0;
        if (count == 0)
        {
            if (canSkip || minSelect <= 0 || candidateCount == 0) return true;
            error = $"至少需要选择 {minSelect} 项。";
            return false;
        }
        int effectiveMax = Math.Max(minSelect, maxSelect);
        if (effectiveMax <= 0) effectiveMax = 1;
        if (count < minSelect && count < candidateCount)
        {
            error = $"至少需要选择 {Math.Min(minSelect, candidateCount)} 项。";
            return false;
        }
        if (count > effectiveMax)
        {
            error = $"最多只能选择 {effectiveMax} 项。";
            return false;
        }
        var seen = new HashSet<int>();
        foreach (int idx in selectedIndices!)
        {
            if (idx < 0 || idx >= candidateCount || !seen.Add(idx))
            {
                error = "选中的项目无效或重复。";
                return false;
            }
        }
        return true;
    }

    internal void AddNotice(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            _notices.Add(text.Trim());
            if (_notices.Count > MaxNotices)
                _notices.RemoveAt(0);
            _version++;
        }
    }

    internal IReadOnlyList<string> SnapshotNotices()
    {
        lock (_gate) return _notices.ToArray();
    }
}
