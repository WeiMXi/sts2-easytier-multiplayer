using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;

string game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    string dll = Path.Combine(game, name.Name + ".dll");
    return File.Exists(dll) ? ctx.LoadFromAssemblyPath(dll) : null;
};
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
Run(mod);

static void Check(bool pass, string label)
{
    if (!pass) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}

static void Run(Assembly mod)
{
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    Type Find(string name) => mod.GetType("Sts2LanConnect.Scripts." + name, true)!;
    var names = Find("LanPlayerProfileRegistry");
    var bridge = Find("EasyTierPlayerNameBridge");
    var session = Find("EasyTierSession");
    var prefix = bridge.GetMethod("UseRoomDisplayName", flags)!;
    var endpointConstructor = Find("EasyTierHudEndpoint").GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single();
    object?[] endpointArgs = [48888, "", "test-token", "test-host", 0UL, 0];
    foreach (ParameterInfo p in endpointConstructor.GetParameters().Skip(endpointArgs.Length))
        endpointArgs = [.. endpointArgs, p.HasDefaultValue ? p.DefaultValue : Activator.CreateInstance(p.ParameterType)];
    var endpoint = endpointConstructor.Invoke(endpointArgs);
    ulong host = 1, member = 4793, unknown = 9221;
    MethodInfo set = names.GetMethod("Set", flags)!;
    object?[] PrefixArgs(PlatformType platform, ulong id) => [platform, id, ""];
    bool PassThrough(PlatformType platform, ulong id)
        => (bool)prefix.Invoke(null, PrefixArgs(platform, id))!;

    names.GetMethod("Clear", flags)!.Invoke(null, null);
    set.Invoke(null, [host, "房主昵称"]);
    set.Invoke(null, [member, "好友别名"]);
    Check(PassThrough(PlatformType.None, host), "plain LAN without EasyTier uses original naming");
    var service = DispatchProxy.Create<INetGameService, NameFixtureService>();
    var fixture = (NameFixtureService)(object)service;
    // Run field initializers (including the lifetime lock) without opening a socket.
    var constructor = Find("TransportSession").GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single();
    var parameters = constructor.GetParameters();
    var room = Find("EasyTierRoom").GetMethod("Create", flags)!.Invoke(null, null);
    var links = Array.CreateInstance(parameters[4].ParameterType.GetElementType()!, 0);
    var mode = Activator.CreateInstance(parameters[7].ParameterType);
    var process = constructor.Invoke([room, true, 0u, (ushort)0, links, false, false,
        mode, (Action<string>)(_ => { }), false, parameters[10].DefaultValue, parameters[11].DefaultValue]);
    session.GetField("_process", flags)!.SetValue(null, process);
    session.GetField("_hudEndpoint", flags)!.SetValue(null, endpoint);
    session.GetField("_hudService", flags)!.SetValue(null, service);
    try
    {
        bridge.GetMethod("Install", flags)!.Invoke(null, null);
        // Second Install() must be an idempotent no-op (no double-patching).
        bridge.GetMethod("Install", flags)!.Invoke(null, null);
        MethodInfo caller = typeof(PlatformUtil).GetMethod(nameof(PlatformUtil.GetPlayerName), [typeof(PlatformType), typeof(ulong)])!;
        Check((string?)caller.Invoke(null, [PlatformType.None, host]) == "房主昵称", "real PlatformUtil API returns EasyTier host alias");
        Check((string?)caller.Invoke(null, [PlatformType.None, member]) == "好友别名", "real PlatformUtil API returns EasyTier member alias");
        var raw = typeof(PlatformUtil).GetMethod("GetPlayerNameRaw",flags,null,[typeof(PlatformType),typeof(ulong)],null)!;
        Check((string?)raw.Invoke(null,[PlatformType.None,host])=="房主昵称" &&
              (string?)raw.Invoke(null,[PlatformType.None,member])=="好友别名","combat raw name API uses room aliases for both players");
        set.Invoke(null, [member, "新昵称"]);
        Check((string?)caller.Invoke(null, [PlatformType.None, member]) == "新昵称", "API uses the latest synced nickname, not a frozen cache");
        Check(PassThrough(PlatformType.Steam, member), "Steam platform queries are untouched");
        Check(PassThrough(PlatformType.None, unknown) && PassThrough(PlatformType.None, 0), "unknown IDs fall through without registration");
        fixture.Connected = false;
        Check(PassThrough(PlatformType.None, host), "disconnected room does not supply names to other game modes");

        var steamBackup = Find("SteamBackupSession");
        var skipProbe = steamBackup.GetMethod("SkipSteamProbe", flags)!;
        Check((bool)skipProbe.Invoke(null, [true, 0UL])! &&
              !(bool)skipProbe.Invoke(null, [false, 0UL])! &&
              !(bool)skipProbe.Invoke(null, [true, 76561197960265729UL])!,
            "only confirmed non-Steam peers without a newer Steam hello skip probing");
        var fmtHud = steamBackup.GetMethod("FormatHudStatus", flags)!;
        var fmtPeer = steamBackup.GetMethod("FormatPeerStatus", flags)!;
        Check(fmtHud.Invoke(null, [false, true, true, 0, 0]) is null, "disconnected session hides Steam backup HUD status");
        Check((string?)fmtHud.Invoke(null, [true, false, true, 0, 0]) == "Steam 备用未登录", "HUD shows Steam not signed in");
        Check((string?)fmtHud.Invoke(null, [true, true, false, 0, 0]) == "Steam 备用未启用", "HUD shows Steam backup disabled without bond");
        Check((string?)fmtHud.Invoke(null, [true, true, true, 0, 0]) == "Steam 备用待命", "HUD shows Steam backup standby with no peers yet");
        Check((string?)fmtHud.Invoke(null, [true, true, true, 0, 2]) == "Steam 备用 0/2 · 探测中", "HUD shows Steam backup probing when peers not ready");
        Check((string?)fmtHud.Invoke(null, [true, true, true, 2, 2]) == "Steam 备用 2/2 · 1.2 倍", "HUD shows Steam backup ready count");
        var peerReady = ((string Text, bool Ready))fmtPeer.Invoke(null, [true, true, true, true])!;
        var peerProbing = ((string Text, bool Ready))fmtPeer.Invoke(null, [true, true, true, false])!;
        Check(peerReady.Ready && peerReady.Text.Contains("就绪") && !peerProbing.Ready && peerProbing.Text == "探测中",
            "per-peer Steam backup status distinguishes ready and probing");
        var fmtCrossHud = steamBackup.GetMethod("FormatCrossPlatformHudStatus", flags)!;
        var fmtCrossPeer = steamBackup.GetMethod("FormatCrossPlatformPeerStatus", flags)!;
        Check((string?)fmtCrossHud.Invoke(null, [true, true, true, 0, 0, 1]) == "Steam 备用不适用 · 对端无 Steam" &&
              (string?)fmtCrossHud.Invoke(null, [true, true, true, 1, 1, 2]) == "Steam 备用 1/1 · 1.2 倍" &&
              (string?)fmtCrossHud.Invoke(null, [true, false, true, 0, 0, 1]) == "Steam 备用未登录",
            "cross-platform HUD status distinguishes non-Steam mobile peers from probing Steam peers");
        var crossNoSteam = ((string Text, bool Ready))fmtCrossPeer.Invoke(null, [true, true, true, false, false])!;
        var crossSteamReady = ((string Text, bool Ready))fmtCrossPeer.Invoke(null, [true, true, false, true, true])!;
        Check(!crossNoSteam.Ready && crossNoSteam.Text == "对端无 Steam" && crossSteamReady.Ready,
            "cross-platform per-peer status labels confirmed non-Steam mobile peers cleanly");

        // Cross-platform / non-Steam menu & join screen guards and mobile layout policies.
        var mpPatches = Find("MultiplayerSubmenuPatches");
        mpPatches.GetMethod("InstallNativeLoadGuard", flags)!.Invoke(null, null);
        mpPatches.GetMethod("InstallNativeLoadGuard", flags)!.Invoke(null, null); // idempotent
        Check((bool)mpPatches.GetField("_nativeLoadGuardInstalled", flags)!.GetValue(null)! &&
              mpPatches.GetField("JoinButtonField", flags)!.GetValue(null) is FieldInfo,
            "MultiplayerSubmenuPatches installs load/host non-Steam guards idempotently and resolves _joinButton");
        var resolveVisible = mpPatches.GetMethod("ResolveLanCreateVisible", flags)!;
        var resolveEnabled = mpPatches.GetMethod("ResolveLanCreateEnabled", flags)!;
        var guideAction = mpPatches.GetMethod("ShouldGuideNonSteamNativeAction", flags)!;
        Check((bool)guideAction.Invoke(null, [false])! && !(bool)guideAction.Invoke(null, [true])!,
            "non-Steam native host/load guard activates only when Steam is uninitialized");
        Check((bool)resolveVisible.Invoke(null, [false, false, false])! &&
              (bool)resolveEnabled.Invoke(null, [false, false, false])! &&
              !(bool)resolveVisible.Invoke(null, [false, true, true])! &&
              !(bool)resolveEnabled.Invoke(null, [false, true, true])! &&
              !(bool)resolveEnabled.Invoke(null, [true, false, false])! &&
              (bool)resolveEnabled.Invoke(null, [true, false, true])!,
            "non-Steam/mobile create buttons stay unlocked without save even if native Steam HostButton is disabled");

        var joinPatches = Find("JoinFriendScreenPatches");
        joinPatches.GetMethod("InstallNonSteamJoinGuard", flags)!.Invoke(null, null);
        joinPatches.GetMethod("InstallNonSteamJoinGuard", flags)!.Invoke(null, null); // idempotent
        Check((bool)joinPatches.GetField("_nonSteamJoinGuardInstalled", flags)!.GetValue(null)! &&
              joinPatches.GetField("LoadingOverlayField", flags)!.GetValue(null) is FieldInfo &&
              joinPatches.GetField("RefreshTaskField", flags)!.GetValue(null) is FieldInfo &&
              joinPatches.GetField("ShowFriendsMethod", flags)!.GetValue(null) is MethodInfo,
            "JoinFriendScreenPatches installs non-Steam FastMpJoin bypass idempotently against real NJoinFriendScreen");
        var expandNarrow = joinPatches.GetMethod("ShouldExpandNarrowSidebar", flags)!;
        var sidebarHeight = joinPatches.GetMethod("ComputeSidebarHeight", flags)!;
        Check((bool)expandNarrow.Invoke(null, [false, false, false])! &&
              !(bool)expandNarrow.Invoke(null, [true, false, false])! &&
              !(bool)expandNarrow.Invoke(null, [false, true, false])! &&
              (bool)expandNarrow.Invoke(null, [true, true, true])!,
            "narrow join sidebar auto-expands on non-Steam/mobile by default and respects explicit user toggles");
        Check(Math.Abs((float)sidebarHeight.Invoke(null, [420f, 80f, 1080f, 12f])! - 420f) < 0.01f &&
              Math.Abs((float)sidebarHeight.Invoke(null, [520f, 56f, 480f, 12f])! - 412f) < 0.01f,
            "join sidebar clamps cleanly within compact mobile viewports while preserving full height on desktop");

        var chatBubble = Find("LanChatBubble");
        var fmtBubble = chatBubble.GetMethod("FormatBubbleText", flags)!;
        var calcDur = chatBubble.GetMethod("ComputeDurationSeconds", flags)!;
        Check((string)fmtBubble.Invoke(null, ["[color=red]危险[/color]"])! == "[lb]color=red]危险[lb]/color]",
            "combat chat bubble escapes BBCode brackets");
        string longWithEmoji = new string('哈', 47) + "😀尾巴";
        string truncated = (string)fmtBubble.Invoke(null, [longWithEmoji])!;
        Check(truncated.EndsWith("…") && truncated.Length == 48 && !char.IsHighSurrogate(truncated[^2]),
            "combat chat bubble truncates cleanly without splitting surrogate pairs");
        Check((string)fmtBubble.Invoke(null, ["  \n\t "])! == "", "blank chat text produces no bubble");
        Check((double)calcDur.Invoke(null, ["hi"])! == 3.0 && (double)calcDur.Invoke(null, [new string('a', 100)])! == 6.5,
            "combat chat bubble duration clamps cleanly between 3.0s and 6.5s");
        Check(Math.Abs((double)calcDur.Invoke(null, ["[[[[[[[[[["])! - (double)calcDur.Invoke(null, ["1234567890"])!) < 0.001,
            "combat chat bubble duration uses visible length rather than escaped [lb] length");

        var cards = Find("EasyTierPlayerCards");
        var computeGrid = cards.GetMethod("ComputeGrid", flags)!;
        var smallGrid = ((int Columns, int Rows, float TotalWidth, float TotalHeight))computeGrid.Invoke(null, [4, 1080f, 1920f])!;
        var fullGrid = ((int Columns, int Rows, float TotalWidth, float TotalHeight))computeGrid.Invoke(null, [16, 1080f, 1920f])!;
        Check(smallGrid.Columns == 1 && smallGrid.Rows == 4 &&
            fullGrid.Columns >= 2 && fullGrid.Columns * fullGrid.Rows >= 16 && fullGrid.TotalHeight <= 1080f * 0.45f,
            "compact player cards lay out all players in upper-right safe band without hiding behind scrollbar");

        // Experimental Phase-1 spectator protocol, cursor codec, Harmony ordering, and outbound fence checks.
        var rejoinSession = Find("LiveRejoinSession");
        var specSession = Find("SpectatorSession");
        var specFrameType = Find("SpectatorFrame");
        rejoinSession.GetMethod("Install", flags)!.Invoke(null, null);
        specSession.GetMethod("Install", flags)!.Invoke(null, null);
        specSession.GetMethod("Install", flags)!.Invoke(null, null); // idempotent
        Check((bool)specSession.GetField("_installed", flags)!.GetValue(null)!,
            "experimental spectator Harmony hooks install cleanly and idempotently");

        // Verify SpectatorSession.BeforeHostPacket is ordered BEFORE LiveRejoinSession.BeforeHostPacket.
        var hostOnPacket = typeof(MegaCrit.Sts2.Core.Multiplayer.NetHostGameService).GetMethod(
            nameof(MegaCrit.Sts2.Core.Multiplayer.NetHostGameService.OnPacketReceived),
            BindingFlags.Public | BindingFlags.Instance)!;
        var harmonyType = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("0Harmony")).GetType("HarmonyLib.Harmony", true)!;
        var patchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [hostOnPacket]);
        var prefixes = (System.Collections.IEnumerable)patchInfo!.GetType().GetField("Prefixes")!.GetValue(patchInfo)!;
        bool orderedBeforeRejoin = false;
        foreach (object patch in prefixes)
        {
            if ((string?)patch.GetType().GetField("owner")?.GetValue(patch) == "sts2_lan_connect.experimental_spectator")
            {
                var before = (string[]?)patch.GetType().GetField("before")?.GetValue(patch);
                orderedBeforeRejoin = before is not null && before.Contains("sts2_lan_connect.live_rejoin");
            }
        }
        Check(orderedBeforeRejoin, "SpectatorSession.BeforeHostPacket runs before LiveRejoinSession.BeforeHostPacket");

        // Verify read-only outbound fence blocks native sends while allowing RunAllowedOutbound.
        var filterOutbound = specSession.GetMethod("FilterSpectatorOutbound", flags)!;
        var runAllowed = specSession.GetMethod("RunAllowedOutbound", flags)!;
        specSession.GetField("_spectating", flags)!.SetValue(null, true);
        try
        {
            Check(!(bool)filterOutbound.Invoke(null, null)!, "spectator fence blocks native outbound packets");
            bool allowedInside = false;
            runAllowed.Invoke(null, [(Action)(() => allowedInside = (bool)filterOutbound.Invoke(null, null)!)]);
            Check(allowedInside && !(bool)filterOutbound.Invoke(null, null)!,
                "RunAllowedOutbound permits spectator control/chat sends and restores fence");
        }
        finally
        {
            specSession.GetField("_spectating", flags)!.SetValue(null, false);
        }

        var cursorType = Find("LiveRejoinNativeGuest").GetNestedType("Cursor", BindingFlags.NonPublic | BindingFlags.Public)!;
        var sampleCursor = Activator.CreateInstance(cursorType, [12u, 34u, 56u, new uint[] { 1u, 2u, 3u }, 2, 4, 5])!;
        byte[] packed = (byte[])specSession.GetMethod("PackCursor", flags)!.Invoke(null, [sampleCursor])!;
        object?[] unpackArgs = [packed, null];
        bool unpacked = (bool)specSession.GetMethod("TryUnpackCursor", flags)!.Invoke(null, unpackArgs)!;
        Check(unpacked && unpackArgs[1] is not null, "spectator cursor pack/unpack roundtrips cleanly");
        object?[] badUnpack = [new byte[10], null];
        Check(!(bool)specSession.GetMethod("TryUnpackCursor", flags)!.Invoke(null, badUnpack)!,
            "spectator cursor rejects truncated payload");

        var writer = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter();
        var frameObj = Activator.CreateInstance(specFrameType)!;
        specFrameType.GetField("Step")!.SetValue(frameObj, Enum.ToObject(Find("SpectatorStep"), (byte)3));
        specFrameType.GetField("Attempt")!.SetValue(frameObj, 999UL);
        specFrameType.GetField("WatchedSeat")!.SetValue(frameObj, 1UL);
        specFrameType.GetField("Data")!.SetValue(frameObj, packed);
        specFrameType.GetMethod("Serialize")!.Invoke(frameObj, [writer]);
        var reader = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var decodedFrame = Activator.CreateInstance(specFrameType)!;
        specFrameType.GetMethod("Deserialize")!.Invoke(decodedFrame, [reader]);
        Check((bool)specFrameType.GetField("Valid")!.GetValue(decodedFrame)! &&
            (ulong)specFrameType.GetField("Attempt")!.GetValue(decodedFrame)! == 999UL &&
            ((byte[])specFrameType.GetField("Data")!.GetValue(decodedFrame)!).SequenceEqual(packed),
            "SpectatorFrame serializes and deserializes cleanly");
    }
    finally
    {
        session.GetField("_hudService", flags)!.SetValue(null, null);
        session.GetField("_hudEndpoint", flags)!.SetValue(null, null);
        session.GetField("_process", flags)!.SetValue(null, null);
        process.GetType().GetMethod("Stop", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(process, null);
    }
}

public class NameFixtureService : DispatchProxy
{
    public bool Connected = true;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
    {
        "get_IsConnected" => Connected,
        "get_Platform" => PlatformType.None,
        "get_NetId" => 4793UL,
        _ => throw new NotSupportedException(method?.Name)
    };
}
