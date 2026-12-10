// Match the relevant API surface; no Steam or game runtime is contacted by this process fixture.
namespace MegaCrit.Sts2.Core.Entities.Multiplayer
{
    public enum NetError { Quit, Timeout }
    public readonly record struct NetErrorInfo(NetError Reason, bool SelfInitiated = false) { public NetError GetReason() => Reason; }
}
namespace MegaCrit.Sts2.Core.Multiplayer.Game
{
    using MegaCrit.Sts2.Core.Entities.Multiplayer;
    public interface INetClientGameService : INetGameService {}
    public interface INetGameService
    {
        event Action<NetErrorInfo>? Disconnected;
        bool IsConnected { get; }
        void Disconnect(NetError reason, bool now = false);
    }
}
namespace MegaCrit.Sts2.Core.Logging
{
    public static class Log
    {
        public static void Warn(string text) => Console.Error.WriteLine(text);
    }
}
namespace Steamworks
{
    public readonly record struct CSteamID(ulong m_SteamID);
    public static class SteamUser
    {
        public static CSteamID GetSteamID() => throw new InvalidOperationException("Steam must not be contacted in tests.");
    }
}
namespace MegaCrit.Sts2.Core.Platform.Steam
{
    public static class SteamInitializer { public static bool Initialized => false; }
}

namespace MegaCrit.Sts2.Core.Multiplayer { }
namespace MegaCrit.Sts2.Core.Runs
{
    public sealed class RunManager
    {
        public static RunManager? Instance { get; set; }
        public bool IsInProgress { get; set; }
    }
}
namespace MegaCrit.Sts2.Core.Platform { public enum PlatformType { Stub } }
namespace MegaCrit.Sts2.Core.Multiplayer.Connection
{
    using MegaCrit.Sts2.Core.Entities.Multiplayer;
    using MegaCrit.Sts2.Core.Multiplayer.Game;
    using MegaCrit.Sts2.Core.Platform;

    public interface IClientConnectionInitializer
    {
        PlatformType Platform { get; }
        ulong? GetHostId();
        Task<NetErrorInfo?> Connect(INetClientGameService service, CancellationToken cancellation);
    }

    // Model the actual native return contract: transport can succeed even though the
    // client service still awaits application/version validation and IsConnected=false.
    internal sealed class ENetClientConnectionInitializer : IClientConnectionInitializer
    {
        public ENetClientConnectionInitializer(ulong netId, string address, ushort port) { }
        internal static NetErrorInfo? Result;
        public PlatformType Platform => PlatformType.Stub;
        public ulong? GetHostId() => 1;
        public Task<NetErrorInfo?> Connect(INetClientGameService service, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(Result);
        }
    }
}

namespace Sts2LanConnect.Scripts
{
    internal static class EasyTierRunRecovery
    {
        internal static void ReportServiceDisconnected(MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService service, MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo reason) { }
    }

    internal static class LanQuickReloadProgress
    {
        internal static bool IsGuestReconnecting(EasyTierRoom room) => false;
        internal static void NoteGuestRoute(EasyTierRoom room, bool localReady, bool enteringHandshake) { }
        internal static void NoteGuestRoster(EasyTierRoom room) { }
    }
}
