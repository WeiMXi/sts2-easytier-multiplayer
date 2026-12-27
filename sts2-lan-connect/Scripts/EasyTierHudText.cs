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

    internal static string RunRosterQuality(bool hostRow, double? rtt, double? loss) =>
        hostRow
            ? "房主 · " + (ValidDelay(rtt) ? GameDelay(rtt) : "— ms")
            : RosterQuality(false, rtt, loss);

    internal static string LocalDisplayName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "本机" : name;

    internal static bool ShouldUseGameCompact(bool hasFrame, bool isHost, bool hasSnapshot, bool hasHostQualityMap) =>
        hasFrame && (isHost || !hasSnapshot || hasHostQualityMap);

    internal static string CompactFooter(bool useGameCompact, bool isHost, bool hasHostQualityMap) =>
        !useGameCompact
            ? "游戏心跳与直连链路分别标注，未测量显示 —。"
            : !isHost && hasHostQualityMap
                ? "与成员列表使用同一组游戏心跳 RTT；队友数据来自房主上报。"
                : "与成员列表使用同一组游戏心跳 RTT。";

    internal static bool SupportsSteamBackupDisplay(
        bool isLocal, bool isPublic, bool isHost, ulong peerGameId, ulong clientHostNetId) =>
        !isLocal && !isPublic && (isHost || (peerGameId != 0 && peerGameId == clientHostNetId));

    internal static string? HostReportedMiniLink(int hops, uint nextHop, bool managedFirstHop)
    {
        if (hops == 1) return "直连房主";
        if (nextHop != 0 && (managedFirstHop || hops > 1)) return "中继房主";
        return null;
    }

    internal static float ResponsiveWidth(float viewportWidth, float margin, float minWidth, float maxWidth)
    {
        float clampedMax = Math.Max(minWidth, maxWidth);
        if (!float.IsFinite(viewportWidth) || viewportWidth <= 0f) return minWidth;
        return Math.Clamp(viewportWidth - margin, minWidth, clampedMax);
    }

    internal static (float Width, float Height, float X, float Y) ClampCenteredModal(
        float viewportWidth, float viewportHeight, float maxWidth, float maxHeight, float margin = 10f)
    {
        float vw = float.IsFinite(viewportWidth) && viewportWidth > 0f ? viewportWidth : maxWidth + margin * 2f;
        float vh = float.IsFinite(viewportHeight) && viewportHeight > 0f ? viewportHeight : maxHeight + margin * 2f;
        float width = Math.Max(1f, Math.Min(maxWidth, vw - margin * 2f));
        float height = Math.Max(1f, Math.Min(maxHeight, vh - margin * 2f));
        float x = Math.Clamp((vw - width) * 0.5f, margin, Math.Max(margin, vw - width - margin));
        float y = Math.Clamp((vh - height) * 0.5f, margin, Math.Max(margin, vh - height - margin));
        return (width, height, MathF.Round(x), MathF.Round(y));
    }

    internal static (float X, float Y) ClampTooltipAboveOrBelow(
        float anchorX, float anchorY, float anchorWidth, float anchorHeight,
        float cardWidth, float cardHeight,
        float viewportWidth, float viewportHeight,
        float margin = 12f)
    {
        float x = anchorX + (anchorWidth - cardWidth) * 0.5f;
        float y = anchorY - cardHeight - margin;
        if (y < margin) y = anchorY + anchorHeight + margin;
        x = Math.Clamp(x, margin, Math.Max(margin, viewportWidth - cardWidth - margin));
        y = Math.Clamp(y, margin, Math.Max(margin, viewportHeight - cardHeight - margin));
        return (MathF.Round(x), MathF.Round(y));
    }

    internal static string FormatNonNegativeBytes(long bytes) =>
        EasyTierHudPeer.FormatBytes((ulong)Math.Max(0L, bytes));

    internal static (int Count, double Average, double Max) SummarizeDelaySamples(double?[]? points)
    {
        if (points is null || points.Length == 0) return (0, 0, 0);
        int count = 0;
        double sum = 0;
        double max = 0;
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i] is not double ms || !double.IsFinite(ms) || ms < 0) continue;
            count++;
            sum += ms;
            if (ms > max) max = ms;
        }
        return count == 0 ? (0, 0, 0) : (count, sum / count, max);
    }

    internal static double ChartTopMs(double?[]? points) =>
        Math.Max(10.0, SummarizeDelaySamples(points).Max);

    internal static bool TryPlotDelayPoint(
        double? sample, int index, int length, float width, float height, double topMs, out float x, out float y)
    {
        x = 0f;
        y = 0f;
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 6f || height <= 8f ||
            length <= 0 || index < 0 || index >= length ||
            sample is not double ms || !double.IsFinite(ms) || ms < 0 ||
            !double.IsFinite(topMs) || topMs <= 0)
            return false;
        int denom = Math.Max(1, length - 1);
        x = 3f + (width - 6f) * index / denom;
        double ratio = Math.Clamp(ms / topMs, 0.0, 1.0);
        y = height - 4f - (height - 8f) * (float)ratio;
        return float.IsFinite(x) && float.IsFinite(y);
    }

    internal readonly record struct RelicSeatBounds(float X, float Y, float Width, float Height, int Row);

    internal static RelicSeatBounds[] ComputeRelicSeats(int count, float viewportWidth, float viewportHeight)
    {
        if (count <= 0) return [];
        float vw = float.IsFinite(viewportWidth) && viewportWidth > 0f ? viewportWidth : 1920f;
        float vh = float.IsFinite(viewportHeight) && viewportHeight > 0f ? viewportHeight : 1080f;
        var seats = new RelicSeatBounds[count];
        int rows = (count + 5) / 6;
        int columns = (count + rows - 1) / rows;
        float cellWidth = vw * .94f / columns;
        float cellHeight = vh * .82f / rows;
        for (int row = 0, index = 0; row < rows; row++)
        {
            int occupied = count / rows + (row < count % rows ? 1 : 0);
            float width = cellWidth * occupied;
            float startX = (vw - width) / 2f;
            float y = vh * .08f + row * cellHeight;
            float itemWidth = width / occupied;
            for (int column = 0; column < occupied; column++)
                seats[index++] = new RelicSeatBounds(startX + column * itemWidth, y, itemWidth, cellHeight, row);
        }
        return seats;
    }

    internal static (float Width, float Height) ResolvePositiveSize(
        float width, float height, float fallbackWidth, float fallbackHeight, float defaultWidth, float defaultHeight)
    {
        float w = float.IsFinite(width) && width > 0f ? width
            : float.IsFinite(fallbackWidth) && fallbackWidth > 0f ? fallbackWidth : defaultWidth;
        float h = float.IsFinite(height) && height > 0f ? height
            : float.IsFinite(fallbackHeight) && fallbackHeight > 0f ? fallbackHeight : defaultHeight;
        return (w, h);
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
