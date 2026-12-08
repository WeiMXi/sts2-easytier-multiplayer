using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2LanConnect.Scripts;

// Separate from the game saves, Steam Cloud and the installed mod.
// Linux: user-only directory/file permissions. Windows: current-user DPAPI.
internal sealed class EasyTierRoomStore(string directory)
{
    internal const int MaxRememberedGuests = 8;
    private const int MaxBytes = 8192;
    private const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private sealed record Payload(string? Checkpoint, string? Host, string[]? Guests);
    internal sealed record State(string? Checkpoint, EasyTierRoom? Host, EasyTierRoom[] Guests)
    {
        internal static readonly State Empty = new(null, null, []);
    }

    internal static EasyTierRoomStore Local()
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(folder)) throw new IOException("Local app data unavailable.");
        return new(Path.Combine(folder, "sts2-lan-connect"));
    }

    private string FilePath => Path.Combine(directory, "rooms-v1");

    private void EnsurePrivateDir()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, DirMode);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Refusing redirected credential storage.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, DirMode);
    }

    internal State Read()
    {
        if (!File.Exists(FilePath)) return State.Empty;
        EnsurePrivateDir();
        if (File.GetAttributes(FilePath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Refusing redirected credential file.");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(FilePath);
            if ((mode & ~FileMode) != 0) throw new IOException("Credential file is not private.");
        }
        using var source = new FileStream(FilePath, System.IO.FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (source.Length is <= 0 or > MaxBytes) return State.Empty;
        byte[] bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        if (OperatingSystem.IsWindows()) bytes = WindowsProtect(bytes, encrypt: false);
        var payload = JsonSerializer.Deserialize<Payload>(bytes);
        return new(
            payload?.Checkpoint,
            Decode(payload?.Host),
            (payload?.Guests ?? []).Take(MaxRememberedGuests).Select(Decode).OfType<EasyTierRoom>()
                .Distinct().ToArray());
    }

    internal void Write(State state)
    {
        EnsurePrivateDir();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Payload(state.Checkpoint,
            state.Host?.Encode(), state.Guests.Take(MaxRememberedGuests).Select(room => room.Encode()).ToArray()));
        if (OperatingSystem.IsWindows()) bytes = WindowsProtect(bytes, encrypt: true);
        if (bytes.Length > MaxBytes) throw new IOException("Credential state exceeds size limit.");
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = System.IO.FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode;
            using (var file = new FileStream(temporary, options))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static EasyTierRoom? Decode(string? code)
    {
        if (code is null) return null;
        try { return EasyTierRoom.Decode(code); }
        catch (InvalidOperationException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);
    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr p);

    private static byte[] WindowsProtect(byte[] bytes, bool encrypt)
    {
        const uint noUi = 1;
        var input = new DataBlob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        DataBlob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            bool ok = encrypt
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out output);
            if (!ok || output.Data == IntPtr.Zero || output.Length is <= 0 or > MaxBytes)
                throw new IOException("Windows could not protect or restore room credentials.");
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }
}

internal static class EasyTierRememberedRooms
{
    private static EasyTierRoomStore? _store;
    internal static EasyTierRoomStore.State Current { get; private set; } = EasyTierRoomStore.State.Empty;

    internal static void Load(EasyTierRoomStore? store = null)
    {
        try
        {
            _store = store ?? EasyTierRoomStore.Local();
            Current = _store.Read();
        }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect could not load remembered rooms: {ex.GetType().Name}"); }
    }

    internal static void SetHost(string checkpoint, EasyTierRoom room)
    {
        if (Current.Checkpoint == checkpoint && Current.Host == room) return;
        Save(Current with { Checkpoint = checkpoint, Host = room });
    }

    internal static void RememberGuest(EasyTierRoom room)
    {
        if (Current.Guests.FirstOrDefault() == room) return;
        var guests = Current.Guests.Where(previous => previous != room).Prepend(room)
            .Take(EasyTierRoomStore.MaxRememberedGuests).ToArray();
        Save(Current with { Guests = guests });
    }

    private static void Save(EasyTierRoomStore.State state)
    {
        Current = state;
        try { _store?.Write(state); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect could not save remembered rooms: {ex.GetType().Name}"); }
    }
}
