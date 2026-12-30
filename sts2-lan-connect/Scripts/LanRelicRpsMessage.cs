using System;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

internal enum LanRelicRpsOp : byte
{
    Policy = 1,
    RoundPrompt = 2,
    SubmitMove = 3,
    RoundReveal = 4,
    Commit = 5,
    Cancel = 6
}

internal sealed class LanRelicRpsMessage : INetMessage
{
    internal const byte CurrentVersion = 1;
    internal const byte FlagPrimary = 1 << 0;   // Policy: Enabled | RoundReveal: IsTie
    internal const byte FlagSecondary = 1 << 1; // RoundReveal: WasAutoTiebreak

    public byte Version = CurrentVersion;
    public LanRelicRpsOp Op;
    public byte Flags;
    public ulong BattleId;
    public int TreasureRound;
    public byte ContestIndex;
    public byte TotalContests;
    public byte RelicIndex;
    public byte FightRound;
    public int RemainingMs;
    public LanRelicRpsMove Move;
    public ulong WinnerNetId;
    public ushort ActiveMask;
    public ushort SubmittedMask;
    public ulong[] PlayerIds = [];
    public LanRelicRpsMove[] RevealedMoves = [];
    public LanRelicRpsFightRecord[] Fights = [];
    public bool Valid = true;

    // Anti-cheat & host authority: clients send SubmitMove only to host;
    // host explicitly broadcasts Policy / RoundPrompt / RoundReveal / Commit / Cancel.
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte(Version);
        writer.WriteByte((byte)Op);
        writer.WriteByte(Flags);

