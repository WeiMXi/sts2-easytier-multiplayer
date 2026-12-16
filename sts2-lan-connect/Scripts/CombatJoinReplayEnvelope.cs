using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace Sts2LanConnect.Scripts;

internal sealed record CombatJoinReplayEnvelope(byte[] Replay,LiveRejoinNativeGuest.Cursor Cursor,byte[] StateDigest)
{
    internal const int StateDigestBytes=32, ChunkBytes=1024, MaxEncodedBytes=CombatJoinHostJournal.MaxReplayBytes+143;
    private const byte Version=2;
    internal CombatJoinPendingChoice.Key? Pending { get; init; }

    internal static CombatJoinReplayEnvelope Create(CombatReplay replay,LiveRejoinNativeGuest.Cursor cursor,byte[] digest)
    {
        if(!CombatJoinHostJournal.WithinBounds(replay))throw new InvalidDataException("Replay journal size limit exceeded.");
        var writer=new PacketWriter { WarnOnGrow=false };
        replay.Serialize(writer);
        var data=writer.Buffer.AsSpan(0,(writer.BitPosition+7)/8).ToArray();
        var packet=new CombatJoinReplayEnvelope(data,cursor,digest.ToArray());
        if(!packet.Valid())throw new InvalidDataException("Replay envelope outside limits.");
        return packet;
    }

    private bool Valid()=>Replay.Length is >0 and <=CombatJoinHostJournal.MaxReplayBytes && StateDigest.Length==StateDigestBytes &&
        Cursor.ChoiceIds is { Length:>=2 and <=16 } && Cursor.MapGeneration>0 &&
        Cursor.CurrentRoomId>=0 && Cursor.NextRoomId>Cursor.CurrentRoomId &&
        (Pending is not { } p || p.Seat>1 && p.ActionId<Cursor.NextActionId);

    internal byte[] Encode()
    {
        if(!Valid())throw new InvalidDataException("Invalid replay envelope.");
        using var stream=new MemoryStream();
        using var w=new BinaryWriter(stream);
        w.Write(Version);
        w.Write(Cursor.NextActionId); w.Write(Cursor.NextHookId); w.Write(Cursor.NextChecksumId);
        w.Write(Cursor.MapGeneration); w.Write(Cursor.CurrentRoomId); w.Write(Cursor.NextRoomId);
        w.Write((byte)Cursor.ChoiceIds.Length);
        foreach(uint n in Cursor.ChoiceIds)w.Write(n);
        w.Write(StateDigest);
        w.Write(Pending.HasValue);
        if(Pending is { } pending)
        { w.Write(pending.Seat); w.Write(pending.ActionId); w.Write(pending.ChoiceId); }
        w.Write(Replay.Length);
        w.Write(Replay);
        return stream.ToArray();
    }

    internal static CombatJoinReplayEnvelope Decode(byte[] bytes)
    {
        if(bytes.Length is <72 or >MaxEncodedBytes)throw new InvalidDataException("Invalid replay length.");
        using var stream=new MemoryStream(bytes,false);
        using var r=new BinaryReader(stream);
        if(r.ReadByte()!=Version)throw new InvalidDataException("Unsupported replay version.");
        uint action=r.ReadUInt32(), hook=r.ReadUInt32(), check=r.ReadUInt32();
        int map=r.ReadInt32(), room=r.ReadInt32(), next=r.ReadInt32();
        int count=r.ReadByte();
        if(count is <2 or >16)throw new InvalidDataException("Invalid replay roster.");
        // Require all choice IDs, digest, variant, length and at least one replay byte.
        if(stream.Length-stream.Position < count*sizeof(uint)+StateDigestBytes+1+sizeof(int)+1)
            throw new InvalidDataException("Incomplete battle replay header.");
        var choices=new uint[count];
        for(int i=0;i<count;i++)choices[i]=r.ReadUInt32();
        byte[] digest=r.ReadBytes(StateDigestBytes);
        byte variant=r.ReadByte();
        CombatJoinPendingChoice.Key? pending=variant switch
        {
            0=>null,
            1 when stream.Length-stream.Position>=21=>new(r.ReadUInt64(),r.ReadUInt32(),r.ReadUInt32()),
            _=>throw new InvalidDataException("Invalid pending-choice tag.")
        };
        int length=r.ReadInt32();
        if(length is <=0 or >CombatJoinHostJournal.MaxReplayBytes || stream.Length-stream.Position!=length)
            throw new InvalidDataException("Replay length mismatch.");
        var packet=new CombatJoinReplayEnvelope(r.ReadBytes(length),new(action,hook,check,choices,map,room,next),digest) { Pending=pending };
        if(!packet.Valid())throw new InvalidDataException("Invalid battle cursor.");
        return packet;
    }

    // Only call after checking the authoritative host, join-attempt and
    // complete transfer fingerprint, never on an unverified network packet.
    internal CombatReplay ReadNative()
    {
        if(!Valid())throw new InvalidDataException("Invalid replay.");
        var reader=new PacketReader();
        reader.Reset(Replay);
        var result=new CombatReplay();
        result.Deserialize(reader);
        if(!CombatJoinHostJournal.WithinBounds(result))throw new InvalidDataException("Invalid battle journal.");
        return result;
    }

    internal static byte[] TransferDigest(byte[] data)=>SHA256.HashData(data);
}
