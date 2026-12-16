using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierResumeSeats(string directory, string filename = "resume-seats-v1.json")
{
    public sealed record Entry(string Scope, ulong Account, ulong Seat);
    private const int MaxEntries = 2048;
    private const int MaxBytes = 512 * 1024;
    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerDirectory = OwnerFile | UnixFileMode.UserExecute;
    private List<Entry>? _entries;
    private string FilePath => Path.Combine(directory, filename);

    internal static EasyTierResumeSeats Local(bool originals = false)
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(baseDir)) throw new IOException("Local application data unavailable.");
        return new(Path.Combine(baseDir, "sts2-lan-connect", "seat-bindings"),
            originals ? "verified-original-seats-v1.json" : "resume-seats-v1.json");
    }

    private List<Entry> Read()
    {
        if (_entries is not null) return _entries;
        if (!File.Exists(FilePath)) return _entries = new();
        if (File.GetAttributes(FilePath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Seat bindings cannot be redirected.");
        using var file = File.OpenRead(FilePath);
        if (file.Length > MaxBytes) throw new IOException("Seat binding store is too large.");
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
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, OwnerDirectory);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Seat binding directory cannot be redirected.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, OwnerDirectory);
        string temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = OwnerFile;
            using (var file = new FileStream(temp, opts))
            {
                JsonSerializer.Serialize(file, updated);
                file.Flush(true);
            }
            File.Move(temp, FilePath, true);
            _entries = updated;
            return true;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
