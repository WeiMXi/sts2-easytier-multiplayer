using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum SpectatorStep : byte
{
    Request = 1,
    Waiting = 2,
    Snapshot = 3,
    Ready = 4,
    Active = 5,
    Rejected = 6
}

// Control envelope for experimental Phase-1 read-only spectator mode.
// Never broadcast or buffered; strict payload cap prevents amplification.
internal sealed class SpectatorFrame : INetMessage
{
    internal const byte CurrentVersion = 1;
    internal const int MaxData = 128;

    public byte Version = CurrentVersion;
    public SpectatorStep Step;
    public ulong Attempt;
    public ulong WatchedSeat;
    public byte[] Data = [];
    public bool Valid = true;

    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte(Version);
        writer.WriteByte((byte)Step);
        writer.WriteULong(Attempt);
        writer.WriteULong(WatchedSeat);
        writer.WriteInt(Data.Length, 8);
        if (Data.Length > 0) writer.WriteBytes(Data, Data.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        Valid = false;
        Data = [];
        try
        {
            Version = reader.ReadByte();
            Step = (SpectatorStep)reader.ReadByte();
            Attempt = reader.ReadULong();
            WatchedSeat = reader.ReadULong();
            int len = reader.ReadInt(8);
            if (Version != CurrentVersion || Step is < SpectatorStep.Request or > SpectatorStep.Rejected ||
                Attempt == 0 || len is < 0 or > MaxData) return;
            if (len > 0)
            {
                Data = new byte[len];
                reader.ReadBytes(Data, len);
            }
            Valid = true;
        }
        catch (Exception)
        {
            Valid = false;
            Data = [];
        }
    }
}
