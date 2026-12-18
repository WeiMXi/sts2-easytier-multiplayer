using System;
using System.Threading;

namespace Sts2LanConnect.Scripts;

/// <summary>Connection progress and cancellation before the native flow takes over.</summary>
internal static partial class EasyTierConnectProgress
{
    internal enum Stage
    {
        HostSave, HostLocal, HostLobby, HostReady, HostFailed,
        GuestLocal, GuestRelays, GuestRoute, GuestRetry, GuestTransport, GuestVersion, GuestRoster,
        GuestReady, GuestSetupFailed, GuestTransportFailed, GuestVersionFailed, GuestRosterFailed, GuestRouteFailed
    }

    internal sealed class Operation(bool host, Stage initial, Func<bool>? stillOnScreen) : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new();
        private readonly object _cancelGate = new();
        private bool _disposed;
        private Func<bool>? _stillOnScreen = stillOnScreen;
        private int _stage = (int)initial;
        private long _removeAt = long.MaxValue;
        private long _retryUntil;
        private bool _canCancel = !host;
        private string? _nativeHint;

        internal CancellationToken Token => _cancel.Token;
        internal bool Host { get; } = host;
        internal Stage Current => (Stage)Volatile.Read(ref _stage);
        internal long Started { get; } = System.Environment.TickCount64;
        internal bool CanCancel => Volatile.Read(ref _canCancel);
        internal bool IsVisible(long now)
        {
            if (now >= Interlocked.Read(ref _removeAt)) return false;
            lock (_cancelGate) return !_disposed && !_cancel.IsCancellationRequested;
        }

        internal void Set(Stage next) => Volatile.Write(ref _stage, (int)next);

        internal void AdvanceGuest(Stage next)
        {
            int prior;
            do
            {
                prior = Volatile.Read(ref _stage);
                if (prior >= (int)next) return;
            } while (Interlocked.CompareExchange(ref _stage, (int)next, prior) != prior);
        }

        internal void ShowRouteRetry(long until)
        {
            _retryUntil = until;
            Set(Stage.GuestRetry);
        }

        internal void MarkNativeEntry()
        {
            Set(Stage.GuestTransport);
            Volatile.Write(ref _canCancel, false); // The existing native join screen provides Cancel from this point.
            Volatile.Write(ref _stillOnScreen, null);
        }

        internal void CheckSource()
        {
            if (Volatile.Read(ref _stillOnScreen) is { } check && !check())
                Cancel();
        }

        internal void Cancel()
        {
            lock (_cancelGate)
            {
                if (!_disposed && Volatile.Read(ref _canCancel))
                    _cancel.Cancel();
            }
        }

        internal void NoteNativeFailure(string reason)
        {
            if (reason == "CancelledJoin") { FinishCancelled(); return; }
            if (Current is < Stage.GuestTransport or > Stage.GuestRoster) return;
            _nativeHint = reason switch
            {
                "NotInSaveGame" => "当前玩家身份不在这份存档中。请用原成员的配置加入。",
                "VersionMismatch" => "房主和成员的游戏版本不一致。",
                "ModMismatch" => "房主和成员影响玩法的 Mod 不一致。",
                "LobbyFull" => "大厅人数已满。",
                "RunInProgress" => "房主已开始游戏，当前不能从这个入口加入。",
                _ => null
            };
        }

        internal void FinishJoin(bool ready)
        {
            if (!IsVisible(System.Environment.TickCount64)) return;
            Finish(ready ? Stage.GuestReady : Current switch
            {
                Stage.GuestRoster => Stage.GuestRosterFailed,
                Stage.GuestVersion => Stage.GuestVersionFailed,
                Stage.GuestTransport => Stage.GuestTransportFailed,
                Stage.GuestRelays or Stage.GuestRoute or Stage.GuestRetry => Stage.GuestRouteFailed,
                _ => Stage.GuestSetupFailed
            });
        }

        internal void FinishCancelled()
        {
            Volatile.Write(ref _stillOnScreen, null);
            Volatile.Write(ref _canCancel, false);
            Interlocked.Exchange(ref _removeAt, 0);
        }

        internal void Finish(Stage next, int visibleForMs = 4000)
        {
            Volatile.Write(ref _stillOnScreen, null);
            Volatile.Write(ref _canCancel, false);
            Set(next);
            Interlocked.Exchange(ref _removeAt, System.Environment.TickCount64 + visibleForMs);
        }

        internal string Text(long now)
        {
            if (Current == Stage.GuestRetry)
            {
                long seconds = Math.Max(0, (_retryUntil - now + 999) / 1000);
                return $"尚未找到房主，继续等待 EasyTier 路由（剩 {seconds} 秒）";
            }
            if (Current >= Stage.GuestSetupFailed && _nativeHint is { } hint) return hint;
            return Describe(Current);
        }

        public void Dispose()
        {
            Volatile.Write(ref _stillOnScreen, null);
            Volatile.Write(ref _canCancel, false);
            bool cancelled;
            lock (_cancelGate)
            {
                if (_disposed) return;
                cancelled = _cancel.IsCancellationRequested;
                _disposed = true;
                _cancel.Dispose();
            }
            if (Interlocked.Read(ref _removeAt) == long.MaxValue || cancelled)
                Interlocked.CompareExchange(ref _current, null, this);
        }
    }

    private static Operation? _current;
    internal static Operation Begin(bool host, Stage stage, Func<bool>? stillOnScreen = null)
    {
        var op = new Operation(host, stage, stillOnScreen);
        Volatile.Write(ref _current, op);
        return op;
    }

    private static string Describe(Stage stage) => stage switch
    {
        Stage.HostSave => "开房 1/3：正在读取原多人存档…",
        Stage.HostLocal => "开房 2/3：正在初始化 EasyTier 联机通道…",
        Stage.HostLobby => "开房 3/3：正在启动游戏大厅…",
        Stage.HostReady => "游戏大厅已开放，可以请队友加入。",
        Stage.HostFailed => "房间未开放，请查看开房失败提示。",
        Stage.GuestLocal => "加入 1/5：正在初始化 EasyTier 联机通道…",
        Stage.GuestRelays => "加入 2/5：联机通道已就绪，正在连接节点或直连房主…",
        Stage.GuestRoute => "加入 2/5：已连公共节点，正在查找房主路由…",
        Stage.GuestTransport => "加入 3/5：正在等待房主响应游戏连接…",
        Stage.GuestVersion => "加入 4/5：已连接房主，正在校验游戏与 Mod 版本…",
        Stage.GuestRoster => "加入 5/5：正在等待大厅或存档成员读取结果…",
        Stage.GuestReady => "已进入大厅。",
        Stage.GuestSetupFailed => "EasyTier 未就绪，请查看启动提示。",
        Stage.GuestTransportFailed => "游戏连接未建立，请确认房主仍在大厅并保留双方日志。",
        Stage.GuestVersionFailed => "已连接房主，但版本握手未完成。请查看原版错误提示。",
        Stage.GuestRosterFailed => "版本已校验，但未进入大厅。请查看原版错误提示。",
        Stage.GuestRouteFailed => "未找到房主路由，请查看错误提示。",
        _ => ""
    };

}
