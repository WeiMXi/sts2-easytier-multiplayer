using System;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2LanConnect.Scripts;

internal sealed class LanConnectConfigData
{
    public string LastEndpoint { get; set; } = string.Empty;

    public ulong ClientNetId { get; set; }

    public string PreferredPlayerName { get; set; } = string.Empty;

    public float? ChatPanelPositionX { get; set; }

    public float? ChatPanelPositionY { get; set; }

    public bool ExperimentalSpectator { get; set; }

    public bool ExperimentalTeammateLoan { get; set; }

    public bool ExperimentalLoanTaxCurse { get; set; }

    public bool ExperimentalHostProxy { get; set; }

    public bool ExperimentalRelicRps { get; set; }
    public TeamPingOptions? TeamPing { get; set; }
}

internal static class LanConnectConfig
{
    private const string ConfigFileName = "config.json";

    private static readonly object Sync = new();

    private static LanConnectConfigData _data = new();

    public static string LastEndpoint
    {
        get
        {
            lock (Sync)
            {
                return _data.LastEndpoint;
            }
        }
        set
        {
            lock (Sync)
            {
                if (_data.LastEndpoint == value)
                {
                    return;
                }

                _data.LastEndpoint = value;
                SaveUnsafe();
            }
        }
    }

    // Steam seat claims may carry a hint, but opening the renewal path
    // must not create or overwrite this machine's persistent LAN identity.
    internal static ulong ExistingClientNetId
    {
        get { lock (Sync) return _data.ClientNetId > LanConnectConstants.LanHostNetId ? _data.ClientNetId : 0; }
    }

    public static ulong ClientNetId
    {
        get
        {
            lock (Sync)
            {
                if (_data.ClientNetId <= LanConnectConstants.LanHostNetId)
                {
                    _data.ClientNetId = LanConnectNetUtil.GenerateClientNetId();
                    SaveUnsafe();
                }

                return _data.ClientNetId;
            }
        }
    }

    public static string PreferredPlayerName
    {
        get
        {
            lock (Sync)
            {
                return _data.PreferredPlayerName;
            }
        }
        set
        {
            string normalized = LanPlayerProfileRegistry.NormalizeDisplayName(value);
            lock (Sync)
            {
                if (_data.PreferredPlayerName == normalized)
                {
                    return;
                }

                _data.PreferredPlayerName = normalized;
                SaveUnsafe();
            }

            LanPlayerProfileSync.MarkLocalProfileDirty();
        }
    }

    public static Vector2? ChatPanelPosition
    {
        get
        {
            lock (Sync)
            {
                if (!_data.ChatPanelPositionX.HasValue || !_data.ChatPanelPositionY.HasValue)
                {
                    return null;
                }

                return new Vector2(_data.ChatPanelPositionX.Value, _data.ChatPanelPositionY.Value);
            }
        }
    }

    public static void SetChatPanelPosition(Vector2 position)
    {
        lock (Sync)
        {
            if (_data.ChatPanelPositionX.HasValue &&
                _data.ChatPanelPositionY.HasValue &&
                Math.Abs(_data.ChatPanelPositionX.Value - position.X) < 0.5f &&
                Math.Abs(_data.ChatPanelPositionY.Value - position.Y) < 0.5f)
            {
                return;
            }

            _data.ChatPanelPositionX = position.X;
            _data.ChatPanelPositionY = position.Y;
            SaveUnsafe();
        }
    }

    public static bool ExperimentalSpectator
    {
        get { lock (Sync) return _data.ExperimentalSpectator; }
        set
        {
            lock (Sync)
            {
                if (_data.ExperimentalSpectator == value || _loadFailed) return;
                bool previous = _data.ExperimentalSpectator;
                _data.ExperimentalSpectator = value;
                if (!TrySaveUnsafe(out _)) _data.ExperimentalSpectator = previous;
            }
        }
    }

    public static bool ExperimentalTeammateLoan
    {
        get { lock (Sync) return _data.ExperimentalTeammateLoan; }
        set
        {
            lock (Sync)
            {
                if (_data.ExperimentalTeammateLoan == value || _loadFailed) return;
                bool previous = _data.ExperimentalTeammateLoan;
                _data.ExperimentalTeammateLoan = value;
                if (!TrySaveUnsafe(out _)) _data.ExperimentalTeammateLoan = previous;
            }
        }
    }

    public static bool ExperimentalLoanTaxCurse
    {
        get { lock (Sync) return _data.ExperimentalLoanTaxCurse; }
        set
        {
            lock (Sync)
            {
                if (_data.ExperimentalLoanTaxCurse == value || _loadFailed) return;
                bool previous = _data.ExperimentalLoanTaxCurse;
                _data.ExperimentalLoanTaxCurse = value;
                if (!TrySaveUnsafe(out _)) _data.ExperimentalLoanTaxCurse = previous;
            }
        }
    }

    public static bool ExperimentalHostProxy
    {
        get { lock (Sync) return _data.ExperimentalHostProxy; }
        set
        {
            lock (Sync)
            {
                if (_data.ExperimentalHostProxy == value || _loadFailed) return;
                bool previous = _data.ExperimentalHostProxy;
                _data.ExperimentalHostProxy = value;
                if (!TrySaveUnsafe(out _)) _data.ExperimentalHostProxy = previous;
            }
        }
    }

    public static bool ExperimentalRelicRps
    {
        get { lock (Sync) return _data.ExperimentalRelicRps; }
        set
        {
            lock (Sync)
            {
                if (_data.ExperimentalRelicRps == value || _loadFailed) return;
                bool previous = _data.ExperimentalRelicRps;
                _data.ExperimentalRelicRps = value;
                if (!TrySaveUnsafe(out _)) _data.ExperimentalRelicRps = previous;
            }
        }
    }

