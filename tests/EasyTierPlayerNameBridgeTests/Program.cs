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
