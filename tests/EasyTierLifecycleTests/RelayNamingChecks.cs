using ManagedProof;
using Sts2LanConnect.Scripts;

internal static class RelayNamingChecks
{
    internal static void Run()
    {
        var shanghai = new RelayDiscovery.Endpoint(new Uri("tcp://et1.fuis.top:11010"), false);
        var beijing = new RelayDiscovery.Endpoint(new Uri("tcp://1.14.63.143:11010"), false);
        var custom = new RelayDiscovery.Endpoint(new Uri("tcp://127.0.0.1:10101"), false);
        var discovered = custom with { Source = new Uri("txt://net.qicwken.top") };

        // Local routing indices need not match the canonical room slot when a
        // guest advertises only a subset of the room's relay list.
        string[] labels = [TransportSession.RelayDisplayTitle(beijing, 2),
                           TransportSession.RelayDisplayTitle(shanghai, 5),
                           TransportSession.RelayDisplayTitle(custom, 7)];
        if (labels[0] != "北京中继 · 腾讯云" || labels[1] != "上海中继 · 火山云" ||
            labels[2] != "自定义中继 8" ||
            TransportSession.RelayDisplayTitle(discovered, 9) != "发现中继 10 · 来源 江西南昌")
            throw new Exception("Relay titles must show a known city or a scoped fallback, never an endpoint.");

        var h = new RouteHistory();
        h.SetRelayLabels(labels);
        labels[0] = "invalid external mutation";
        var healthy = new PathQuality(30, 2, 0, 6);
        h.Record(2_000, 0, 1, [healthy, healthy, null, null], RoutingMode.Automatic);
        h.Record(3_000, 1, 2, [null, healthy, healthy, null], RoutingMode.Automatic);
        var snapshot = h.Read(3_000);
        if (snapshot.Current != "上海中继 · 火山云" || snapshot.Backup != "自定义中继 8" ||
            !snapshot.Events[0].Contains("北京中继 · 腾讯云 → 上海中继 · 火山云   原线路不可用") ||
            snapshot.Events.Any(x => x.Contains("127.0.0.1") || x.Contains("11010")))
            throw new Exception("Route history renumbered local lanes or leaked an endpoint.");
        Console.WriteLine("PASS route labels follow the actual room relay identity, including reversed subset order and address-free history.");
    }
}
