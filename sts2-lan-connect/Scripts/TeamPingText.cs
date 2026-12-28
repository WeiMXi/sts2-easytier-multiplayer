using System.Globalization;
using System.Text;

namespace Sts2LanConnect.Scripts;

internal sealed record TeamPingOptions(string First = "集火这里", string Second = "注意防守",
    string Third = "等我一下", string Fourth = "走这条路", bool ShowMarkers = true)
{
    internal const int Limit = 20;
    internal TeamPingOptions Clean()
    {
        var defaults = new TeamPingOptions();
        static string Phrase(string? value, string fallback)
        {
            string text = value?.Trim() ?? "";
            return Valid(text) ? text : fallback;
        }
        return new(Phrase(First, defaults.First), Phrase(Second, defaults.Second),
            Phrase(Third, defaults.Third), Phrase(Fourth, defaults.Fourth), ShowMarkers);
    }

    internal static bool Valid(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > Limit * 2) return false;
        int count = 0;
        foreach (var rune in text.EnumerateRunes())
            if (++count > Limit || Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029
                or >= 0x202a and <= 0x202e or >= 0x2066 and <= 0x2069) return false;
        return true;
    }
}

// Plain chat stays readable on peers without marker rendering.
internal readonly record struct TeamPingText(string Phrase, int X = -1, int Y = -1)
{
    internal string Encode() => X < 0 ? $"【Ping】 {Phrase}" :
        FormattableString.Invariant($"【Ping {X}%,{Y}%】 {Phrase}");

    internal static bool TryRead(string text, out TeamPingText ping)
    {
        ping = default;
        if (!text.StartsWith("【Ping", StringComparison.Ordinal)) return false;
        int end = text.IndexOf("】 ", StringComparison.Ordinal);
        if (end < 5 || end > 15) return false;
        string phrase = text[(end + 2)..];
        if (!TeamPingOptions.Valid(phrase)) return false;
        if (end == 5) { ping = new(phrase); return true; }
        if (text[5] != ' ') return false;
        var parts = text[6..end].Split(',');
        static bool Percent(string value, out int number)
        {
            number = -1;
            return value.Length is >= 2 and <= 4 && value.EndsWith('%') &&
                int.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out number) && number is >= 0 and <= 100;
        }
        if (parts.Length != 2 || !Percent(parts[0], out int x) || !Percent(parts[1], out int y)) return false;
        ping = new(phrase, x, y);
        return true;
    }
}
