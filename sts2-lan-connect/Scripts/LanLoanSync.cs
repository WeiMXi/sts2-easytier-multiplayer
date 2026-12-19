using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal sealed record LanLoanPeerInfo(ulong NetId, string DisplayName, int Gold);

internal static class LanLoanSync
{
    private const int MaxNotices = 24;
    private const long PolicySyncIntervalMs = 5_000;

    private readonly record struct PendingLoanCommit(
        ulong BorrowerNetId, ulong LenderNetId, int Amount, bool WithTaxCurse, int TaxTotal);

    private static readonly MessageHandlerDelegate<LanLoanMessage> LoanHandler = HandleMessage;
    private static readonly LanLoanBook Book = new();
    private static readonly object NoticeSync = new();
    private static readonly Queue<string> Notices = new(MaxNotices);
    private static readonly Queue<PendingLoanCommit> CommitQueue = new();

    private static INetGameService? _service;
    private static RunState? _run;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static long _lastPolicyBroadcastMs;
    private static long _requestSeq;
    private static int _noticeVersion;
    private static bool _drainingCommits;

    private static long NowMs => System.Environment.TickCount64;

    internal static int Version => Book.Version + Volatile.Read(ref _noticeVersion);

    internal static LanLoanPolicy CurrentPolicy => Book.Policy;

    internal static bool IsFeatureEnabled =>
        !SpectatorSession.IsSpectating &&
        _service is { IsConnected: true } &&
        _run != null &&
        Book.Policy.Enabled;

    internal static bool IsCurrentlyInCombat => _run != null && IsInCombat(_run);

    internal static ulong LocalNetId => _service?.NetId ?? 0;

    internal static int PendingIncomingCount =>
        _service is { IsConnected: true } s && Book.Policy.Enabled
            ? Book.CountIncomingFor(s.NetId, NowMs)
            : 0;

    internal static void Reset()
    {
        UnregisterFromCurrentService();
        _service = null;
        _run = null;
        _lastPolicyBroadcastMs = 0;
        CommitQueue.Clear();
        _drainingCommits = false;
        Book.Reset();
        lock (NoticeSync)
        {
            if (Notices.Count > 0)
            {
                Notices.Clear();
                Interlocked.Increment(ref _noticeVersion);
            }
        }
    }

    internal static void Tick()
    {
        if (RunManager.Instance is not { IsInProgress: true, IsCleaningUp: false, HasRunEnded: false } runManager)
        {
            if (_service != null || _run != null) Reset();
            return;
        }

        INetGameService? service = runManager.NetService;
        RunState? run = runManager.DebugOnlyGetState();
        if (run == null || service is not (NetHostGameService or NetClientGameService) || !service.IsConnected)
        {
            if (_service != null || _run != null) Reset();
            return;
        }

        if (!ReferenceEquals(service, _service) || !ReferenceEquals(run, _run))
        {
            Reset();
            _service = service;
            _run = run;
            _onDisconnected = _ =>
            {
                if (ReferenceEquals(_service, service)) Reset();
            };
            service.RegisterMessageHandler(LoanHandler);
            service.Disconnected += _onDisconnected;
            LanTaxCurseCard.Install();
            if (service is NetHostGameService)
                BroadcastHostPolicy(force: true);
            Log.Info($"sts2_lan_connect loan sync attached to {service.GetType().Name}");
        }

        Book.PruneExpired(NowMs);
        if (_service is NetHostGameService)
            BroadcastHostPolicy(force: false);
    }

    internal static IReadOnlyList<LanLoanPeerInfo> GetTeammates()
    {
        RunState? run = _run;
        INetGameService? service = _service;
        if (run == null || service == null || !service.IsConnected)
            return [];

        ulong self = service.NetId;
        List<LanLoanPeerInfo> list = new();
        foreach (Player p in run.Players)
        {
            if (p.NetId == self) continue;
            string name = LanPlayerProfileRegistry.Resolve(p.NetId);
            list.Add(new LanLoanPeerInfo(p.NetId, name, p.Gold));
        }
        return list;
    }

    internal static int GetLocalGold()
    {
        RunState? run = _run;
        INetGameService? service = _service;
        if (run == null || service == null) return 0;
        return run.GetPlayer(service.NetId)?.Gold ?? 0;
    }

