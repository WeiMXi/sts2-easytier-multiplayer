using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum CombatJoinReplayStep : byte { Offer=1, Chunk=2 }

internal sealed class CombatJoinReplayFrame:INetMessage
{
    internal CombatJoinReplayStep Step;
    internal ulong Attempt;
    internal int Position;
    internal byte[] Data=[];
    internal bool Valid;
    public bool ShouldBroadcast=>false;
    public bool ShouldBuffer=>false;
    public NetTransferMode Mode=>NetTransferMode.Reliable;
    public LogLevel LogLevel=>LogLevel.Debug;

    internal static bool Check(CombatJoinReplayStep step, ulong attempt,int position,int bytes)=>attempt!=0 && step switch
    {
        CombatJoinReplayStep.Offer=>position is >=72 and <=CombatJoinReplayEnvelope.MaxEncodedBytes &&
            bytes==CombatJoinReplayEnvelope.StateDigestBytes,
        CombatJoinReplayStep.Chunk=>position is >=0 and <CombatJoinReplayEnvelope.MaxEncodedBytes &&
            bytes is >0 and <=CombatJoinReplayEnvelope.ChunkBytes && position+bytes<=CombatJoinReplayEnvelope.MaxEncodedBytes,
        _=>false
    };
    public void Serialize(PacketWriter writer)
    {
        if(!Check(Step,Attempt,Position,Data.Length))throw new InvalidOperationException("Invalid battle replay chunk.");
        writer.WriteByte((byte)Step,8);
        writer.WriteULong(Attempt,64);
        writer.WriteInt(Position,32);
        writer.WriteUShort((ushort)Data.Length,16);
        writer.WriteBytes(Data,Data.Length);
    }
    public void Deserialize(PacketReader reader)
    {
        Valid=false; Data=[];
        const int headerBits = 15 * 8;
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < headerBits) return;
        Step=(CombatJoinReplayStep)reader.ReadByte(8);
        Attempt=reader.ReadULong(64);
        Position=reader.ReadInt(32);
        int n=reader.ReadUShort(16);
        if(!Check(Step,Attempt,Position,n) || n*8>(long)reader.Buffer.Length*8-reader.BitPosition)return;
        Data=new byte[n];
        reader.ReadBytes(Data,n);
        Valid=true;
    }
}

// Associated with exactly one authorized guest flow. The caller validates the
// host's transport identity; this class refuses wrong attempt IDs and ordering.
internal sealed class CombatJoinReplayTransfer(ulong attempt)
{
    private byte[]? buffer,digest;
    private int position;
    private bool broken;
    internal bool Started=>buffer is not null;
    internal bool Complete=>!broken && buffer is not null && position==buffer.Length;

    internal bool Add(CombatJoinReplayFrame f)
    {
        if(broken || !f.Valid || f.Attempt!=attempt)return false;
        if(!CombatJoinReplayFrame.Check(f.Step,f.Attempt,f.Position,f.Data.Length)){ broken=true; return false; }
        if(f.Step==CombatJoinReplayStep.Offer)
        {
            if(buffer is not null){ broken=true; return false; }
            buffer=new byte[f.Position];
            digest=f.Data.ToArray();
            return true;
        }
        if(buffer is null || position!=f.Position || f.Data.Length>buffer.Length-position)
        { broken=true; return false; }
        f.Data.CopyTo(buffer,position);
        position+=f.Data.Length;
        return true;
    }

    internal CombatJoinReplayEnvelope Finish()
    {
        if(!Complete || !CryptographicOperations.FixedTimeEquals(CombatJoinReplayEnvelope.TransferDigest(buffer!),digest!))
            throw new InvalidDataException("Incomplete or mismatched live combat replay.");
        return CombatJoinReplayEnvelope.Decode(buffer!);
    }
}
