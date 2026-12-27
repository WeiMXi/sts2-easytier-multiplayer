using System;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum LanProxyOp : byte
{
    Policy = 1,
    SetTakeover = 2,
    ReclaimControl = 3,
    ProxyChoice = 4,
    ProxyEventOption = 5,
    ProxyRestSiteOption = 6
}

// Host-authoritative proxy control wire message.
// ShouldBroadcast is false so clients can never relay proxy commands to peers;
// only the host broadcasts Policy / SetTakeover / Proxy* via NetHostGameService.SendMessage.
internal sealed class LanProxyMessage : INetMessage
{
    internal const byte CurrentVersion = 1;
    internal const byte FlagPrimary = 1 << 0; // Policy: Enabled | SetTakeover: Active | Event: Shared | RestSite: Skip

    public byte Version = CurrentVersion;
    public LanProxyOp Op;
    public ulong TargetPlayerId;
    public uint ChoiceId;
    public int OptionIndex;
    public uint PageIndex;
    public byte Flags;
    public bool HasChoiceResult;
    public NetPlayerChoiceResult ChoiceResult;
    public bool Valid = true;

    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte(Version);
        writer.WriteByte((byte)Op);
        writer.WriteULong(TargetPlayerId);
        writer.WriteUInt(ChoiceId);
        writer.WriteInt(OptionIndex);
        writer.WriteUInt(PageIndex);
        writer.WriteByte(Flags);
        bool writeChoice = Op == LanProxyOp.ProxyChoice && HasChoiceResult;
        writer.WriteByte(writeChoice ? (byte)1 : (byte)0);
        if (writeChoice)
            ChoiceResult.Serialize(writer);
    }

    public void Deserialize(PacketReader reader)
    {
        Valid = false;
        HasChoiceResult = false;
        ChoiceResult = default;
        try
        {
            Version = reader.ReadByte();
            Op = (LanProxyOp)reader.ReadByte();
            TargetPlayerId = reader.ReadULong();
            ChoiceId = reader.ReadUInt();
            OptionIndex = reader.ReadInt();
            PageIndex = reader.ReadUInt();
            Flags = reader.ReadByte();
            byte hasChoice = reader.ReadByte();

            if (Version != CurrentVersion || Op is < LanProxyOp.Policy or > LanProxyOp.ProxyRestSiteOption)
                return;
            if (hasChoice > 1)
                return;
            bool allowSkipSentinel = Op == LanProxyOp.ProxyRestSiteOption && (Flags & FlagPrimary) != 0;
            if (OptionIndex < (allowSkipSentinel ? -1 : 0) || OptionIndex > LanProxyBook.MaxOptionIndex)
                return;
            if (Op != LanProxyOp.Policy && TargetPlayerId == 0)
                return;

            if (Op == LanProxyOp.ProxyChoice)
            {
                if (hasChoice != 1) return;
                var result = new NetPlayerChoiceResult();
                result.Deserialize(reader);
                HasChoiceResult = true;
                ChoiceResult = result;
            }
            else if (hasChoice != 0)
            {
                return;
            }

            Valid = true;
        }
        catch (Exception)
        {
            Valid = false;
            HasChoiceResult = false;
            ChoiceResult = default;
        }
    }
}
