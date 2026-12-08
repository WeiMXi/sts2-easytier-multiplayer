using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using Sts2LanConnect.Scripts;

string game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    string dll = Path.Combine(game, name.Name + ".dll");
    return File.Exists(dll) ? ctx.LoadFromAssemblyPath(dll) : null;
};
Run();

static void Run()
{
    const ulong invitee = 76561198087654321;
    const ulong host = 76561198012345678;
    const string nonce = "0123456789abcdef0123456789abcdef";
    const string ticket = "89abcdef0123456789abcdef01234567";
    foreach (var kind in new[] { EasyTierInviteLobbyKind.Request, EasyTierInviteLobbyKind.Granted, EasyTierInviteLobbyKind.Rejected })
    {
        var input = new EasyTierInviteLobbyMessage { Kind = kind, Recipient = invitee, Nonce = nonce };
        if (kind == EasyTierInviteLobbyKind.Granted)
        {
            input.HostSteamId = host;
            input.Ticket = ticket;
        }

        var writer = new PacketWriter();
        input.Serialize(writer);
        if (writer.BitPosition != 49 * 8)
            throw new Exception("Unexpected packet size or out-of-band credential data.");
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var result = new EasyTierInviteLobbyMessage();
        result.Deserialize(reader);
        if (reader.BitPosition != writer.BitPosition || result.Kind != kind || result.Recipient != invitee
            || result.Nonce != nonce || result.HostSteamId != input.HostSteamId || result.Ticket != input.Ticket
            || result.ShouldBroadcast || result.ShouldBuffer || result.Mode != NetTransferMode.Reliable)
            throw new Exception($"Round trip failed for {kind}.");
        Console.WriteLine($"PASS {kind}: native STS2 serializer round trip; fixed length, reliable, unicast and unbuffered.");
    }
}
