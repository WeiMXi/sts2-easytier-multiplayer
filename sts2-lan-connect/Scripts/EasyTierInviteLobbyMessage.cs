using System;
using System.Globalization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum EasyTierInviteLobbyKind : byte
{
    Invalid,
    Request,
    Granted,
    Rejected
}

// No EasyTier credentials in game traffic. This message is never broadcast or queued for another scene.
internal sealed class EasyTierInviteLobbyMessage : INetMessage
{
    private const string EmptyToken = "00000000000000000000000000000000";
    internal EasyTierInviteLobbyKind Kind;
    internal ulong Recipient;
    internal ulong HostSteamId;
    internal string Nonce = EmptyToken;
    internal string Ticket = EmptyToken;

    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte((byte)Kind, 8);
        writer.WriteULong(Recipient, 64);
        writer.WriteULong(HostSteamId, 64);
        WriteToken(writer, Nonce);
        WriteToken(writer, Ticket);
    }

    public void Deserialize(PacketReader reader)
    {
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < 392)
        {
            Kind = EasyTierInviteLobbyKind.Invalid;
            Recipient = 0;
            HostSteamId = 0;
            Nonce = EmptyToken;
            Ticket = EmptyToken;
            return;
        }
        Kind = (EasyTierInviteLobbyKind)reader.ReadByte(8);
        Recipient = reader.ReadULong(64);
        HostSteamId = reader.ReadULong(64);
        Nonce = ReadToken(reader);
        Ticket = ReadToken(reader);
    }

    private static void WriteToken(PacketWriter writer, string text)
    {
        if (!EasyTierInviteWire.ValidTicket(text)) throw new ArgumentException("Invalid invite token length or format.");
        writer.WriteULong(ulong.Parse(text.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture), 64);
        writer.WriteULong(ulong.Parse(text.AsSpan(16, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture), 64);
    }

    private static string ReadToken(PacketReader reader) =>
        reader.ReadULong(64).ToString("x16", CultureInfo.InvariantCulture) +
        reader.ReadULong(64).ToString("x16", CultureInfo.InvariantCulture);
}
