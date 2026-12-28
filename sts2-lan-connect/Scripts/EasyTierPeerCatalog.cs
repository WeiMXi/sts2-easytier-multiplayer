using ManagedProof;
using System.IO;
using System.Text.Json;

namespace Sts2LanConnect.Scripts;

internal sealed record EasyTierPublicPeer(string Endpoint, string Label, bool Default = false, bool RelayEligible = true);

// The optional constructor default also applies when older JSON lacks RecoveryGrace.
internal sealed record EasyTierPeerSelection(string[] Enabled, string[] Custom, bool LatencyFirst = false, bool RecoveryGrace = true, bool RedundantGamePackets = false, bool DirectEnabled = true, RoutingMode? Mode = null, PacketPolicy? Packets = null, bool AutoManage = false, bool ExperimentalDirect = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal PacketPolicy EffectivePackets => Packets == PacketPolicy.Extreme ? PacketPolicy.Smart :
        Packets ?? (RedundantGamePackets ? PacketPolicy.DualPath : PacketPolicy.Single);
    [System.Text.Json.Serialization.JsonIgnore]
    internal RoutingMode EffectiveMode => Mode ?? (LatencyFirst ? RoutingMode.LowLatency : RoutingMode.Automatic);
}

internal sealed class EasyTierNodesNotConfiguredException() : InvalidOperationException("未启用 EasyTier 节点。请先选择信任的节点并保存，然后重试。");

internal static class EasyTierPeerCatalog
{
    internal const int MaxEnabled = 16;
    internal const int AutoLimit = 6;
    internal const int MaxCustom = 64;
    internal const int MaxEndpointLength = 320;
    internal const string SourceUrl = "https://ruixuan.online/uptime/easytier";

    // 2026-12-05 snapshot of publicGroupList from the monitor's published status page.
    // No website/control plane entries, redacted-address reconstruction, or background fetches.
    private static readonly IReadOnlyList<EasyTierPublicPeer> Catalog = Array.AsReadOnly<EasyTierPublicPeer>(
    [
        new("tcp://easytier.weiai.org.cn:11010", "福建厦门 · 电信 · 支持中转", true),
        new("tcp://183.230.36.171:11010", "重庆 · 移动 · 支持中转", true),
        new("tcp://et1.fuis.top:11010", "上海 · 火山云 · 支持中转", true),
        new("wss://et.南梁.com", "海外组 · Cloudflare · 支持中转（未标注城市）"),
        new("tcp://225284.xyz:11010", "上海 · 电信 · 支持中转"),
        new("wss://eo.w0m.top", "山东枣庄 · 联通云 / EdgeOne · WSS 443 · 限速中转", true),
        new("tcp://1.14.63.143:11010", "北京 · 腾讯云 · 支持中转", true),
        new("udp://et.basd1.de:11010", "社区备选 · BGP · 支持中转"),
        new("https://et-public.lctn.top/", "云南 · 联通 · HTTPS 发现 · 限速中转"),
        new("wss://et.chinokou.cn", "国内组 · EdgeOne 全球可用区 · WSS 443 · 限速中转"),
        new("tcp://et-cn-02.kivotos.online:11010", "浙江杭州 · 阿里云 · 限速中转"),
        new("tcp://net.vpspersonxu.xyz:11010", "浙江杭州 · 阿里云 · 不提供中转", RelayEligible: false),
        new("wss://et.w0m.top", "浙江杭州 · 阿里云 ESA · 不提供中转", RelayEligible: false),
        new("wss://bja-etpbc.teleseon.cn", "北京 · 火山云 / 阿里云 ESA · 不提供中转", RelayEligible: false),
        new("tcp://et.sumnight.top:11010", "上海 · BGP · 限速中转"),
        new("txt://net.qicwken.top", "江西南昌 · 电信 · 支持中转"),
        new("udp://us01.225284.xyz:11010", "海外组 · 页面同时标注云南电信 · 支持中转"),
        new("tcp://public.easytier.cn:11010", "此前随包的公共入口（附加备选）")
    ]);

    internal static IReadOnlyList<EasyTierPublicPeer> Public => Catalog;
    internal static string[] Defaults => Catalog.Where(p => p.RelayEligible).Select(p => p.Endpoint).ToArray();
    internal static readonly HashSet<string> Bootstrap = Catalog.Where(p => p.Default).Select(p => Key(p.Endpoint)).ToHashSet();
    private static readonly HashSet<string> ManualOnly = Catalog.Where(p => !p.RelayEligible).Select(p => Key(p.Endpoint)).ToHashSet();
    internal static bool AutoEligible(string endpoint) => !ManualOnly.Contains(Key(endpoint));

    // The persisted allowlist is authoritative, including an intentionally empty pool.
    // Even nested discovery must not reintroduce an unchecked known endpoint.
    internal static Func<Uri,bool> DiscoveryFilter(IEnumerable<string> enabled, IEnumerable<string> custom)
    {
        var blocked=Catalog.Select(p=>p.Endpoint).Concat(custom).Select(Key).ToHashSet(StringComparer.Ordinal);
        blocked.ExceptWith(enabled.Select(Key));
        return uri => !blocked.Contains(Key(uri.AbsoluteUri));
    }

