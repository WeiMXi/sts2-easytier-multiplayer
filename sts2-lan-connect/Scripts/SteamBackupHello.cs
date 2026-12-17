using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

// Sent only inside the already joined four-seas room, directly to its host/member.
// Steam's authenticated sender and a fresh two-way challenge prove this mapping.
internal sealed class SteamBackupHello : INetMessage
{
    internal ulong Steam, A, B;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;
    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Steam,64); writer.WriteULong(A,64); writer.WriteULong(B,64);
    }
    public void Deserialize(PacketReader reader)
    {
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < 192)
        {
            Steam = 0; A = 0; B = 0;
            return;
        }
        Steam=reader.ReadULong(64); A=reader.ReadULong(64); B=reader.ReadULong(64);
    }
}
