using System.Reflection.Metadata;

// This policy applies to the shipped mod assembly, never to the build/test harness.
internal static class ProcessPolicy
{
    private static bool Forbidden(string type, string member) => type switch
    {
        "System.Diagnostics.Process" or "System.Diagnostics.ProcessStartInfo" => true,
        "Godot.OS" or "Godot.OSInstance" => member is "Execute" or "ExecuteWithPipe"
            or "CreateProcess" or "CreateInstance" or "Kill" or "ShellOpen"
            or "ShellShowInFileManager" or "SetRestartOnExit",
        "Godot.SceneTree" => member == "Quit",
        "System.Environment" => member is "Exit" or "FailFast",
        "System.AppDomain" => member == "add_ProcessExit",
        "Steamworks.SteamAPI" => member == "RestartAppIfNecessary",
        _ => false
    };

    internal static void Check(MetadataReader metadata)
    {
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
        Console.WriteLine("PASS no direct process control or process-wide exit subscription");
    }

    internal static void SelfTest()
    {
        foreach (var (owner, name, blocked) in new[] {
            ("Godot.OS","Execute",true), ("Godot.OS","ExecuteWithPipe",true),
            ("Godot.OS","Kill",true), ("Godot.OS","CreateProcess",true),
            ("System.Diagnostics.Process","Start",true), ("System.Environment","Exit",true),
            ("System.AppDomain","add_ProcessExit",true), ("Godot.SceneTree","Quit",true),
            ("Godot.Node","SetProcess",false), ("Godot.Timer","Stop",false),
            ("System.Diagnostics.Stopwatch","StartNew",false), ("System.Uri","op_Equality",false)
        })
            if (Forbidden(owner,name) != blocked)
                throw new InvalidOperationException($"Incorrect process policy for {owner}.{name}");
        Console.WriteLine("PASS process policy regression cases");
    }
}