    internal static IReadOnlyList<LanLoanRequest> GetPendingRequests() => Book.GetPendingSnapshot(NowMs);

    internal static string[] GetNoticesSnapshot()
    {
        lock (NoticeSync) return Notices.ToArray();
    }

    internal static bool TryRequestLoan(ulong lenderNetId, int amount, out string error)
    {
        if (SpectatorSession.IsSpectating)
        {
            error = "观战模式下无法发起借钱。";
            return false;
        }

        INetGameService? service = _service;
        RunState? run = _run;
        if (service == null || !service.IsConnected || run == null)
        {
            error = "当前不在联机对局中。";
            return false;
        }

        Player? lender = run.GetPlayer(lenderNetId);
        if (lender == null)
        {
            error = "找不到目标队友。";
            return false;
        }

        if (!LanLoanBook.ValidateRequestInputs(
                Book.Policy, IsInCombat(run), service.NetId, lenderNetId, amount, lender.Gold, out error))
            return false;

        ulong requestId = GenerateRequestId(service.NetId);
        var req = new LanLoanRequest(requestId, service.NetId, lenderNetId, amount, NowMs);
        if (!Book.TryAddRequest(req, req.CreatedAtMs, out error))
            return false;

        try
        {
            service.SendMessage(new LanLoanMessage
            {
                Op = LanLoanOp.Request,
                RequestId = requestId,
                BorrowerNetId = service.NetId,
                LenderNetId = lenderNetId,
                Amount = amount
            });
        }
        catch (Exception ex)
        {
            Book.RemovePending(requestId);
            Log.Warn($"sts2_lan_connect loan request send failed: {ex.GetType().Name}");
            error = "发送借款请求失败，请检查网络连接。";
            return false;
        }

        string lenderName = ResolveName(lenderNetId);
        AddNotice($"已向 {lenderName} 发起借款请求：{amount} 金币，等待对方同意。");
        error = string.Empty;
        return true;
    }

