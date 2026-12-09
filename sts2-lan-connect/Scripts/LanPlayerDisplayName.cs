using System.Globalization;
using System.Text;

namespace Sts2LanConnect.Scripts;

internal static class LanPlayerDisplayName
{
    // Keep the existing profile packet layout. Old recipients already strip this
    // control character in Normalize, so they still show the supplied persona normally.
    private const char AutoPersona = '\u001f';

    internal static string Prefer(string? custom, string? steamPersona) =>
        Prefer(custom, null, steamPersona, null);

    internal static string Prefer(string? custom, string? steamAlias, string? steamPersona, string? advertisedPersona)
    {
        string explicitName = Normalize(custom);
        if (explicitName.Length != 0) return explicitName;
        string alias = UsableSteamName(steamAlias);
        if (alias.Length != 0) return alias;
        string localPersona = UsableSteamName(steamPersona);
        return localPersona.Length != 0 ? localPersona : UsableSteamName(advertisedPersona);
    }

    internal static string EncodeProfile(string? custom, string? steamPersona)
    {
        string explicitName = Normalize(custom);
        return explicitName.Length > 0 ? explicitName : AutoPersona + UsableSteamName(steamPersona);
    }

    internal static (string Custom, string Persona) DecodeProfile(string? wireName) =>
        wireName is { Length: > 0 } && wireName[0] == AutoPersona
            ? (string.Empty, UsableSteamName(wireName[1..]))
            : (Normalize(wireName), string.Empty);

    internal static bool TryReadSteamId(string? value, out ulong id)
    {
        if (value is { Length: 17 }
            && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id)
            && id is >= 76561197960265728UL and <= 76561202255233023UL) return true;
        id = 0;
        return false;
    }

    private static string UsableSteamName(string? value)
    {
        string name = Normalize(value);
        return name.Equals("[unknown]", StringComparison.OrdinalIgnoreCase)
            || TryReadSteamId(name, out _) ? string.Empty : name;
    }

    internal static string Normalize(string? value, int maxLength = LanConnectConstants.MaxDisplayNameLength)
    {
        if (string.IsNullOrWhiteSpace(value) || maxLength <= 0) return string.Empty;
        var result = new StringBuilder(Math.Min(value.Length, maxLength));
        Span<char> buffer = stackalloc char[2];
        foreach (Rune rune in value.Trim().EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            if (result.Length + rune.Utf16SequenceLength > maxLength) break;
            int written = rune.EncodeToUtf16(buffer);
            result.Append(buffer[..written]);
        }
        return result.ToString().Trim();
    }
}
