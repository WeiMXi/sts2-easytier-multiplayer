using System.Reflection;
using System.Runtime.Loader;

var data = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, n) =>
{
    var file = Path.Combine(data, n.Name + ".dll");
    return File.Exists(file) ? ctx.LoadFromAssemblyPath(file) : null;
};
var game = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(data, "sts2.dll"));
var harmony = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(data, "0Harmony.dll"))
    .GetType("HarmonyLib.Harmony", throwOnError: true)!;
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
var recovery = mod.GetType("Sts2LanConnect.Scripts.EasyTierRunRecovery", throwOnError: true)!;
const BindingFlags internalStatic = BindingFlags.NonPublic | BindingFlags.Static;

recovery.GetMethod("Install", internalStatic)!.Invoke(null, null);
var unexpected = mod.GetType("Sts2LanConnect.Scripts.EasyTierSteamInvites", true)!.GetMethod("Unexpected", internalStatic)!;
var infoType = game.GetType("MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo", true)!;
var reasonType = game.GetType("MegaCrit.Sts2.Core.Entities.Multiplayer.NetError", true)!;
foreach (var name in new[]{"Timeout","UnknownNetworkError","Kicked","Quit","HostAbandoned","StateDivergence","ModMismatch","CancelledJoin"})
{
    var reason = Enum.Parse(reasonType, name);
    bool Eligible(bool self) => (bool)unexpected.Invoke(null, [Activator.CreateInstance(infoType, reason, self)])!;
    Check(!Eligible(true) && Eligible(false) == (name is "Timeout" or "UnknownNetworkError"),
        "auto recovery reason and self-initiated guard for " + name);
}
Check(recovery.GetField("_supportedHostShape", internalStatic)!.GetValue(null) is true,
    "native host handshake sets the expected peer timeout and exposes lookup by seat");
Check(recovery.GetField("_supportedGuestShape", internalStatic)!.GetValue(null) is true,
    "real native beta guest uses the stock ENet timeout shape");
foreach (string service in new[] { "NetClientGameService", "NetHostGameService" })
{
    var type = game.GetType("MegaCrit.Sts2.Core.Multiplayer." + service, throwOnError: true)!;
    var method = type.GetMethod("OnPacketReceived", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
    var info = harmony.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [method]);
    Check(info?.GetType().GetProperty("Owners")?.GetValue(info) is IEnumerable<string> owners
        && owners.Contains("sts2_lan_connect.run_recovery"), service + " actual application receive hook installed");
}

static void Check(bool pass, string text)
{
    if (!pass) throw new Exception(text);
    Console.WriteLine("PASS " + text);
}
