using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sts2LanConnect.Scripts;

internal sealed record EasyTierRoom(string Name, string Secret)
{
    internal const string HostIp = "10.0.0.1";
    private const string Prefix = "sts2et1";
    internal string? RelayKey { get; set; }
    internal string? BackupKey { get; set; }
    internal bool BondSingle { get; set; }
    internal string? ExtraKeys { get; set; }
    internal string[] RelayKeys=>new[]{RelayKey,BackupKey}.OfType<string>()
        .Concat(ExtraKeys?.Split('.')??[]).ToArray();
    internal string EncodedRelayKey => RelayKey ?? "";

    internal static EasyTierRoom Create() => new(
        "sts2-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant());

    public override string ToString() => "EasyTier room (credentials hidden)";

    // For matching host/guest diagnostics only. Not a credential or a join token.
    internal string CheckTag() => Convert.ToHexString(
        HMACSHA256.HashData(Convert.FromHexString(Secret),
            Encoding.ASCII.GetBytes("sts2-easytier-room-check-v1:" + Name)).AsSpan(0, 5));

    internal string Encode() => RelayKey is null ? $"{Prefix}.{Name}.{Secret}"
        : BackupKey is null ? $"sts2et{(BondSingle?5:2)}.{Name}.{Secret}.{RelayKey}"
        : ExtraKeys is null ? $"sts2et3.{Name}.{Secret}.{RelayKey}.{BackupKey}"
        : $"sts2et{(RelayKeys.Length > 4 ? 6 : 4)}.{Name}.{Secret}.{RelayKey}.{BackupKey}.{ExtraKeys}";

    internal const int MaxPastedCodeLength = EasyTierInviteWire.MaxRoomCodeChars;
    private const string CodePattern = @"(?:sts2et1\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})|sts2et2\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16})|sts2et3\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16})\.([a-f0-9]{16})|sts2et4\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16}(?:\.[a-f0-9]{16}){2,3})|sts2et5\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16})|sts2et6\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16}(?:\.[a-f0-9]{16}){4,}))";
    private static readonly Regex WholeCode = new(@"\A" + CodePattern + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedCode = new(@"(?<![a-z0-9._-])" + CodePattern + @"(?![a-z0-9_-]|\.[a-z0-9._-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex CheckNumber = new(@"\A[0-9a-f]{10}\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static EasyTierRoom Decode(string? text)
    {
        text ??= string.Empty;
        if (text.Length > MaxPastedCodeLength)
            throw new InvalidOperationException("粘贴的文字太长。请只复制房主的完整房间码。");

        // Undo common chat/paste formatting without guessing or accepting
        // missing credential characters. This does not change the wire format.
        var clean = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\u200B' or '\u2060' or '\uFEFF') continue;
            clean.Append(c switch
            {
                '．' => '.', '－' => '-',
                >= '０' and <= '９' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' => (char)(c - 0xFEE0),
                _ => c
            });
        }

        string code = clean.ToString().Trim();
        if (code.Length == 0)
            throw new InvalidOperationException("没读到房间码。请让房主点「复制完整房间码」，再重新复制并粘贴。");
        if (CheckNumber.IsMatch(code))
            throw new InvalidOperationException("这 10 位是房间核对号，不能加入。请让房主点「复制完整房间码」，发送完整房间码。");

        string alone = code.Trim(' ', '\r', '\n', '\t', '`', '"', '\'', '“', '”', '‘', '’', '「', '」');
        string compact = string.Concat(alone.Where(c => !char.IsWhiteSpace(c)));
        Match match = WholeCode.Match(compact);
        if (!match.Success)
        {
            MatchCollection embedded = EmbeddedCode.Matches(code);
            if (embedded.Count > 1)
                throw new InvalidOperationException("这段文字里有多个房间码。请只粘贴房主当前发的那个。");
            if (embedded.Count == 1) match = embedded[0];
        }

        if (!match.Success)
            throw new InvalidOperationException("没识别到完整房间码。请重新复制房主发的、完整房间码；不要只复制房间核对号。");
        if(match.Groups[15].Success)
            return new EasyTierRoom("sts2-"+match.Groups[13].Value.ToLowerInvariant(),match.Groups[14].Value.ToLowerInvariant())
                {RelayKey=match.Groups[15].Value.ToLowerInvariant(),BondSingle=true};
        if (match.Groups[12].Success || match.Groups[18].Success)
        {
            int i = match.Groups[18].Success ? 16 : 10;
            if (match.Groups[0].Length > MaxPastedCodeLength)
                throw new InvalidOperationException("房间码太长。");
            string[] keys = match.Groups[i + 2].Value.ToLowerInvariant().Split('.');
            if (keys.Distinct().Count() != keys.Length)
                throw new InvalidOperationException("房间码的节点重复。");
            return new EasyTierRoom("sts2-" + match.Groups[i].Value.ToLowerInvariant(),
                match.Groups[i + 1].Value.ToLowerInvariant())
                { RelayKey = keys[0], BackupKey = keys[1], ExtraKeys = string.Join(".", keys.Skip(2)) };
        }
        if (match.Groups[9].Success)
        {
            string primary=match.Groups[8].Value.ToLowerInvariant(), backup=match.Groups[9].Value.ToLowerInvariant();
            if(primary==backup) throw new InvalidOperationException("房间码的主备节点重复。");
            return new EasyTierRoom("sts2-"+match.Groups[6].Value.ToLowerInvariant(),match.Groups[7].Value.ToLowerInvariant())
                {RelayKey=primary,BackupKey=backup};
        }
        return match.Groups[5].Success ? new EasyTierRoom("sts2-" + match.Groups[3].Value.ToLowerInvariant(),
            match.Groups[4].Value.ToLowerInvariant()) { RelayKey = match.Groups[5].Value.ToLowerInvariant() }
            : new EasyTierRoom("sts2-" + match.Groups[1].Value.ToLowerInvariant(),match.Groups[2].Value.ToLowerInvariant());
    }
}
