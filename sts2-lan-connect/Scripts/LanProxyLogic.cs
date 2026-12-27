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

    internal void CopyTakeovers(List<ulong> ids)
    {
        ids.Clear();
        lock (_gate)
            if (_policy.Enabled) ids.AddRange(_takenOver);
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

    internal delegate bool SubmitAction(out string error);

    // A failed submission must release only the takeover created for this action.
    internal bool TryWithTakeover(ulong id, Func<ulong, bool, bool> broadcast, SubmitAction submit, out string error)
    {
        if (IsTakenOver(id)) return submit(out error);
        error = "无法同步代管状态，请检查连接。";
        if (!SetTakeover(id, true)) return false;
        bool submitted = false;
        try
        {
            if (!broadcast(id, true)) return false;
            submitted = submit(out error);
            return submitted;
        }
        finally
        {
            if (!submitted && ClearPlayer(id)) broadcast(id, false);
        }
    }

    // Clears local takeover before sending ReclaimControl and rolls it back if
    // the network send fails so local UI/fences never split-brain from the host.
    internal bool TryReclaimLocal(ulong playerId, Action send)
    {
        if (!ClearPlayer(playerId)) return false;
        try
        {
            send();
            return true;
        }
        catch
        {
            SetTakeover(playerId, true);
            throw;
        }
    }

    internal static bool CanHostControl(bool featureEnabled, bool isHost, ulong hostNetId, ulong targetNetId) =>
        featureEnabled && isHost && hostNetId != 0 && targetNetId != 0 && targetNetId != hostNetId;

    internal static int EffectiveMaxSelect(int minSelect, int maxSelect)
    {
        int effectiveMax = Math.Max(minSelect, maxSelect);
        return effectiveMax <= 0 ? 1 : effectiveMax;
    }

    internal static bool CanSelectAdditionalChoice(int currentCount, int minSelect, int maxSelect) =>
        currentCount < EffectiveMaxSelect(minSelect, maxSelect);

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
        int effectiveMax = EffectiveMaxSelect(minSelect, maxSelect);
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

internal sealed class LanChatInputHistory
{
    internal const int MaxEntries = 50;

    private readonly List<string> _entries = new();
    private int _index = -1;
    private string _draft = string.Empty;

    internal int Count => _entries.Count;
    internal int CurrentIndex => _index;
    internal IReadOnlyList<string> Entries => _entries;

    internal void Record(string? message)
    {
        string trimmed = message?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return;
        if (_entries.Count == 0 || !string.Equals(_entries[^1], trimmed, StringComparison.Ordinal))
        {
            _entries.Add(trimmed);
            if (_entries.Count > MaxEntries)
                _entries.RemoveAt(0);
        }
        _index = -1;
        _draft = string.Empty;
    }

    internal bool TryMoveUp(string currentInput, out string nextText)
    {
        if (_entries.Count == 0)
        {
            nextText = currentInput;
            return false;
        }
        if (_index == -1)
        {
            _draft = currentInput;
            _index = _entries.Count - 1;
        }
        else if (_index > 0)
        {
            _index--;
        }
        nextText = _entries[_index];
        return true;
    }

    internal bool TryMoveDown(string currentInput, out string nextText)
    {
        if (_index == -1)
        {
            nextText = currentInput;
            return false;
        }
        if (_index < _entries.Count - 1)
        {
            _index++;
            nextText = _entries[_index];
            return true;
        }
        _index = -1;
        nextText = _draft;
        return true;
    }
}

internal enum ClipboardImportKind
{
    Empty,
    Imported,
    InvalidOnly,
    CustomCapReached,
    AlreadyCheckedOrFull
}

internal readonly record struct ClipboardImportResult(
    ClipboardImportKind Kind,
    int Seen,
    int Added,
    int Checked,
    int Invalid,
    int CustomCapSkipped,
    int EnabledCapSkipped,
    int AlreadyChecked);

internal static class EasyTierClipboardImport
{
    internal delegate bool EndpointTryParse(string raw, out string endpoint, out string key);

    internal static ClipboardImportResult Apply(
        string? rawClipboard,
        IEnumerable<string> builtInKeys,
        List<string> custom,
        HashSet<string> enabled,
        int maxCustom,
        int maxEnabled,
        EndpointTryParse tryParse)
    {
        if (string.IsNullOrWhiteSpace(rawClipboard))
            return new(ClipboardImportKind.Empty, 0, 0, 0, 0, 0, 0, 0);

        var knownKeys = new HashSet<string>(builtInKeys, StringComparer.Ordinal);
        foreach (string existing in custom)
        {
            if (tryParse(existing, out _, out string existingKey))
                knownKeys.Add(existingKey);
        }

        int seen = 0, added = 0, checkedCount = 0, invalid = 0, customCapSkipped = 0, enabledCapSkipped = 0, alreadyChecked = 0;
        string[] rawLines = rawClipboard.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string rawLine in rawLines)
        {
            if (rawLine.StartsWith('#')) continue;
            string[] tokens = rawLine.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string token in tokens)
            {
                if (token.StartsWith('#')) continue;
                seen++;
                if (!tryParse(token, out string endpoint, out string key))
                {
                    invalid++;
                    continue;
                }
                if (!knownKeys.Contains(key))
                {
                    if (custom.Count >= maxCustom)
                    {
                        customCapSkipped++;
                        continue;
                    }
                    custom.Insert(0, endpoint);
                    knownKeys.Add(key);
                    added++;
                }
                if (enabled.Contains(key))
                {
                    alreadyChecked++;
                }
                else if (enabled.Count < maxEnabled)
                {
                    enabled.Add(key);
                    checkedCount++;
                }
                else
                {
                    enabledCapSkipped++;
                }
            }
        }

        ClipboardImportKind kind = seen == 0 ? ClipboardImportKind.Empty
            : added > 0 || checkedCount > 0 ? ClipboardImportKind.Imported
            : alreadyChecked == 0 && enabledCapSkipped == 0
                ? (customCapSkipped > 0 && invalid == 0 ? ClipboardImportKind.CustomCapReached : ClipboardImportKind.InvalidOnly)
            : ClipboardImportKind.AlreadyCheckedOrFull;

        return new(kind, seen, added, checkedCount, invalid, customCapSkipped, enabledCapSkipped, alreadyChecked);
    }

    internal static string FormatStatus(ClipboardImportResult result, int maxCustom)
    {
        int badOrFull = result.Invalid + result.CustomCapSkipped;
        return result.Kind switch
        {
            ClipboardImportKind.Empty => "剪贴板为空，未找到可导入的节点地址。",
            ClipboardImportKind.Imported => $"已导入 {result.Added} 个新节点，勾选 {result.Checked} 个"
                + (badOrFull > 0 ? $"（跳过 {badOrFull} 项无效/超限）"
                    : result.EnabledCapSkipped > 0 ? $"（另有 {result.EnabledCapSkipped} 项因达启用上限未勾选）" : "")
                + "；保存后生效。",
            ClipboardImportKind.CustomCapReached => $"自定义节点已达上限（最多 {maxCustom} 个），未能导入新节点。",
            ClipboardImportKind.InvalidOnly => result.CustomCapSkipped > 0
                ? $"剪贴板中未找到可导入的有效节点（跳过 {badOrFull} 项无效/超限）。"
                : $"剪贴板中未找到有效节点地址（跳过 {result.Invalid} 项）。",
            _ => "剪贴板中的节点均已勾选或已达上限。"
        };
    }
}

// Bounded fault backoff for passive progress overlays: tolerates transient ticks
// with a 2s cooldown and only latches disabled after 5 consecutive failures.
internal sealed class ProgressOverlayFaultGuard
{
    internal const long CooldownMs = 2_000;
    internal const int MaxConsecutiveFaults = 5;

    private int _consecutiveFaults;
    private long _retryAfterMs;
    private bool _latchedDisabled;

    internal int ConsecutiveFaults => _consecutiveFaults;
    internal bool IsDisabled => _latchedDisabled;

    internal bool CanRun(long nowMs) => !_latchedDisabled && nowMs >= _retryAfterMs;

    internal void RecordHealthy()
    {
        _consecutiveFaults = 0;
        _retryAfterMs = 0;
    }

    internal bool RecordFault(long nowMs)
    {
        if (_latchedDisabled) return true;
        _consecutiveFaults++;
        if (_consecutiveFaults >= MaxConsecutiveFaults)
        {
            _latchedDisabled = true;
            return true;
        }
        _retryAfterMs = nowMs + CooldownMs;
        return false;
    }
}
