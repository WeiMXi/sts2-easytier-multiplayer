using System;
using System.Collections.Generic;
using System.Linq;

namespace Sts2LanConnect.Scripts;

internal readonly record struct LanLoanPolicy(bool Enabled, bool TaxCurseEnabled);

internal readonly record struct LanTaxDeductionOutcome(int Paid, int NextRemaining, bool ShouldRemove);

internal sealed record LanLoanRequest(
    ulong RequestId,
    ulong BorrowerNetId,
    ulong LenderNetId,
    int Amount,
    long CreatedAtMs);

internal sealed class LanLoanBook
{
    internal const int MinLoanAmount = 1;
    internal const int MaxLoanAmount = 99_999;
    internal const int TaxStep = 10;
    internal const int MaxPendingRequests = 16;
    internal const long RequestTimeoutMs = 60_000;

    private readonly object _sync = new();
    private readonly Dictionary<ulong, LanLoanRequest> _pending = new();
    private readonly HashSet<ulong> _committed = new();
    private readonly Dictionary<ulong, int> _reservedLenderGold = new();
    private LanLoanPolicy _policy;
    private int _version;

    internal int Version
    {
        get { lock (_sync) return _version; }
    }

    internal LanLoanPolicy Policy
    {
        get { lock (_sync) return _policy; }
    }

    // 5% of loan amount, rounded UP to a multiple of 10 ("向10上取整，只多不少").
    // Since ceil(amount * 5 / 100 / 10) * 10 = ceil(amount / 200) * 10 = ((amount + 199) / 200) * 10.
    internal static int CalculateTaxTotal(int loanAmount)
    {
        if (loanAmount <= 0) return 0;
        long buckets = ((long)loanAmount + 199L) / 200L;
        long tax = buckets * TaxStep;
        return tax > int.MaxValue ? int.MaxValue : (int)tax;
    }

    internal static LanTaxDeductionOutcome CalculateTurnTaxDeduction(int remainingTax, int currentGold)
    {
        if (remainingTax <= 0)
            return new LanTaxDeductionOutcome(0, 0, ShouldRemove: true);

        int due = Math.Min(TaxStep, remainingTax);
        int available = Math.Max(0, currentGold);
        int paid = Math.Min(due, available);
        int nextRemaining = remainingTax - paid;
        return new LanTaxDeductionOutcome(paid, nextRemaining, ShouldRemove: nextRemaining <= 0);
    }

