using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace ManagedProof;

// Lightweight zero-dependency UPnP IGD UDP port mapper.
// Strictly bounded timeout, private-LAN gateway only, and silent fallback on any error.
internal static class ManagedUpnp
{
    private const int DiscoverTimeoutMs = 1200;
    private const int CleanupTimeoutMs = 800;
    private const int MaxDescriptionBytes = 64 * 1024;
    private const int DefaultLeaseSeconds = 3600;
    private static readonly IPEndPoint SsdpMulticast = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly string[] SearchTargets =
    [
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
    ];
    private static readonly string[] PreferredServices =
    [
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANPPPConnection:1",
    ];

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(600),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromMilliseconds(DiscoverTimeoutMs),
    };

    internal sealed class Lease : IAsyncDisposable
    {
        internal IPEndPoint External { get; }
        private readonly Uri controlUrl;
        private readonly string serviceType;
        private int disposed;

        internal Lease(IPEndPoint external, Uri controlUrl, string serviceType)
        {
            External = external;
            this.controlUrl = controlUrl;
            this.serviceType = serviceType;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                using var cts = new CancellationTokenSource(CleanupTimeoutMs);
                string body =
                    "<?xml version=\"1.0\"?>" +
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                    "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    "<s:Body>" +
                    $"<u:DeletePortMapping xmlns:u=\"{serviceType}\">" +
                    "<NewRemoteHost></NewRemoteHost>" +
                    $"<NewExternalPort>{External.Port}</NewExternalPort>" +
                    "<NewProtocol>UDP</NewProtocol>" +
                    "</u:DeletePortMapping>" +
                    "</s:Body></s:Envelope>";
                await SendSoapAsync(controlUrl, serviceType, "DeletePortMapping", body, cts.Token);
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }
    }

    internal static IPAddress? FindLocalLanV4()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(IPAddress.Parse("1.1.1.1"), 53);
            if (probe.LocalEndPoint is IPEndPoint ep && ManagedStun.PrivateV4(ep.Address))
                return ep.Address;
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }

        try
        {
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up ||
                    iface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                IPInterfaceProperties props;
                try { props = iface.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }
                catch (PlatformNotSupportedException) { continue; }
                if (props.GatewayAddresses.Count == 0) continue;
                foreach (var uni in props.UnicastAddresses)
                    if (ManagedStun.PrivateV4(uni.Address))
                        return uni.Address;
            }
        }
        catch (NetworkInformationException) { }
        catch (PlatformNotSupportedException) { }
        return null;
    }

    internal static async Task<Lease?> TryMapUdpAsync(int internalPort, CancellationToken ct)
    {
        if (internalPort is < 1024 or > 65535) return null;
        string phase="local_interface";
        bool success=false;
        try
        {
            var localIp = FindLocalLanV4();
            if (localIp is null) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(DiscoverTimeoutMs);
            phase="gateway_discovery";
            var location = await DiscoverLocationAsync(localIp, budget.Token);
            if (location is null) return null;

            phase="description";
            string? xml = await FetchDescriptionAsync(location, budget.Token);
            if (xml is null) return null;

            phase="service";
            var service = ParseServiceControlUrl(xml, location);
            if (service is null) return null;

            phase="external_ip";
            var externalIp = await GetExternalIpAsync(service.Value.ControlUrl, service.Value.ServiceType, budget.Token);
            if (externalIp is null || !RelayDiscovery.PublicV4(externalIp)) return null;

            phase="mapping";
            bool mapped = await AddPortMappingAsync(service.Value.ControlUrl, service.Value.ServiceType,
                localIp, internalPort, DefaultLeaseSeconds, budget.Token);
            if (!mapped)
                mapped = await AddPortMappingAsync(service.Value.ControlUrl, service.Value.ServiceType,
                    localIp, internalPort, 0, budget.Token);
            if (!mapped) return null;

            var external = new IPEndPoint(externalIp, internalPort);
            success=ManagedStun.ValidCandidate(external);
            return success
                ? new Lease(external, service.Value.ControlUrl, service.Value.ServiceType)
                : null;
        }
        catch
        {
            return null;
        }
        finally { Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.upnp phase={phase} lease={success}"); }
    }

    private static async Task<Uri?> DiscoverLocationAsync(IPAddress localIp, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(localIp, 0));
        foreach (string st in SearchTargets)
        {
            string msg =
                "M-SEARCH * HTTP/1.1\r\n" +
                "HOST: 239.255.255.250:1900\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "MX: 1\r\n" +
                $"ST: {st}\r\n\r\n";
            byte[] payload = Encoding.ASCII.GetBytes(msg);
            try { await udp.SendAsync(payload, SsdpMulticast, ct); }
            catch (SocketException) { return null; }
        }

        using var listenBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        listenBudget.CancelAfter(550);
        for (int i = 0; i < 8; i++)
        {
            UdpReceiveResult packet;
            try { packet = await udp.ReceiveAsync(listenBudget.Token); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }

            if (!ManagedStun.PrivateV4(ManagedStun.Normalize(packet.RemoteEndPoint).Address))
                continue;
            var location = ParseLocation(Encoding.UTF8.GetString(packet.Buffer));
            if (location is not null) return location;
        }
        return null;
    }

    internal static Uri? ParseLocation(string ssdpResponse)
    {
        foreach (var rawLine in ssdpResponse.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) continue;
            var value = line["LOCATION:".Length..].Trim();
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) continue;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)) continue;
            if (!IPAddress.TryParse(uri.Host, out var ip) || !ManagedStun.PrivateV4(ip)) continue;
            return uri;
        }
        return null;
    }

    private static async Task<string?> FetchDescriptionAsync(Uri location, CancellationToken ct)
    {
        using var response = await Http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is > MaxDescriptionBytes) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        byte[] buffer = new byte[MaxDescriptionBytes + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0) break;
            total += read;
        }
        if (total == 0 || total > MaxDescriptionBytes) return null;
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    internal static (Uri ControlUrl, string ServiceType)? ParseServiceControlUrl(string xml, Uri baseUri)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml, LoadOptions.None); }
        catch { return null; }

        var services = doc.Descendants().Where(e => e.Name.LocalName == "service").ToArray();
        foreach (string wanted in PreferredServices)
        {
            foreach (var svc in services)
            {
                string? type = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value.Trim();
                if (!string.Equals(type, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                string? control = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value.Trim();
                if (string.IsNullOrEmpty(control)) continue;
                if (!Uri.TryCreate(baseUri, control, out var resolved)) continue;
                if (!string.Equals(resolved.Scheme, "http", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(resolved.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)) continue;
                return (resolved, wanted);
            }
        }
        return null;
    }

    private static async Task<IPAddress?> GetExternalIpAsync(Uri controlUrl, string serviceType, CancellationToken ct)
    {
        string body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:GetExternalIPAddress xmlns:u=\"{serviceType}\"/>" +
            "</s:Body></s:Envelope>";
        string? reply = await SendSoapAsync(controlUrl, serviceType, "GetExternalIPAddress", body, ct);
        return reply is null ? null : ParseExternalIp(reply);
    }

    internal static IPAddress? ParseExternalIp(string soapXml)
    {
        try
        {
            var doc = XDocument.Parse(soapXml, LoadOptions.None);
            string? value = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")
                ?.Value.Trim();
            return IPAddress.TryParse(value, out var ip) && RelayDiscovery.PublicV4(ip) ? ip : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> AddPortMappingAsync(Uri controlUrl, string serviceType,
        IPAddress localIp, int port, int leaseSeconds, CancellationToken ct)
    {
        string body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:AddPortMapping xmlns:u=\"{serviceType}\">" +
            "<NewRemoteHost></NewRemoteHost>" +
            $"<NewExternalPort>{port}</NewExternalPort>" +
            "<NewProtocol>UDP</NewProtocol>" +
            $"<NewInternalPort>{port}</NewInternalPort>" +
            $"<NewInternalClient>{localIp}</NewInternalClient>" +
            "<NewEnabled>1</NewEnabled>" +
            "<NewPortMappingDescription>SpireLink P2P</NewPortMappingDescription>" +
            $"<NewLeaseDuration>{leaseSeconds}</NewLeaseDuration>" +
            "</u:AddPortMapping>" +
            "</s:Body></s:Envelope>";
        return await SendSoapAsync(controlUrl, serviceType, "AddPortMapping", body, ct) is not null;
    }

    private static async Task<string?> SendSoapAsync(Uri controlUrl, string serviceType, string action, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        request.Headers.Add("SOAPACTION", $"\"{serviceType}#{action}\"");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode) return null;
        string text = await response.Content.ReadAsStringAsync(ct);
        return text.Length <= MaxDescriptionBytes ? text : null;
    }
}
