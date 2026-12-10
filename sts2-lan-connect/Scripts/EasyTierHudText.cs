using System;
using System.Globalization;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierHudText
{
    internal static string SteamName(string? value)
    {
        string clean = EasyTierHudIdentity.Clean(value ?? "", 48);
        return clean is "[unknown]" ? "" : clean;
    }

    internal static string Participant(string? alias, string? persona, string? inGame, string hostname)
    {
        foreach (string? name in new[] { alias, persona, inGame })
        {
            string usable = SteamName(name);
            if (usable.Length != 0) return usable;
        }
        return hostname;
    }

    internal static bool ValidDelay(double? ms) => ms is > 0 && double.IsFinite(ms.Value);
    internal static bool ValidLoss(double? ratio) => ratio is >= 0 and <= 1 && double.IsFinite(ratio.Value);

    internal static string Loss(double? ratio) => !ValidLoss(ratio) ? "—" :
        ratio!.Value.ToString("0.0%", CultureInfo.InvariantCulture);

    internal static string RosterQuality(bool local, double? rtt, double? loss)
    {
        if (local) return "本机 · 房主";
        return (ValidDelay(rtt) ? GameDelay(rtt) : "— ms") + " / " + (ValidLoss(loss) ? Loss(loss) : "—%");
    }

    internal static string GameDelay(double? rtt) => !ValidDelay(rtt) ? "—"
            : rtt is >= 1000 ? (rtt.Value / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " s"
            : rtt is >= 100 ? rtt.Value.ToString("0", CultureInfo.InvariantCulture) + " ms"
            : Latency(false, rtt, null);

    internal static string HostSummary(int online, double? rtt, double? loss) =>
        online == 0 ? "房主网络质量 · 等待玩家" :
            $"房主网络质量 · {online} 人连接 · 最高延迟 {GameDelay(rtt)} · 最高丢包 {Loss(loss)}";

    internal static string DockQuality(bool host, int online, double? rtt, double? loss)
    {
        if (host && online == 0) return "等待玩家";
        return host ? $"最高 {GameDelay(rtt)}" : $"房主 {GameDelay(rtt)}  ·  丢包 {Loss(loss)}";
    }

    internal static string Latency(bool local, double? gameMs, double? linkMs)
    {
        if (local) return "本机";
        if (ValidDelay(gameMs))
            return gameMs!.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ms";
        if (ValidDelay(linkMs))
            return linkMs!.Value < 0.01 ? "<0.01 ms" : linkMs.Value.ToString("0.0#", CultureInfo.InvariantCulture) + " ms";
        return "—";
    }
}
