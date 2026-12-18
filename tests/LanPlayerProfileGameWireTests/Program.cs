using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using Sts2LanConnect.Scripts;

string game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    string dll = Path.Combine(game, name.Name + ".dll");
    return File.Exists(dll) ? ctx.LoadFromAssemblyPath(dll) : null;
};
Run();

static void Check(bool pass, string label)
{
    if (!pass) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}

static void Run()
{
    const string token = "s2hud-0123456789abcdef0123", hostname = "sandbox-host", id = "76561198012345678";
    const string persona = "烟雨😀";
    foreach (var input in new[] { (Custom: "", Persona: persona), (Custom: "自定义", Persona: persona), (Custom: "", Persona: "") })
    {
        string wire = LanPlayerDisplayName.EncodeProfile(input.Custom, input.Persona);
        var message = new LanPlayerProfileMessage { displayName = wire, HudToken = token, HudHostname = hostname, HudSteamId = id };
        var writer = new PacketWriter();
        message.Serialize(writer);
        byte[] payload = writer.Buffer.AsSpan(0, writer.BytePosition).ToArray();
        var reader = new PacketReader();
        reader.Reset(payload);

        // Model the old receiver: identical fields and string normalization; no trailing data.
        Check(LanPlayerDisplayName.Normalize(reader.ReadString()) ==
                LanPlayerDisplayName.Prefer(input.Custom, input.Persona)
            && reader.ReadString() == token && reader.ReadString() == hostname && reader.ReadString() == id
            && reader.BitPosition == writer.BitPosition, "legacy profile reads exactly four unchanged fields");

        reader.Reset(payload);
        var parsed = new LanPlayerProfileMessage();
        parsed.Deserialize(reader);
        var identity = LanPlayerDisplayName.DecodeProfile(parsed.displayName);
        Check(parsed.HudSteamId == id && identity ==
            (input.Custom, input.Custom.Length == 0 ? input.Persona : ""), "native wire preserves the automatic persona marker and Steam ID");
    }

    // Oversized peer-supplied profile fields must be capped on Deserialize without splitting surrogate pairs.
    string oversizedName = new string('a', 127) + "😀extra";
    string oversizedSteamId = new string('9', 64);
    var hostile = new LanPlayerProfileMessage
    {
        displayName = oversizedName,
        HudToken = new string('t', 256),
        HudHostname = new string('h', 256),
        HudSteamId = oversizedSteamId
    };
    var hostileWriter = new PacketWriter();
    hostile.Serialize(hostileWriter);
    var hostileReader = new PacketReader();
    hostileReader.Reset(hostileWriter.Buffer.AsSpan(0, hostileWriter.BytePosition).ToArray());
    var capped = new LanPlayerProfileMessage();
    capped.Deserialize(hostileReader);
    Check(capped.displayName.Length == 127 && !char.IsHighSurrogate(capped.displayName[^1]) &&
        capped.HudToken.Length == 128 && capped.HudHostname.Length == 128 && capped.HudSteamId.Length == 32,
        "profile wire caps oversized fields without splitting surrogate pairs");
}
