using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

// This policy applies to the shipped mod assembly, never to the build/test harness.
internal static class ProcessPolicy
{
    private static bool ProcessType(string type) =>
        type is "System.Diagnostics.Process" or "System.Diagnostics.ProcessStartInfo";

    private static bool Forbidden(string type, string member) => ProcessType(type) || type switch
    {
        "Godot.OS" or "Godot.OSInstance" => member is "Execute" or "ExecuteWithPipe"
            or "GetCmdlineArgs" or "CreateProcess" or "CreateInstance" or "Kill" or "ShellOpen"
            or "ShellShowInFileManager" or "SetRestartOnExit",
        "Godot.SceneTree" => member == "Quit",
        "System.Environment" => member is "Exit" or "FailFast" or "GetEnvironmentVariable" or "GetEnvironmentVariables" or "SetEnvironmentVariable" or "GetCommandLineArgs",
        "System.AppDomain" => member == "add_ProcessExit",
        "Steamworks.SteamAPI" => member == "RestartAppIfNecessary",
        _ => false
    };

    internal static void Check(MetadataReader metadata)
    {
        // A process type can appear in a field signature without any member calls.
        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            var fullName = metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
            if (ProcessType(fullName))
                throw new InvalidDataException($"Process type reference: {fullName}");
        }
        foreach (var handle in metadata.MemberReferences)
        {
            var reference = metadata.GetMemberReference(handle);
            if (reference.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)reference.Parent);
            var owner = metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
            var name = metadata.GetString(reference.Name);
            if (Forbidden(owner, name))
                throw new InvalidDataException($"Local process policy: {owner}.{name}");
        }
        Console.WriteLine("PASS no direct process control, Godot.OS, env-var, cmdline, or process-wide exit references");
    }

    internal static void SelfTest()
    {
        foreach (var (owner, name, blocked) in new[] {
            ("Godot.OS","Execute",true), ("Godot.OS","ExecuteWithPipe",true),
            ("Godot.OS","Kill",true), ("Godot.OS","CreateProcess",true),
            ("Godot.OS","GetCmdlineArgs",true), ("Godot.OS","ShellOpen",true),
            ("System.Diagnostics.Process","",true), ("System.Diagnostics.ProcessStartInfo","",true),
            ("System.Diagnostics.Process","Kill",true), ("System.Diagnostics.Process","Start",true),
            ("Sts2LanConnect.Scripts.TransportSession","Stop",false), ("System.Environment","Exit",true),
            ("System.Environment","GetEnvironmentVariable",true), ("System.Environment","GetCommandLineArgs",true),
            ("System.AppDomain","add_ProcessExit",true), ("Godot.SceneTree","Quit",true),
            ("Godot.Node","SetProcess",false), ("Godot.Timer","Stop",false),
            ("System.Diagnostics.Stopwatch","StartNew",false), ("System.Uri","op_Equality",false)
        })
            if (Forbidden(owner,name) != blocked)
                throw new InvalidOperationException($"Incorrect process policy for {owner}.{name}");
        // Exercise the metadata scanner with a type reference and no MemberRef rows.
        foreach (string name in new[] { "Process", "ProcessStartInfo" })
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("Fixture.dll"), default, default, default);
            metadata.AddTypeReference(default, metadata.GetOrAddString("System.Diagnostics"),
                metadata.GetOrAddString(name));
            var image = new BlobBuilder();
            new MetadataRootBuilder(metadata).Serialize(image, 0, 0);
            using var provider = MetadataReaderProvider.FromMetadataImage(image.ToImmutableArray());
            try { Check(provider.GetMetadataReader()); }
            catch (InvalidDataException e) when (e.Message == $"Process type reference: System.Diagnostics.{name}")
            {
                continue;
            }
            throw new InvalidOperationException($"Missed type-only reference to {name}");
        }
        Console.WriteLine("PASS process policy regression cases including type-only references");
    }
}