        switch (Op)
        {
            case LanRelicRpsOp.Policy:
                break;

            case LanRelicRpsOp.Cancel:
                writer.WriteULong(BattleId);
                writer.WriteInt(TreasureRound);
                break;

            case LanRelicRpsOp.SubmitMove:
                writer.WriteULong(BattleId);
                writer.WriteInt(TreasureRound);
                writer.WriteByte(ContestIndex);
                writer.WriteByte(FightRound);
                writer.WriteByte((byte)Move);
                break;

            case LanRelicRpsOp.RoundPrompt:
                writer.WriteULong(BattleId);
                writer.WriteInt(TreasureRound);
                writer.WriteByte(ContestIndex);
                writer.WriteByte(TotalContests);
                writer.WriteByte(RelicIndex);
                writer.WriteByte(FightRound);
                writer.WriteInt(Math.Clamp(RemainingMs, 0, LanRelicRpsRules.MaxRemainingMs));
                writer.WriteUShort(ActiveMask);
                writer.WriteUShort(SubmittedMask);
                WritePlayerIds(writer, PlayerIds);
                break;

            case LanRelicRpsOp.RoundReveal:
                writer.WriteULong(BattleId);
                writer.WriteInt(TreasureRound);
                writer.WriteByte(ContestIndex);
                writer.WriteByte(TotalContests);
                writer.WriteByte(RelicIndex);
                writer.WriteByte(FightRound);
                writer.WriteInt(Math.Clamp(RemainingMs, 0, LanRelicRpsRules.MaxRemainingMs));
                writer.WriteULong(WinnerNetId);
                WritePlayerIds(writer, PlayerIds);
                for (int i = 0; i < PlayerIds.Length && i < LanRelicRpsRules.MaxPlayers; i++)
                {
                    LanRelicRpsMove m = i < RevealedMoves.Length ? RevealedMoves[i] : LanRelicRpsMove.None;
                    writer.WriteByte((byte)m);
                }
                break;

            case LanRelicRpsOp.Commit:
                writer.WriteULong(BattleId);
                writer.WriteInt(TreasureRound);
                int fightCount = Math.Min(Fights.Length, LanRelicRpsRules.MaxContests);
                writer.WriteByte((byte)fightCount);
                for (int f = 0; f < fightCount; f++)
                {
                    LanRelicRpsFightRecord fight = Fights[f];
                    writer.WriteByte((byte)Math.Clamp(fight.RelicIndex, 0, LanRelicRpsRules.MaxRelicIndex));
                    writer.WriteULong(fight.WinnerNetId);
                    WritePlayerIds(writer, fight.PlayerIds);
                    int roundCount = Math.Min(fight.Rounds.Length, LanRelicRpsRules.MaxRoundsPerFight);
                    writer.WriteByte((byte)roundCount);
                    int playerCount = Math.Min(fight.PlayerIds.Length, LanRelicRpsRules.MaxPlayers);
                    for (int r = 0; r < roundCount; r++)
                    {
                        LanRelicRpsMove[] roundMoves = fight.Rounds[r].Moves;
                        for (int p = 0; p < playerCount; p++)
                        {
                            LanRelicRpsMove m = p < roundMoves.Length ? roundMoves[p] : LanRelicRpsMove.None;
                            writer.WriteByte((byte)m);
                        }
                    }
                }
                break;
        }
    }

    public void Deserialize(PacketReader reader)
    {
        Valid = false;
        BattleId = 0;
        TreasureRound = 0;
        ContestIndex = 0;
        TotalContests = 0;
        RelicIndex = 0;
        FightRound = 0;
        RemainingMs = 0;
        Move = LanRelicRpsMove.None;
        WinnerNetId = 0;
        ActiveMask = 0;
        SubmittedMask = 0;
        PlayerIds = [];
        RevealedMoves = [];
        Fights = [];

        try
        {
            Version = reader.ReadByte();
            Op = (LanRelicRpsOp)reader.ReadByte();
            Flags = reader.ReadByte();

            if (Version != CurrentVersion || Op is < LanRelicRpsOp.Policy or > LanRelicRpsOp.Cancel)
                return;

            switch (Op)
            {
                case LanRelicRpsOp.Policy:
                    Valid = true;
                    return;

                case LanRelicRpsOp.Cancel:
                    BattleId = reader.ReadULong();
                    TreasureRound = reader.ReadInt();
                    if (TreasureRound is < 0 or > 16) return;
                    Valid = true;
                    return;

                case LanRelicRpsOp.SubmitMove:
                    BattleId = reader.ReadULong();
                    TreasureRound = reader.ReadInt();
                    ContestIndex = reader.ReadByte();
                    FightRound = reader.ReadByte();
                    Move = (LanRelicRpsMove)reader.ReadByte();
                    if (BattleId == 0 || TreasureRound is < 0 or > 16) return;
                    if (ContestIndex >= LanRelicRpsRules.MaxContests || FightRound >= LanRelicRpsRules.MaxRoundsPerFight) return;
                    if (!LanRelicRpsRules.IsValidPlayableMove(Move)) return;
                    Valid = true;
                    return;

                case LanRelicRpsOp.RoundPrompt:
                    BattleId = reader.ReadULong();
                    TreasureRound = reader.ReadInt();
                    ContestIndex = reader.ReadByte();
                    TotalContests = reader.ReadByte();
                    RelicIndex = reader.ReadByte();
                    FightRound = reader.ReadByte();
                    RemainingMs = reader.ReadInt();
                    ActiveMask = reader.ReadUShort();
                    SubmittedMask = reader.ReadUShort();
                    if (!TryReadPlayerIds(reader, minCount: 2, out PlayerIds)) return;
                    if (!ValidateCommonHeader(BattleId, TreasureRound, ContestIndex, TotalContests, RelicIndex, FightRound, RemainingMs))
                        return;
                    Valid = true;
                    return;

                case LanRelicRpsOp.RoundReveal:
                    BattleId = reader.ReadULong();
                    TreasureRound = reader.ReadInt();
                    ContestIndex = reader.ReadByte();
                    TotalContests = reader.ReadByte();
                    RelicIndex = reader.ReadByte();
                    FightRound = reader.ReadByte();
                    RemainingMs = reader.ReadInt();
                    WinnerNetId = reader.ReadULong();
                    if (!TryReadPlayerIds(reader, minCount: 2, out PlayerIds)) return;
                    if (!ValidateCommonHeader(BattleId, TreasureRound, ContestIndex, TotalContests, RelicIndex, FightRound, RemainingMs))
                        return;
                    var revealed = new LanRelicRpsMove[PlayerIds.Length];
                    for (int i = 0; i < revealed.Length; i++)
                    {
                        var m = (LanRelicRpsMove)reader.ReadByte();
                        if (!LanRelicRpsRules.IsValidWireMove(m)) return;
                        revealed[i] = m;
                    }
                    RevealedMoves = revealed;
                    Valid = true;
                    return;

                case LanRelicRpsOp.Commit:
                    BattleId = reader.ReadULong();
                    TreasureRound = reader.ReadInt();
                    if (BattleId == 0 || TreasureRound is < 0 or > 16) return;
                    int fightCount = reader.ReadByte();
                    if (fightCount is < 1 or > LanRelicRpsRules.MaxContests) return;
                    var fights = new LanRelicRpsFightRecord[fightCount];
                    for (int f = 0; f < fightCount; f++)
                    {
                        int relicIdx = reader.ReadByte();
                        if (relicIdx > LanRelicRpsRules.MaxRelicIndex) return;
                        ulong winnerId = reader.ReadULong();
                        if (winnerId == 0) return;
                        if (!TryReadPlayerIds(reader, minCount: 2, out ulong[] pids)) return;
                        int roundCount = reader.ReadByte();
                        if (roundCount is < 1 or > LanRelicRpsRules.MaxRoundsPerFight) return;
                        var rounds = new LanRelicRpsRoundRecord[roundCount];
                        for (int r = 0; r < roundCount; r++)
                        {
                            var rMoves = new LanRelicRpsMove[pids.Length];
                            for (int p = 0; p < pids.Length; p++)
                            {
                                var m = (LanRelicRpsMove)reader.ReadByte();
                                if (!LanRelicRpsRules.IsValidWireMove(m)) return;
                                rMoves[p] = m;
                            }
                            rounds[r] = new LanRelicRpsRoundRecord(rMoves);
                        }
                        fights[f] = new LanRelicRpsFightRecord(relicIdx, pids, rounds, winnerId);
                    }
                    Fights = fights;
                    Valid = true;
                    return;
            }
        }
        catch (Exception)
        {
            Valid = false;
            PlayerIds = [];
            RevealedMoves = [];
            Fights = [];
        }
    }

    private static bool ValidateCommonHeader(
        ulong battleId, int treasureRound, byte contestIndex, byte totalContests, byte relicIndex, byte fightRound, int remainingMs) =>
        battleId != 0 &&
        treasureRound is >= 0 and <= 16 &&
        totalContests is >= 1 and <= LanRelicRpsRules.MaxContests &&
        contestIndex < totalContests &&
        relicIndex <= LanRelicRpsRules.MaxRelicIndex &&
        fightRound < LanRelicRpsRules.MaxRoundsPerFight &&
        remainingMs is >= 0 and <= LanRelicRpsRules.MaxRemainingMs;

    private static void WritePlayerIds(PacketWriter writer, ulong[] playerIds)
    {
        int count = Math.Min(playerIds.Length, LanRelicRpsRules.MaxPlayers);
        writer.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
            writer.WriteULong(playerIds[i]);
    }

    private static bool TryReadPlayerIds(PacketReader reader, int minCount, out ulong[] playerIds)
    {
        playerIds = [];
        int count = reader.ReadByte();
        if (count < minCount || count > LanRelicRpsRules.MaxPlayers)
            return false;
        var ids = new ulong[count];
        for (int i = 0; i < count; i++)
        {
            ulong id = reader.ReadULong();
            if (id == 0) return false;
            for (int j = 0; j < i; j++)
            {
                if (ids[j] == id) return false;
            }
            ids[i] = id;
        }
        playerIds = ids;
        return true;
    }
}
