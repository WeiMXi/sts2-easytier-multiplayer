using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal sealed class LanChatMessage : INetMessage
{
    public string text = string.Empty;

    internal bool IsTurnPing => text.StartsWith(EndTurnText.Prefix, StringComparison.Ordinal);

    public bool ShouldBroadcast => true;
    public bool ShouldBuffer => false;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteString(text);
    }

    private const int MaxWireTextLength = 1024;

    public void Deserialize(PacketReader reader)
    {
        try
        {
            string raw = reader.ReadString() ?? string.Empty;
            if (raw.Length > MaxWireTextLength)
            {
                int length = MaxWireTextLength;
                if (char.IsHighSurrogate(raw[length - 1])) length--;
                raw = raw[..length];
            }
            text = raw;
        }
        catch (Exception) { text = string.Empty; }
    }
}