    private static readonly string[] LegacyDefaults =
    [
        "tcp://public.easytier.cn:11010",
        "tcp://225284.xyz:11010",
        "tcp://easytier.weiai.org.cn:11010",
        "tcp://et.sumnight.top:11010"
    ];

    // Previous stock package file, distinct from user-saved JSON choices.
    private static readonly string[] Stock012 =
    [
        "tcp://easytier.weiai.org.cn:11010",
        "tcp://183.230.36.171:11010",
        "udp://et.basd1.de:11010",
        "wss://et.南梁.com"
    ];

    // 0.1.13–0.1.16 had the same four stock bootstrap URLs.
    private static readonly string[] Stock013To016 =
    [
        "tcp://easytier.weiai.org.cn:11010",
        "tcp://183.230.36.171:11010",
        "tcp://et1.fuis.top:11010",
        "wss://et.南梁.com"
    ];

    // Recognize 0.1.17 stock without overriding a saved selection.
    private static readonly string[] Stock017 = [.. Stock013To016, "https://et-public.lctn.top/"];

    internal static bool TryEndpoint(string? raw, out string endpoint)
    {
        endpoint = raw?.Trim() ?? "";
        if (endpoint.Length is 0 or > MaxEndpointLength || endpoint.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || endpoint.IndexOfAny(['\\', '*', '@', '?', '#']) >= 0
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || uri.Port is 0 or > 65535) return false;
        // Uri.TryCreate can accept an IDN whose ASCII conversion later fails.
        try { if (uri.IdnHost.Length == 0) return false; }
        catch (UriFormatException) { return false; }
        return uri.Scheme switch
        {
            "tcp" or "udp" or "ws" or "wss" => ManagedProof.RelayDiscovery.Direct(uri, configured: true),
            "txt" or "srv" => uri.Port == -1 && uri.HostNameType == UriHostNameType.Dns && uri.AbsolutePath is "" or "/",
            "https" => uri.Port > 0,
            _ => false
        };
    }

    internal static string Key(string validEndpoint)
    {
        var uri = new Uri(validEndpoint);
        string path = uri.AbsolutePath is "" or "/" ? "/" : uri.AbsolutePath;
        return $"{uri.Scheme}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}{path}";
    }

    private const string Settings = "workshop-nodes.json";
    private const int Limit = 128 * 1024;

    internal static EasyTierPeerSelection LoadCurrent()
    {
        var json = WorkshopStorage.Read(Settings, Limit);
        return json is null ? new(Defaults, [], Packets: PacketPolicy.Smart, AutoManage:true) : Validate(
            JsonSerializer.Deserialize<EasyTierPeerSelection>(json) ?? throw new JsonException());
    }

    internal static void SaveCurrent(EasyTierPeerSelection selection) =>
        WorkshopStorage.Write(Settings, JsonSerializer.Serialize(Validate(selection)), Limit);

    internal static EasyTierPeerSelection Validate(EasyTierPeerSelection selection)
    {
        if (selection.Enabled is null || selection.Custom is null)
            throw new InvalidOperationException("节点设置文件不完整。");
        string[] enabled = ValidEndpoints(selection.Enabled);
        if (selection.AutoManage) enabled=enabled.Where(AutoEligible).ToArray();
        if (enabled.Length > MaxEnabled)
            throw new InvalidOperationException($"最多可启用 {MaxEnabled} 个节点。");
        string[] custom = UnknownNodes(ValidEndpoints(selection.Custom).Concat(enabled));
        if (custom.Length > MaxCustom)
            throw new InvalidOperationException($"最多可保存 {MaxCustom} 个自定义节点。");
        if (!Enum.IsDefined(selection.EffectivePackets)) throw new InvalidOperationException("发包策略无效。");
        if (!Enum.IsDefined(selection.EffectiveMode)) throw new InvalidOperationException("路径策略无效。");
        return selection with { Enabled = enabled, Custom = custom };
    }

    private static string[] UnknownNodes(IEnumerable<string> input)
    {
        var builtIn = Catalog.Select(p => Key(p.Endpoint)).ToHashSet(StringComparer.Ordinal);
        return input.DistinctBy(Key, StringComparer.Ordinal).Where(endpoint => !builtIn.Contains(Key(endpoint))).ToArray();
    }

    private static string[] ValidEndpoints(IEnumerable<string> input)
    {
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string value in input)
        {
            if (!TryEndpoint(value, out string endpoint))
                throw new InvalidOperationException("节点地址无效。支持 tcp、udp、wss、https、txt 和 srv（ws 仅限本机回环地址）。");
            if (seen.Add(Key(endpoint))) output.Add(endpoint);
        }
        return output.ToArray();
    }


}
