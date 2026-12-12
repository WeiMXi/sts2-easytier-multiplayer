using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierRoomStore
{
    internal const int MaxRememberedGuests = 8;
    private static State _memory = State.Empty;
    internal sealed record State(string? Checkpoint, EasyTierRoom? Host, EasyTierRoom[] Guests)
    {
        internal static readonly State Empty = new(null, null, []);
    }
    internal static EasyTierRoomStore Local() => new();
    private const string DataName = "remembered-rooms-managed-vault-v1.txt";
    private const string FormerPlaintext = "remembered-rooms-managed-v1.json";
    private RoomCodeEnvelope? _vault;
    private static ModStorage Storage=>ModStorage.For("sts2_lan_connect");
    private sealed record Saved(string? Checkpoint,string? Host,string[]? Guests);
    private string? _lastWritten;
    internal State Read() => _memory;
    internal bool Locked => _vault is null;
    internal static bool HasVault => Storage.Exists(DataName);
    internal static bool HasRecords => HasVault || Storage.Exists(FormerPlaintext);
    internal State EnableOrUnlock(string password, State current)
    {
        if (_vault is not null) return current;
        if (Storage.Exists(DataName))
        {
            RoomCodeEnvelope? opened = null;
            try
            {
                var result = RoomCodeEnvelope.Unlock(Storage.ReadText(DataName) ?? "", password);
                opened = result.Vault;
                var old = ParseState(result.Text);
                var combined = new State(current.Host is null ? old.Checkpoint : current.Checkpoint,
                    current.Host ?? old.Host, current.Guests.Concat(old.Guests).Distinct().Take(MaxRememberedGuests).ToArray());
                _vault = opened;
                _lastWritten = result.Text;
                Persist(combined);
                return _memory = combined;
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or
                ArgumentException or IOException or JsonException or FormatException or InvalidOperationException or UnauthorizedAccessException)
            {
                opened?.Dispose(); _vault = null; _lastWritten = null;
                throw new InvalidOperationException("无法解锁房间码。请检查口令和存储权限。", ex);
            }
        }
        if (Storage.Exists(FormerPlaintext))
            throw new InvalidOperationException("检测到早期测试版的明文房间记录。请先私下复制需要保留的房间码，再勾选删除本机记录并保存。");
        var created = RoomCodeEnvelope.Create(password);
        try { _vault = created; Persist(current); return current; }
        catch { created.Dispose(); _vault = null; throw; }
    }
    private static State ParseState(string text)
    {
        var data=JsonSerializer.Deserialize<Saved>(text)??throw new JsonException();
        EasyTierRoom Parse(string code)
        {
            var room=EasyTierRoom.Decode(code);
            if(room.RelayKey is null || room.Encode()!=code) throw new InvalidDataException("Invalid stored managed room code");
            return room;
        }
        if(data.Guests is null || data.Guests.Length>MaxRememberedGuests ||
            (data.Host is null)!=(data.Checkpoint is null) ||
            data.Checkpoint is { } key && (key.Length!=64 || !key.All(Uri.IsHexDigit))) throw new JsonException();
        return new State(data.Checkpoint,data.Host is null?null:Parse(data.Host),data.Guests.Select(Parse).ToArray());
    }
    internal void Write(State state)
    {
        _memory=state;
        if(_vault is null || !EasyTierPeerCatalog.LoadCurrent().StoreRoomCodes)return;
        Persist(state);
    }
    private static string SerializeState(State state)
    {
        var saved=new Saved(state.Checkpoint,state.Host?.RelayKey is null?null:state.Host.Encode(),
            state.Guests.Where(x=>x.RelayKey is not null).Select(x=>x.Encode()).ToArray());
        if(saved.Host is null) saved=saved with { Checkpoint=null };
        return JsonSerializer.Serialize(saved);
    }

    internal void Persist(State state)
    {
        var json = SerializeState(state);
        if(json==_lastWritten) return;
        Storage.WriteText(DataName,(_vault ?? throw new InvalidOperationException("房间码保险箱尚未解锁。")).Seal(json));
        _lastWritten=json;
    }
    internal void Lock()
    {
        _vault?.Dispose();
        _vault = null;
        _lastWritten = null;
    }

    internal void DeletePersistent()
    {
        if(Storage.Exists(DataName)) Storage.Delete(DataName);
        if(Storage.Exists(FormerPlaintext)) Storage.Delete(FormerPlaintext);
        Lock();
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
        Save(Current with { Checkpoint = checkpoint, Host = room });
    }

    internal static void RememberGuest(EasyTierRoom room)
    {
        if (Current.Guests.FirstOrDefault() == room) return;
        var guests = Current.Guests.Where(previous => previous != room).Prepend(room)
            .Take(EasyTierRoomStore.MaxRememberedGuests).ToArray();
        Save(Current with { Guests = guests });
    }

    internal static bool PersistenceLocked => _store?.Locked != false;

    internal static void ChangePersistence(bool enabled, string password = "")
    {
        _store ??= EasyTierRoomStore.Local();
        if(enabled) Current = _store.EnableOrUnlock(password, Current);
        else _store.Lock();
    }

    internal static void SaveSettings(EasyTierPeerSelection previous, EasyTierPeerSelection next,
        string password, string confirmation, Action<EasyTierPeerSelection> save)
    {
        next = EasyTierPeerCatalog.Validate(next);
        if (!next.StoreRoomCodes || !PersistenceLocked)
        {
            save(next);
            if (!next.StoreRoomCodes) ChangePersistence(false);
            return;
        }

        if (!EasyTierRoomStore.HasVault)
        {
            if (password.Length is < 12 or > 160)
                throw new InvalidOperationException("创建保险箱需要 12–160 个字符的口令。");
            if (confirmation != password) throw new InvalidOperationException("两次口令不一致。");
            // Do not create a vault when preferences cannot be committed.
            save(next);
            try { ChangePersistence(true, password); }
            catch
            {
                try { save(previous with { StoreRoomCodes = false }); }
                catch (Exception rollback)
                {
                    throw new InvalidOperationException("创建保险箱和恢复设置均失败，请检查存储权限并重新打开设置。", rollback);
                }
                throw;
            }
            return;
        }

        if (password.Length == 0)
        {
            if (!previous.StoreRoomCodes)
                throw new InvalidOperationException("重新启用保存需要输入原口令。");
            save(next); // Editing unrelated settings leaves the existing vault locked.
            return;
        }
        var beforeUnlock = Current;
        ChangePersistence(true, password);
        try { save(next); }
        catch
        {
            ChangePersistence(false);
            Current = beforeUnlock;
            _store!.Write(beforeUnlock); // Locked: restore the memory cache only.
            throw;
        }
    }

    internal static void DeleteRecords()
    {
        (_store ??= EasyTierRoomStore.Local()).DeletePersistent();
    }

    private static void Save(EasyTierRoomStore.State state)
    {
        Current = state;
        try { _store?.Write(state); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect could not save remembered rooms: {ex.GetType().Name}"); }
    }
}
