using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum LobbyCharacterAssignmentKind : byte
{
    Options = 1, Request = 2, Applied = 3, Declined = 4
}

// Connection-local; never relayed. Player authority comes from the actual
// native ENet sender and connection, not any payload player identifier.
internal sealed class LanLobbyCharacterAssignmentMessage : INetMessage
{
    internal const byte AllCharacters = 0b00111111;
    internal LobbyCharacterAssignmentKind Kind;
    internal ulong Recipient;
    internal ulong Nonce;
    internal byte Choices;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    internal bool ValidFor(ulong recipient)
    {
        if (recipient == 0 || Recipient != recipient || (Choices & ~AllCharacters) != 0) return false;
        return Kind switch
        {
            LobbyCharacterAssignmentKind.Options => Nonce == 0,
            LobbyCharacterAssignmentKind.Request or LobbyCharacterAssignmentKind.Applied or LobbyCharacterAssignmentKind.Declined
                => Nonce != 0 && IsSingleChoice(Choices),
            _ => false
        };
    }

    internal static bool IsSingleChoice(byte choice) =>
        choice != 0 && (choice & ~AllCharacters) == 0 && (choice & (choice - 1)) == 0;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte((byte)Kind, 8);
        writer.WriteULong(Recipient, 64);
        writer.WriteULong(Nonce, 64);
        writer.WriteByte(Choices, 8);
    }

    public void Deserialize(PacketReader reader)
    {
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < 144)
        {
            Kind = 0; Recipient = 0; Nonce = 0; Choices = 0;
            return;
        }
        Kind = (LobbyCharacterAssignmentKind)reader.ReadByte(8);
        Recipient = reader.ReadULong(64);
        Nonce = reader.ReadULong(64);
        Choices = reader.ReadByte(8);
    }
}
