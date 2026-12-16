using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierResumeSeats(string key)
{
    public sealed record Entry(string Scope, ulong Account, ulong Seat);
    private const int MaxEntries = 2048;
    private const int MaxBytes = 512 * 1024;
    private List<Entry>? _entries;
    internal static EasyTierResumeSeats Local(bool originals = false) =>
        new(originals ? "workshop-verified-original-seats-v1.json" : "workshop-seats.json");

    private List<Entry> Read()
    {
        if (_entries is not null) return _entries;
        var file = WorkshopStorage.Read(key, MaxBytes);
        if (file is null) return _entries = new();
        var rows = JsonSerializer.Deserialize<List<Entry>>(file) ?? throw new JsonException();
        if (rows.Count > MaxEntries || rows.Any(x => x is null || string.IsNullOrEmpty(x.Scope) ||
                x.Scope.Length > 96 || x.Account == 0 || x.Seat <= 1) ||
            rows.Select(x => (x.Scope, x.Account)).Distinct().Count() != rows.Count ||
            rows.Select(x => (x.Scope, x.Seat)).Distinct().Count() != rows.Count)
            throw new JsonException("Invalid seat binding store.");
        return _entries = rows;
    }

    internal ulong? Find(string scope, ulong account) =>
        Read().FirstOrDefault(row => row.Scope == scope && row.Account == account)?.Seat;

    internal bool IsAssigned(string scope, ulong seat) =>
        Read().Any(row => row.Scope == scope && row.Seat == seat);

    internal bool TryBind(string scope, ulong account, ulong seat)
    {
        if (string.IsNullOrEmpty(scope) || scope.Length > 96 || account == 0 || seat <= 1) return false;
        var current = Read();
        if (Find(scope, account) is { } bound) return bound == seat;
        if (current.Count >= MaxEntries || IsAssigned(scope, seat)) return false;
        var updated = current.Append(new Entry(scope, account, seat)).ToList();
        WorkshopStorage.Write(key, JsonSerializer.Serialize(updated), MaxBytes);
        _entries = updated;
        return true;
    }
}
