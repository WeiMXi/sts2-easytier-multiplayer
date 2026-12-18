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

    private const int MaxWireFieldLength = 128;
    private const int MaxWireSteamIdLength = 32;

    private static string CapWire(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Length <= maxLength) return value;
        int length = maxLength;
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }

    public void Deserialize(PacketReader reader)
    {
        try
        {
            displayName = CapWire(reader.ReadString(), MaxWireFieldLength);
            HudToken = CapWire(reader.ReadString(), MaxWireFieldLength);
            HudHostname = CapWire(reader.ReadString(), MaxWireFieldLength);
            HudSteamId = CapWire(reader.ReadString(), MaxWireSteamIdLength);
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
