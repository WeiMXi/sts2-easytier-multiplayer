using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum LiveRejoinStep : byte { Claim=1, Waiting, Snapshot, Ready, Accepted, Rejected }

internal sealed class LiveRejoinFrame : INetMessage
{
    internal LiveRejoinStep Step;
    internal ulong Attempt;
    internal byte[] Data=[];
    internal bool Valid;
    public bool ShouldBroadcast=>false;
    public bool ShouldBuffer=>false;
    public NetTransferMode Mode=>NetTransferMode.Reliable;
    public LogLevel LogLevel=>LogLevel.Debug;

    internal static bool IsValidLayout(LiveRejoinStep step, ulong attempt, int n) => attempt!=0 && step switch
    {
        LiveRejoinStep.Claim=>n is 32 or 33,
        LiveRejoinStep.Snapshot=>n is >=29 and <=89 && (n-25)%4==0,
        LiveRejoinStep.Waiting or LiveRejoinStep.Ready or LiveRejoinStep.Accepted or LiveRejoinStep.Rejected=>n==0,
        _=>false
    };

    public void Serialize(PacketWriter writer)
    {
        if(!IsValidLayout(Step,Attempt,Data.Length))throw new InvalidOperationException("Invalid live rejoin frame.");
        writer.WriteByte((byte)Step,8);
        writer.WriteULong(Attempt,64);
        writer.WriteByte((byte)Data.Length,8);
        writer.WriteBytes(Data,Data.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        Valid=false; Data=[];
        const int headerBits = 10 * 8;
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < headerBits) return;
        Step=(LiveRejoinStep)reader.ReadByte(8);
        Attempt=reader.ReadULong(64);
        int n=reader.ReadByte(8);
        if(!IsValidLayout(Step,Attempt,n) || n*8>(long)reader.Buffer.Length*8-reader.BitPosition)return;
        Data=new byte[n];
        reader.ReadBytes(Data,n);
        Valid=true;
    }
}
