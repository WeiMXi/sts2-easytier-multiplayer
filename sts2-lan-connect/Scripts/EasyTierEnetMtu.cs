using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Sts2LanConnect.Scripts;

// Godot doesn't expose ENet's MTU for ENetConnection. The stock uncompressed
// CONNECT datagram offers it in network byte order. Lower that offer on the
// guest's loopback-only path, so the host's native VERIFY_CONNECT negotiates
// the same limit on both peers. No game messages or saved data are rewritten.
internal sealed class EasyTierEnetMtu : IDisposable
{
    internal const uint DatagramMtu = 1200;
    private const int SocketBufferBytes = 2 * 1024 * 1024;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly IPEndPoint _easyTier;
    private readonly Task _pump;
    private volatile bool _disposed;
    internal ushort Port { get; }
    internal bool IsRunning => !_pump.IsCompleted;

    internal EasyTierEnetMtu(ushort easyTierPort)
    {
        _easyTier = new IPEndPoint(IPAddress.Loopback, easyTierPort);
        try
        {
            ConfigureSocket(_socket);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = (ushort)((IPEndPoint)_socket.LocalEndPoint!).Port;
            _pump = Pump();
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    private static void ConfigureSocket(Socket socket)
    {
        try { socket.ReceiveBufferSize = SocketBufferBytes; } catch (SocketException) { }
        try { socket.SendBufferSize = SocketBufferBytes; } catch (SocketException) { }
        if (OperatingSystem.IsWindows())
        {
            try { socket.IOControl(SioUdpConnReset, new byte[4], null); }
            catch (SocketException) { }
            catch (PlatformNotSupportedException) { }
        }
    }

    private async Task Pump()
    {
        byte[] buffer = new byte[65535];
        IPEndPoint? player = null;
        EndPoint any = new IPEndPoint(IPAddress.Loopback, 0);
        while (!_disposed)
        {
            try
            {
                var result = await _socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any).ConfigureAwait(false);
                if (result.RemoteEndPoint is not IPEndPoint src || !IPAddress.IsLoopback(src.Address))
                    continue;

                if (src.Equals(_easyTier))
                {
                    if (player is not null)
                        await _socket.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, player).ConfigureAwait(false);
                }
                else if (player is null || src.Equals(player))
                {
                    bool connect = ClampConnectOffer(buffer.AsSpan(0, result.ReceivedBytes));
                    if (player is null)
                    {
                        if (!connect) continue;
                        player = src;
                    }
                    await _socket.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, _easyTier).ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (_disposed) break;
                if (ex.SocketErrorCode is not (SocketError.ConnectionReset or SocketError.ConnectionRefused
                    or SocketError.MessageSize or SocketError.WouldBlock or SocketError.TryAgain
                    or SocketError.Interrupted or SocketError.NoBufferSpaceAvailable
                    or SocketError.HostUnreachable or SocketError.NetworkUnreachable))
                {
                    EasyTierDiagnostics.Note(null, $"easy.enet_mtu.pump_stopped socket_error={ex.SocketErrorCode}");
                    break;
                }
            }
        }
    }

    internal static bool ClampConnectOffer(Span<byte> packet)
    {
        // ENet protocol.h: peer ID 0xfff is unconnected, header 0x8000
        // adds a two-byte timestamp, 0x82 is acknowledged CONNECT. This
        // path expects the vanilla header with no checksum or compression.
        if (packet.Length != 52 || BinaryPrimitives.ReadUInt16BigEndian(packet) != 0x8fff ||
            packet[4] != 0x82 || packet[5] != 0xff)
            return false;
        Span<byte> field = packet.Slice(12, 4);
        uint mtu = BinaryPrimitives.ReadUInt32BigEndian(field);
        if (mtu is < 576 or > 4096)
            return false;
        if (mtu > DatagramMtu)
            BinaryPrimitives.WriteUInt32BigEndian(field, DatagramMtu);
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        _socket.Dispose();
    }
}
