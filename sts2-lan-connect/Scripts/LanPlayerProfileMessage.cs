using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal sealed class LanPlayerProfileMessage : INetMessage
{
    // For unconfigured players, the persona is marked by LanPlayerDisplayName; field order is unchanged.
    public string displayName = string.Empty;
    public string HudToken = string.Empty;
    public string HudHostname = string.Empty;
    public string HudSteamId = string.Empty;

    public bool ShouldBroadcast => true;
    public bool ShouldBuffer => false;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteString(displayName);
        writer.WriteString(HudToken);
        writer.WriteString(HudHostname);
        writer.WriteString(HudSteamId);
    }

    public void Deserialize(PacketReader reader)
    {
        try
        {
            displayName = reader.ReadString() ?? string.Empty;
            HudToken = reader.ReadString() ?? string.Empty;
            HudHostname = reader.ReadString() ?? string.Empty;
            HudSteamId = reader.ReadString() ?? string.Empty;
        }
        catch (Exception)
        {
            displayName = string.Empty;
            HudToken = string.Empty;
            HudHostname = string.Empty;
            HudSteamId = string.Empty;
        }
    }
}