    internal static bool ValidateRequestInputs(
        LanLoanPolicy policy,
        bool isInCombat,
        ulong borrowerNetId,
        ulong lenderNetId,
        int amount,
        int lenderGold,
        out string error)
    {
        if (!policy.Enabled)
        {
            error = "房主未开启队友借钱功能。";
            return false;
        }
        if (isInCombat)
        {
            error = "仅非战斗时才能借钱。";
            return false;
        }
        if (borrowerNetId == 0 || lenderNetId == 0 || borrowerNetId == lenderNetId)
        {
            error = "请选择其他队友作为借款对象。";
            return false;
        }
        if (amount < MinLoanAmount || amount > MaxLoanAmount)
        {
            error = $"借款金额需在 {MinLoanAmount} 至 {MaxLoanAmount} 金币之间。";
            return false;
        }
        if (lenderGold < amount)
        {
            error = $"对方金币不足（当前 {lenderGold} 金币）。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal bool SetPolicy(LanLoanPolicy policy)
    {
        lock (_sync)
        {
            if (_policy == policy) return false;
            _policy = policy;
            if (!policy.Enabled)
                _pending.Clear();
            _version++;
            return true;
        }
    }

    internal void Reset()
    {
        lock (_sync)
        {
            _policy = default;
            _pending.Clear();
            _committed.Clear();
            _reservedLenderGold.Clear();
            _version++;
        }
    }

    internal int GetAvailableLenderGold(ulong lenderNetId, int currentGold)
    {
        lock (_sync)
        {
            int reserved = _reservedLenderGold.GetValueOrDefault(lenderNetId);
            return Math.Max(0, currentGold - reserved);
        }
    }

    internal void ReserveLenderGold(ulong lenderNetId, int amount)
    {
        if (lenderNetId == 0 || amount <= 0) return;
        lock (_sync)
        {
            long next = (long)_reservedLenderGold.GetValueOrDefault(lenderNetId) + amount;
            _reservedLenderGold[lenderNetId] = next > int.MaxValue ? int.MaxValue : (int)next;
        }
    }

    internal void ReleaseReservedLenderGold(ulong lenderNetId, int amount)
    {
        if (lenderNetId == 0 || amount <= 0) return;
        lock (_sync)
        {
            if (!_reservedLenderGold.TryGetValue(lenderNetId, out int current)) return;
            int next = current - amount;
            if (next <= 0) _reservedLenderGold.Remove(lenderNetId);
            else _reservedLenderGold[lenderNetId] = next;
        }
    }

    internal bool TryAddRequest(LanLoanRequest request, long nowMs, out string error)
    {
        lock (_sync)
        {
            PruneExpiredUnsafe(nowMs);
            if (!_policy.Enabled)
            {
                error = "房主未开启队友借钱功能。";
                return false;
            }
            if (request.RequestId == 0 || request.BorrowerNetId == 0 || request.LenderNetId == 0 ||
                request.BorrowerNetId == request.LenderNetId ||
                request.Amount < MinLoanAmount || request.Amount > MaxLoanAmount)
            {
                error = "无效的借款请求。";
                return false;
            }
            if (_committed.Contains(request.RequestId) || _pending.ContainsKey(request.RequestId))
            {
                error = "该借款请求已存在。";
                return false;
            }
            if (_pending.Count >= MaxPendingRequests)
            {
                error = "当前待处理的借款请求过多，请稍后再试。";
                return false;
            }

            _pending[request.RequestId] = request;
            _version++;
            error = string.Empty;
            return true;
        }
    }

    internal bool TryTakePending(ulong requestId, long nowMs, out LanLoanRequest? request)
    {
        lock (_sync)
        {
            PruneExpiredUnsafe(nowMs);
            if (!_pending.Remove(requestId, out var found))
            {
                request = null;
                return false;
            }

            _version++;
            request = found;
            return true;
        }
    }

    internal bool RemovePending(ulong requestId)
    {
        lock (_sync)
        {
            if (!_pending.Remove(requestId)) return false;
            _version++;
            return true;
        }
    }

    internal bool TryMarkCommitted(ulong requestId)
    {
        lock (_sync)
        {
            if (requestId == 0 || !_committed.Add(requestId))
                return false;
            _pending.Remove(requestId);
            _version++;
            return true;
        }
    }

    internal bool PruneExpired(long nowMs)
    {
        lock (_sync)
            return PruneExpiredUnsafe(nowMs);
    }

    internal IReadOnlyList<LanLoanRequest> GetPendingSnapshot(long nowMs)
    {
        lock (_sync)
        {
            PruneExpiredUnsafe(nowMs);
            return _pending.Values.OrderBy(r => r.CreatedAtMs).ToArray();
        }
    }

    internal int CountIncomingFor(ulong lenderNetId, long nowMs)
    {
        lock (_sync)
        {
            PruneExpiredUnsafe(nowMs);
            int count = 0;
            foreach (var r in _pending.Values)
            {
                if (r.LenderNetId == lenderNetId)
                    count++;
            }
            return count;
        }
    }

    private bool PruneExpiredUnsafe(long nowMs)
    {
        if (_pending.Count == 0) return false;
        List<ulong>? expired = null;
        foreach (var pair in _pending)
        {
            if (nowMs - pair.Value.CreatedAtMs > RequestTimeoutMs)
                (expired ??= []).Add(pair.Key);
        }
        if (expired == null) return false;
        foreach (ulong id in expired)
            _pending.Remove(id);
        _version++;
        return true;
    }
}
