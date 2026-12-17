using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum LanQuickReloadNoticeKind : byte
{
    Notice = 1, Acknowledge = 2, Cancel = 3
}

// The notice only correlates actions within the existing authenticated game connection.
// It is never buffered, broadcast, or sent to Steam and contains no room credential.
internal sealed class LanQuickReloadNotice : INetMessage
{
    internal LanQuickReloadNoticeKind Kind;
    internal ulong Recipient;
    internal ulong Token;

    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    internal bool Accepts(LanQuickReloadNoticeKind kind, ulong recipient) =>
        Kind == kind && recipient != 0 && Recipient == recipient && Token != 0;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte((byte)Kind, 8);
        writer.WriteULong(Recipient, 64);
        writer.WriteULong(Token, 64);
    }

    public void Deserialize(PacketReader reader)
    {
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < 136)
        {
            Kind = 0; Recipient = 0; Token = 0;
            return;
        }
        Kind = (LanQuickReloadNoticeKind)reader.ReadByte(8);
        Recipient = reader.ReadULong(64);
        Token = reader.ReadULong(64);
    }
}
