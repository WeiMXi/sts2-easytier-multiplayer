using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum InPlaceReloadStep : byte { Offer=1, Slice, Received, Commit, Prepared, Load, Loaded, Resume, Abort }
internal sealed class InPlaceReloadFrame : INetMessage
{
    internal const int Capacity=512*1024, SliceSize=1024, HashSize=32;
    internal ulong Ticket;
    internal InPlaceReloadStep Step;
    internal int OffsetOrSize;
    internal byte[] Bytes=[];
    internal bool Valid;
    public bool ShouldBroadcast=>false;
    public bool ShouldBuffer=>false;
    public NetTransferMode Mode=>NetTransferMode.Reliable;
    public LogLevel LogLevel=>LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Ticket,64);
        writer.WriteByte((byte)Step,8);
        writer.WriteInt(OffsetOrSize,32);
        writer.WriteUShort((ushort)Bytes.Length,16);
        writer.WriteBytes(Bytes,Bytes.Length);
    }
    public void Deserialize(PacketReader reader)
    {
        Valid=false; Bytes=[];
        const int headerBits = 15 * 8;
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < headerBits) return;
        Ticket=reader.ReadULong(64);
        Step=(InPlaceReloadStep)reader.ReadByte(8);
        OffsetOrSize=reader.ReadInt(32);
        int n=reader.ReadUShort(16);
        if (Ticket==0 || !Enum.IsDefined(Step) || !ValidLayout(Step,OffsetOrSize,n) || n*8 > (long)reader.Buffer.Length*8-reader.BitPosition) return;
        Bytes=new byte[n];
        reader.ReadBytes(Bytes,n);
        Valid=true;
    }

    internal static bool ValidLayout(InPlaceReloadStep step,int value,int length)=>step switch
    {
        InPlaceReloadStep.Offer => value is >0 and <=Capacity && length==HashSize,
        InPlaceReloadStep.Slice => value is >=0 and <Capacity && length is >0 and <=SliceSize && value+length<=Capacity,
        _ => value==0 && length==0
    };
}

// Strictly ordered chunks on the game's reliable channel. No save decode until
// the sender, operation token, exact byte count and content fingerprint agree.
internal sealed class InPlaceCheckpointBuffer(int size,byte[] fingerprint)
{
    private readonly byte[] bytes=new byte[size];
    private int used;
    internal int Length=>bytes.Length;
    internal bool Add(int offset,byte[] slice)
    {
        if(offset!=used || slice.Length==0 || slice.Length>bytes.Length-used) return false;
        slice.CopyTo(bytes,used);
        used+=slice.Length;
        return true;
    }
    internal bool Complete=>used==bytes.Length;
    internal byte[] Checkpoint()=>Complete &&
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Security.Cryptography.SHA256.HashData(bytes),fingerprint)
        ? bytes : throw new InvalidDataException("Quick SL checkpoint is incomplete or differs from the host.");
}

// An action can arrive during the checkpoint transfer. Require an idle
// interval rather than a single idle frame before acknowledging/committing.
internal sealed class ReloadQuietWindow
{
    internal const int QuietMs=125;
    private long since=-1;
    internal bool Ready(long now,bool idle)
    {
        if(!idle) { since=-1; return false; }
        if(since<0 || now<since) since=now;
        return now-since>=QuietMs;
    }
}
