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
                if (_data.ExperimentalSpectator == value) return;
                _data.ExperimentalSpectator = value;
                SaveUnsafe();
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
                if (_data.ExperimentalTeammateLoan == value) return;
                _data.ExperimentalTeammateLoan = value;
                SaveUnsafe();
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
                if (_data.ExperimentalLoanTaxCurse == value) return;
                _data.ExperimentalLoanTaxCurse = value;
                SaveUnsafe();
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
                if (_data.ExperimentalHostProxy == value) return;
                _data.ExperimentalHostProxy = value;
                SaveUnsafe();
            }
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

    private static void SaveUnsafe()
    {
        if(_loadFailed)return;
        try
        {
            WorkshopStorage.Write(ConfigFileName,
                JsonSerializer.Serialize(_data,new JsonSerializerOptions{WriteIndented=true}), 65536);
        }
        catch(Exception ex)
        {
            Log.Warn($"sts2_lan_connect could not persist settings: {ex.GetType().Name}");
        }
    }
}
