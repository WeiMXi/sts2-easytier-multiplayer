using Godot;

namespace Sts2LanConnect.Scripts;

internal static class RunNetworkAwardCatalog
{
    internal static string Title(RunNetworkAward award) => award switch
    {
        RunNetworkAward.Fastest => "6G时代",
        RunNetworkAward.Slowest => "天翼3G太快啦",
        RunNetworkAward.MostLoss => "失去同步",
        RunNetworkAward.LeastLoss => "顺丰快递",
        RunNetworkAward.MostSwitches => "左右横跳",
        RunNetworkAward.MostDisconnects => "飞行模式",
        RunNetworkAward.DisconnectRecord => "掉线记录",
        RunNetworkAward.PerfectAttendance => "全勤",
        RunNetworkAward.MostTraffic => "极奢",
        RunNetworkAward.LeastTraffic => "尚俭",
        RunNetworkAward.FewestHops => "直来直去",
        RunNetworkAward.MostHops => "拐弯抹角",
        RunNetworkAward.NoSwitches => "始终如一",
        _ => "四海联机",
    };

    internal static string Description(RunNetworkAward award) => award switch
    {
        RunNetworkAward.Fastest => "在多人游戏中，本局平均网络延迟最低。",
        RunNetworkAward.Slowest => "在多人游戏中，本局平均网络延迟最高。",
        RunNetworkAward.MostLoss => "在多人游戏中，本局累计丢包率最高。",
        RunNetworkAward.LeastLoss => "在多人游戏中，本局累计丢包率最低。",
        RunNetworkAward.MostSwitches => "在多人游戏中，本局线路切换次数最多。",
        RunNetworkAward.MostDisconnects => "本局意外掉线次数最多（含并列）。",
        RunNetworkAward.DisconnectRecord => "本局意外掉线的累计次数。",
        RunNetworkAward.PerfectAttendance => "在多人游戏中，全程在线没有意外掉线。",
        RunNetworkAward.MostTraffic => "在多人游戏中，本局联机流量消耗最多。",
        RunNetworkAward.LeastTraffic => "在多人游戏中，本局联机流量消耗最少。",
        RunNetworkAward.FewestHops => "在多人游戏中，本局平均中继跳数最少。",
        RunNetworkAward.MostHops => "在多人游戏中，本局平均中继跳数最多。",
        RunNetworkAward.NoSwitches => "在多人游戏中，全程稳定未切换过线路。",
        _ => "",
    };

    internal static Color AccentColor(RunNetworkAward award) => award switch
    {
        RunNetworkAward.Fastest or RunNetworkAward.LeastLoss or RunNetworkAward.PerfectAttendance
            or RunNetworkAward.FewestHops or RunNetworkAward.NoSwitches => new Color("#3bf0e4"),
        RunNetworkAward.MostTraffic or RunNetworkAward.LeastTraffic => new Color("#f3cf68"),
        _ => new Color("#ff6b93"),
    };
}

internal static class RunNetworkAwardIcons
{
    private const int Cell=72;
    private static Texture2D? _sheet;
    private static readonly Dictionary<RunNetworkAward, Texture2D> Slices = new();

    internal static Texture2D? Get(RunNetworkAward award)
    {
        if (Slices.TryGetValue(award,out var region)) return region;
        int index = award switch
        {
            RunNetworkAward.Fastest => 0, RunNetworkAward.Slowest => 1,
            RunNetworkAward.MostLoss => 2, RunNetworkAward.LeastLoss => 3,
            RunNetworkAward.MostSwitches => 4, RunNetworkAward.MostDisconnects or RunNetworkAward.DisconnectRecord => 5,
            RunNetworkAward.PerfectAttendance => 6, RunNetworkAward.MostTraffic => 7,
            RunNetworkAward.LeastTraffic => 8, RunNetworkAward.FewestHops => 9,
            RunNetworkAward.MostHops => 10, RunNetworkAward.NoSwitches => 11, _ => -1
        };
        if (index < 0) return null;
        _sheet ??= Load();
        if (_sheet is null) return null;
        return Slices[award] = new AtlasTexture
        {
            Atlas = _sheet,
            Region = new Rect2(index%6*Cell,index/6*Cell,Cell,Cell),
            FilterClip = true
        };
    }

    private static Texture2D? Load()
    {
        try
        {
            const string path = "network-awards.png";
            if (!WorkshopStorage.Data.PackFileExists(path)) return null;
            if (WorkshopStorage.Data.ReadPackBytes(path) is not { } bytes) return null;
            using var image = new Image();
            return image.LoadPngFromBuffer(bytes) == Error.Ok &&
                image.GetWidth() == 6*Cell && image.GetHeight() == 2*Cell
                ? ImageTexture.CreateFromImage(image) : null;
        }
        catch (System.IO.IOException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