    internal static TeamPingOptions PingOptions
    {
        get { lock (Sync) return _data.TeamPing?.Clean() ?? new(); }
    }

    internal static bool TrySaveSettings(bool spectator, bool loan, bool taxCurse, bool hostProxy,
        Action saveNodes, out string error, TeamPingOptions? ping = null, bool? relicRps = null)
    {
        lock (Sync)
        {
            bool effectiveRelicRps = relicRps ?? _data.ExperimentalRelicRps;
            var previous = (_data.ExperimentalSpectator, _data.ExperimentalTeammateLoan,
                _data.ExperimentalLoanTaxCurse, _data.ExperimentalHostProxy, _data.ExperimentalRelicRps);
            var oldPing = _data.TeamPing;
            bool changed = previous != (spectator, loan, loan && taxCurse, hostProxy, effectiveRelicRps)
                || (ping != null && ping.Clean() != PingOptions);
            if (changed && !TrySaveExperimentalOptions(spectator, loan, taxCurse, hostProxy, out error, ping, effectiveRelicRps))
                return false;
            try
            {
                saveNodes();
                error = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                error = ex is InvalidOperationException ? ex.Message : "未能保存节点设置，请检查模组存储空间。";
                if (changed)
                {
                    (_data.ExperimentalSpectator, _data.ExperimentalTeammateLoan,
                        _data.ExperimentalLoanTaxCurse, _data.ExperimentalHostProxy, _data.ExperimentalRelicRps) = previous;
                    _data.TeamPing = oldPing;
                    if (!TrySaveUnsafe(out _))
                        error += " 联机选项仅在内存中恢复，重启后可能生效。";
                }
                return false;
            }
        }
    }

    internal static bool TrySaveExperimentalOptions(bool spectator, bool loan, bool taxCurse, bool hostProxy,
        out string error, TeamPingOptions? ping = null, bool? relicRps = null)
    {
        bool effectiveTaxCurse = loan && taxCurse;
        lock (Sync)
        {
            if (_loadFailed)
            {
                error = "原配置文件读取失败，为保护原有联机身份未保存联机选项。";
                return false;
            }

            bool effectiveRelicRps = relicRps ?? _data.ExperimentalRelicRps;
            if (_data.ExperimentalSpectator == spectator &&
                _data.ExperimentalTeammateLoan == loan &&
                _data.ExperimentalLoanTaxCurse == effectiveTaxCurse &&
                _data.ExperimentalHostProxy == hostProxy &&
                _data.ExperimentalRelicRps == effectiveRelicRps &&
                (ping == null || ping.Clean() == PingOptions))
            {
                error = string.Empty;
                return true;
            }

            bool prevSpectator = _data.ExperimentalSpectator;
            bool prevLoan = _data.ExperimentalTeammateLoan;
            bool prevTaxCurse = _data.ExperimentalLoanTaxCurse;
            bool prevHostProxy = _data.ExperimentalHostProxy;
            bool prevRelicRps = _data.ExperimentalRelicRps;
            var prevPing = _data.TeamPing;
            if (ping != null) _data.TeamPing = ping.Clean();

            _data.ExperimentalSpectator = spectator;
            _data.ExperimentalTeammateLoan = loan;
            _data.ExperimentalLoanTaxCurse = effectiveTaxCurse;
            _data.ExperimentalHostProxy = hostProxy;
            _data.ExperimentalRelicRps = effectiveRelicRps;

            if (TrySaveUnsafe(out error))
                return true;

            _data.ExperimentalSpectator = prevSpectator;
            _data.ExperimentalTeammateLoan = prevLoan;
            _data.ExperimentalLoanTaxCurse = prevTaxCurse;
            _data.ExperimentalHostProxy = prevHostProxy;
            _data.ExperimentalRelicRps = prevRelicRps;
            _data.TeamPing = prevPing;
            return false;
        }
    }

    private static bool _loadFailed;

    public static void Load()
    {
        lock(Sync)
        {
            _loadFailed=false;
            try
            {
                var storage=ModStorage.For("sts2_lan_connect");
                bool installed=storage.Exists(ConfigFileName);
                string? json=installed?storage.ReadText(ConfigFileName)
                    :storage.ModFolderFileExists(ConfigFileName)?storage.ReadModFolderText(ConfigFileName):null;
                if(string.IsNullOrWhiteSpace(json))return;
                if(json.Length>65536) throw new JsonException("Settings size exceeds limit");
                _data=JsonSerializer.Deserialize<LanConnectConfigData>(json)??new();
                _data.LastEndpoint??=string.Empty;
                _data.PreferredPlayerName=LanPlayerProfileRegistry.NormalizeDisplayName(_data.PreferredPlayerName);
                if(!installed) SaveUnsafe();
            }
            catch(Exception ex)
            {
                // Bad or temporarily inaccessible settings must never prevent mod initialization,
                // and must not let subsequent saves clobber an existing identity file on disk.
                _loadFailed=true;
                Log.Warn($"sts2_lan_connect could not read settings: {ex.GetType().Name}");
            }
        }
    }

    private static void SaveUnsafe() => TrySaveUnsafe(out _);

    private static bool TrySaveUnsafe(out string error)
    {
        if(_loadFailed)
        {
            error="原配置文件读取失败，为保护原有联机身份未保存联机选项。";
            return false;
        }
        try
        {
            WorkshopStorage.Write(ConfigFileName,
                JsonSerializer.Serialize(_data,new JsonSerializerOptions{WriteIndented=true}), 65536);
            error=string.Empty;
            return true;
        }
        catch(Exception ex)
        {
            Log.Warn($"sts2_lan_connect could not persist settings: {ex.GetType().Name}");
            error="未能保存联机选项，请检查模组存储空间。";
            return false;
        }
    }
}
