using System;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum LanLoanOp : byte
{
    Policy = 1,
    Request = 2,
    Respond = 3,
    Commit = 4,
    Reject = 5
}

internal sealed class LanLoanMessage : INetMessage
{
    internal const byte CurrentVersion = 1;
    internal const byte FlagPrimary = 1 << 0;   // Policy: Enabled | Respond: Accepted | Commit: TaxCurseEnabled
    internal const byte FlagSecondary = 1 << 1; // Policy: TaxCurseEnabled
    private const int MaxReasonLength = 128;

    public byte Version = CurrentVersion;
    public LanLoanOp Op;
    public ulong RequestId;
    public ulong BorrowerNetId;
    public ulong LenderNetId;
    public int Amount;
    public int TaxTotal;
    public byte Flags;
    public string Reason = string.Empty;
    public bool Valid = true;

    public bool ShouldBroadcast => true;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte(Version);
        writer.WriteByte((byte)Op);
        writer.WriteULong(RequestId);
        writer.WriteULong(BorrowerNetId);
        writer.WriteULong(LenderNetId);
        writer.WriteInt(Amount);
        writer.WriteInt(TaxTotal);
        writer.WriteByte(Flags);
        writer.WriteString(Cap(Reason, MaxReasonLength));
    }

    public void Deserialize(PacketReader reader)
    {
        Valid = false;
        Reason = string.Empty;
        try
        {
            Version = reader.ReadByte();
            Op = (LanLoanOp)reader.ReadByte();
            RequestId = reader.ReadULong();
            BorrowerNetId = reader.ReadULong();
            LenderNetId = reader.ReadULong();
            Amount = reader.ReadInt();
            TaxTotal = reader.ReadInt();
            Flags = reader.ReadByte();
            Reason = Cap(reader.ReadString(), MaxReasonLength);

            if (Version != CurrentVersion || Op is < LanLoanOp.Policy or > LanLoanOp.Reject)
                return;
            if (Amount < 0 || Amount > LanLoanBook.MaxLoanAmount ||
                TaxTotal < 0 || TaxTotal > LanLoanBook.CalculateTaxTotal(LanLoanBook.MaxLoanAmount))
                return;
            Valid = true;
        }
        catch (Exception)
        {
            Valid = false;
            Reason = string.Empty;
        }
    }

    private static string Cap(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Length <= maxLength) return value;
        int length = maxLength;
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }
}