    internal static bool TryRespondLoan(ulong requestId, bool accept, out string error)
    {
        if (SpectatorSession.IsSpectating)
        {
            error = "观战模式下无法响应借钱请求。";
            return false;
        }

        INetGameService? service = _service;
        RunState? run = _run;
        if (service == null || !service.IsConnected || run == null)
        {
            error = "当前不在联机对局中。";
            return false;
        }

        if (service is NetHostGameService)
        {
            HostResolveResponse(requestId, service.NetId, accept);
            error = string.Empty;
            return true;
        }

        try
        {
            service.SendMessage(new LanLoanMessage
            {
                Op = LanLoanOp.Respond,
                RequestId = requestId,
                LenderNetId = service.NetId,
                Flags = accept ? LanLoanMessage.FlagPrimary : (byte)0
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect loan respond send failed: {ex.GetType().Name}");
            error = "发送回复失败，请检查网络连接。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static void BroadcastHostPolicy(bool force)
    {
        if (_service is not NetHostGameService { IsConnected: true } host) return;

        bool enabled = LanConnectConfig.ExperimentalTeammateLoan;
        bool taxCurse = enabled && LanConnectConfig.ExperimentalLoanTaxCurse;
        var nextPolicy = new LanLoanPolicy(enabled, taxCurse);
        bool changed = Book.SetPolicy(nextPolicy);
        long now = NowMs;
        if (!force && !changed && now - _lastPolicyBroadcastMs < PolicySyncIntervalMs)
            return;

        _lastPolicyBroadcastMs = now;
        byte flags = 0;
        if (enabled) flags |= LanLoanMessage.FlagPrimary;
        if (taxCurse) flags |= LanLoanMessage.FlagSecondary;

        try
        {
            host.SendMessage(new LanLoanMessage
            {
                Op = LanLoanOp.Policy,
                Flags = flags
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect loan policy broadcast failed: {ex.GetType().Name}");
        }
    }

    private static void HandleMessage(LanLoanMessage msg, ulong senderId)
    {
        if (!msg.Valid || _service == null || _run == null) return;

        switch (msg.Op)
        {
            case LanLoanOp.Policy:
                if (_service is not NetClientGameService policyClient || senderId != policyClient.HostNetId) return;
                bool enabled = (msg.Flags & LanLoanMessage.FlagPrimary) != 0;
                bool tax = enabled && (msg.Flags & LanLoanMessage.FlagSecondary) != 0;
                Book.SetPolicy(new LanLoanPolicy(enabled, tax));
                break;

            case LanLoanOp.Request:
                if (msg.BorrowerNetId != senderId) return;
                var req = new LanLoanRequest(msg.RequestId, msg.BorrowerNetId, msg.LenderNetId, msg.Amount, NowMs);
                if (!Book.TryAddRequest(req, req.CreatedAtMs, out _)) return;
                if (msg.LenderNetId == _service.NetId)
                {
                    AddNotice($"{ResolveName(msg.BorrowerNetId)} 向你请求借款 {msg.Amount} 金币。");
                }
                break;

            case LanLoanOp.Respond:
                if (_service is not NetHostGameService) return;
                bool accepted = (msg.Flags & LanLoanMessage.FlagPrimary) != 0;
                HostResolveResponse(msg.RequestId, senderId, accepted);
                break;

            case LanLoanOp.Commit:
                if (_service is not NetClientGameService commitClient || senderId != commitClient.HostNetId) return;
                if (msg.BorrowerNetId == 0 || msg.LenderNetId == 0 || msg.BorrowerNetId == msg.LenderNetId ||
                    msg.Amount < LanLoanBook.MinLoanAmount) return;
                bool withTax = (msg.Flags & LanLoanMessage.FlagPrimary) != 0;
                ScheduleApplyCommit(msg.RequestId, msg.BorrowerNetId, msg.LenderNetId, msg.Amount, withTax, msg.TaxTotal);
                break;

            case LanLoanOp.Reject:
                if (_service is not NetClientGameService rejectClient || senderId != rejectClient.HostNetId) return;
                Book.RemovePending(msg.RequestId);
                if (!string.IsNullOrWhiteSpace(msg.Reason) &&
                    (msg.BorrowerNetId == _service.NetId || msg.LenderNetId == _service.NetId))
                {
                    AddNotice(msg.Reason);
                }
                break;
        }
    }

    private static void HostResolveResponse(ulong requestId, ulong responderNetId, bool accepted)
    {
        if (_service is not NetHostGameService { IsConnected: true } host || _run is not { } run)
            return;

        if (!Book.TryTakePending(requestId, NowMs, out LanLoanRequest? req) || req == null)
            return;

        if (responderNetId != req.LenderNetId)
        {
            // Re-insert if a non-lender somehow sent a bogus response.
            Book.TryAddRequest(req, NowMs, out _);
            return;
        }

        if (!accepted)
        {
            SendReject(host, req, $"{ResolveName(req.LenderNetId)} 拒绝了 {ResolveName(req.BorrowerNetId)} 的 {req.Amount} 金币借款请求。");
            return;
        }

        Player? lender = run.GetPlayer(req.LenderNetId);
        Player? borrower = run.GetPlayer(req.BorrowerNetId);
        if (lender == null || borrower == null)
        {
            SendReject(host, req, "借款失败：玩家不在当前对局中。");
            return;
        }

        LanLoanPolicy policy = Book.Policy;
        if (!LanLoanBook.ValidateRequestInputs(
                policy, IsInCombat(run), req.BorrowerNetId, req.LenderNetId, req.Amount, lender.Gold, out string error))
        {
            SendReject(host, req, $"借款失败：{error}");
            return;
        }

        bool withTax = policy.TaxCurseEnabled;
        int taxTotal = withTax ? LanLoanBook.CalculateTaxTotal(req.Amount) : 0;

        try
        {
            host.SendMessage(new LanLoanMessage
            {
                Op = LanLoanOp.Commit,
                RequestId = req.RequestId,
                BorrowerNetId = req.BorrowerNetId,
                LenderNetId = req.LenderNetId,
                Amount = req.Amount,
                TaxTotal = taxTotal,
                Flags = withTax ? LanLoanMessage.FlagPrimary : (byte)0
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect loan commit broadcast failed: {ex.GetType().Name}");
            return;
        }

        ScheduleApplyCommit(req.RequestId, req.BorrowerNetId, req.LenderNetId, req.Amount, withTax, taxTotal);
    }

    private static void SendReject(NetHostGameService host, LanLoanRequest req, string reason)
    {
        try
        {
            host.SendMessage(new LanLoanMessage
            {
                Op = LanLoanOp.Reject,
                RequestId = req.RequestId,
                BorrowerNetId = req.BorrowerNetId,
                LenderNetId = req.LenderNetId,
                Amount = req.Amount,
                Reason = reason
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect loan reject broadcast failed: {ex.GetType().Name}");
        }

        if (req.BorrowerNetId == host.NetId || req.LenderNetId == host.NetId)
            AddNotice(reason);
    }

    private static void ScheduleApplyCommit(
        ulong requestId, ulong borrowerNetId, ulong lenderNetId, int amount, bool withTaxCurse, int taxTotal)
    {
        if (!Book.TryMarkCommitted(requestId))
            return;

        var commit = new PendingLoanCommit(borrowerNetId, lenderNetId, amount, withTaxCurse, taxTotal);
        Callable.From(() => EnqueueCommitOnMainThread(commit)).CallDeferred();
    }

    private static void EnqueueCommitOnMainThread(PendingLoanCommit commit)
    {
        CommitQueue.Enqueue(commit);
        if (_drainingCommits) return;
        _drainingCommits = true;
        _ = DrainCommitQueueAsync();
    }

    private static async Task DrainCommitQueueAsync()
    {
        try
        {
            while (CommitQueue.Count > 0)
            {
                PendingLoanCommit commit = CommitQueue.Dequeue();
                await ApplyCommitAsync(
                    commit.BorrowerNetId, commit.LenderNetId, commit.Amount, commit.WithTaxCurse, commit.TaxTotal);
            }
        }
        finally
        {
            _drainingCommits = false;
        }
    }

    private static async Task ApplyCommitAsync(
        ulong borrowerNetId, ulong lenderNetId, int amount, bool withTaxCurse, int taxTotal)
    {
        RunState? run = _run;
        INetGameService? service = _service;
        if (run == null || service == null) return;

        Player? lender = run.GetPlayer(lenderNetId);
        Player? borrower = run.GetPlayer(borrowerNetId);
        if (lender == null || borrower == null || amount <= 0 || lender.Gold < amount)
            return;

        try
        {
            await PlayerCmd.LoseGold(amount, lender, GoldLossType.Lost);
            await PlayerCmd.GainGold(amount, borrower);

            bool taxAdded = false;
            if (withTaxCurse && taxTotal > 0 && LanTaxCurseCard.EnsureRegistered())
            {
                LanTaxCurseCard taxCard = run.CreateCard<LanTaxCurseCard>(borrower);
                taxCard.RemainingTax = taxTotal;
                CardPileAddResult result = await CardPileCmd.Add(taxCard, PileType.Deck);
                if (borrowerNetId == service.NetId)
                    CardCmd.PreviewCardPileAdd(result);
                taxAdded = true;
            }

            string lenderName = ResolveName(lenderNetId);
            string borrowerName = ResolveName(borrowerNetId);
            string suffix = taxAdded ? $"（已塞入 [税务] 诅咒，总税额 {taxTotal} 金币）" : string.Empty;
            AddNotice($"{lenderName} 借给 {borrowerName} {amount} 金币{suffix}。");
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect loan commit execution failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsInCombat(RunState run) =>
        CombatManager.Instance?.IsInProgress == true || run.CurrentRoom is CombatRoom;

    private static string ResolveName(ulong netId) =>
        LanPlayerProfileRegistry.Resolve(netId);

    private static ulong GenerateRequestId(ulong netId)
    {
        long seq = Interlocked.Increment(ref _requestSeq) & 0xFFFF;
        ulong ts = (ulong)NowMs;
        ulong id = (ts << 16) ^ ((netId & 0xFFFF) << 48) ^ (ulong)seq;
        return id == 0 ? 1UL : id;
    }

    private static void AddNotice(string text)
    {
        lock (NoticeSync)
        {
            if (Notices.Count == MaxNotices) Notices.Dequeue();
            Notices.Enqueue(text);
            Interlocked.Increment(ref _noticeVersion);
        }
    }

    private static void UnregisterFromCurrentService()
    {
        if (_service == null) return;
        try { _service.UnregisterMessageHandler(LoanHandler); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect failed to unregister loan handler: {ex.Message}"); }
        try
        {
            if (_onDisconnected is { } disconnected) _service.Disconnected -= disconnected;
            _onDisconnected = null;
        }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect failed to unregister loan disconnect handler: {ex.Message}"); }
    }
}
