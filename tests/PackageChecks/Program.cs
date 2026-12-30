using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

const string id = "sts2_lan_connect";
const string source = "sts2-lan-connect/";
string version = XDocument.Load(source + id + ".csproj").Descendants("Version").Single().Value;
var manifest = File.ReadAllBytes(source + id + ".json");
var json = JsonDocument.Parse(manifest).RootElement;
if (json.GetProperty("version").GetString() != version || json.GetProperty("id").GetString() != id ||
    !json.GetProperty("has_pck").GetBoolean() || !json.GetProperty("has_dll").GetBoolean())
    throw new InvalidDataException("Manifest and project disagree");

if (!File.Exists(source + "Scripts/WorkshopStorage.cs") || File.Exists(source + "Scripts/RoomCodeEnvelope.cs") ||
    json.GetProperty("name").GetString() != "SpireLink · 四海联机" ||
    !json.GetProperty("affects_gameplay").GetBoolean() || json.GetProperty("dependencies").GetArrayLength() != 0 ||
    json.EnumerateObject().Count() != 9 || !json.TryGetProperty("author", out _) || !json.TryGetProperty("description", out _))
    throw new InvalidDataException("Unexpected channel or manifest fields");
string[] notices = ["LICENSE", "THIRD_PARTY_NOTICES.md", "third_party/GPL-3.0.txt"];
foreach (string file in notices)
    if (new FileInfo(file).Length == 0) throw new InvalidDataException(file);
Console.WriteLine($"PASS version {version}, manifest and notices");
ProcessPolicy.SelfTest();
ReflectionPolicy.SelfTest();
ReflectionPolicy.CheckSource(source + "Scripts");
if (args.Length == 0) return;

string folder = Path.GetFullPath(args[0]);
string Mod(string ext) => Path.Combine(folder, id + "." + ext);
string[] expected = ["dll","json","pck"];
if (!Directory.EnumerateFileSystemEntries(folder).ToHashSet().SetEquals(expected.Select(Mod)))
    throw new InvalidDataException("Unexpected or missing staged files");
if (!manifest.SequenceEqual(File.ReadAllBytes(Mod("json"))) ||
    AssemblyName.GetAssemblyName(Mod("dll")).Version?.ToString(3) != version ||
    AssemblyName.GetAssemblyName(Mod("dll")).Name != id)
    throw new InvalidDataException("Wrong staged version or assembly");
using (var pe = new PEReader(File.OpenRead(Mod("dll"))))
{
    var metadata = pe.GetMetadataReader();
    ProcessPolicy.Check(metadata);
    ReflectionPolicy.CheckAssembly(pe, metadata);
    if (pe.PEHeaders.CorHeader is not { } header || !header.Flags.HasFlag(CorFlags.ILOnly)
        || header.ManagedNativeHeaderDirectory.Size != 0 || metadata.ManifestResources.Count != 0)
        throw new InvalidDataException("Unexpected native or embedded payload");
    int bodies = 0;
    foreach (var h in metadata.MethodDefinitions)
    {
        var m = metadata.GetMethodDefinition(h);
        if (m.Attributes.HasFlag(MethodAttributes.PinvokeImpl)) throw new InvalidDataException("P/Invoke");
        if (m.RelativeVirtualAddress != 0) { pe.GetMethodBody(m.RelativeVirtualAddress); bodies++; }
    }
    var types = metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name)).ToHashSet();
    var defined = metadata.TypeDefinitions.Select(h => metadata.GetString(metadata.GetTypeDefinition(h).Name)).ToHashSet();
    if (defined.Contains("DirectLaneLab") || !defined.Contains("WorkshopStorage") ||
        defined.Contains("RoomCodeEnvelope") || defined.Contains("EasyTierRoomStore"))
        throw new InvalidDataException("Wrong edition or test code in DLL");
    Console.WriteLine($"PASS ILOnly and {bodies} method bodies without native imports or embedded resources");
    {
        foreach (var name in new[] { "File", "FileInfo", "FileStream", "Directory", "DirectoryInfo", "Path",
            "FileAccess", "DirAccess", "Process", "ProcessStartInfo", "NativeLibrary", "DynamicMethod",
            "AssemblyBuilder", "TypeBuilder", "DynamicMethodDefinition", "AssemblyLoadContext",
            "DllImportAttribute", "LibraryImportAttribute" })
            if (types.Contains(name)) throw new InvalidDataException(name);
        foreach (var h in metadata.MemberReferences)
        {
            var m = metadata.GetMemberReference(h);
            var name = metadata.GetString(m.Name);
            if (m.Parent.Kind != HandleKind.TypeReference) continue;
            var owner = metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)m.Parent).Name);
            if (name is "LoadResourcePack" or "ShellOpen" or "GlobalizePath" or "GetFolderPath" or "CreateProcess" or "TypeByName"
                || (owner == "Type" && name == "GetType")
                || owner == "Assembly" && name.StartsWith("Load")) throw new InvalidDataException(owner+"."+name);
        }
        if (!types.Contains("ModStorage") || !types.Contains("SaveManager")) throw new InvalidDataException("Missing game API");
        Console.WriteLine("PASS workshop storage APIs and restricted reference checks");
    }
}
using (var pack = new BinaryReader(File.OpenRead(Mod("pck"))))
{
    // Godot 4.5 PCK v3, unencrypted with relative offsets.
    if (pack.ReadUInt32() != 0x43504447 || pack.ReadUInt32() != 3 || pack.ReadUInt32() != 4)
        throw new InvalidDataException("Unsupported PCK");
    pack.BaseStream.Position = 20;
    if (pack.ReadUInt32() != 2) throw new InvalidDataException("Unexpected flags");
    long start = pack.ReadInt64(), directory = pack.ReadInt64();
    if (start != 128 || directory < start || directory >= pack.BaseStream.Length)
        throw new InvalidDataException("Unexpected PCK layout");
    pack.BaseStream.Position = directory;
    var assets = new HashSet<string> { "easytier-app-icon.png", "easytier-spire-art.webp", "network-awards.png", "twemoji-colr.ttf" };
    if (pack.ReadUInt32() != assets.Count) throw new InvalidDataException("Unexpected asset count");
    long next = start;
    while (assets.Count > 0)
    {
        int length = pack.ReadInt32();
        if (length is < 1 or > 256) throw new InvalidDataException("Invalid path length");
        string path = System.Text.Encoding.UTF8.GetString(pack.ReadBytes(length)).TrimEnd('\0');
        string file = Path.GetFileName(path);
        if (!assets.Remove(file) || path != id + "/" + file)
            throw new InvalidDataException(path);
        byte[] data = File.ReadAllBytes(source + "assets/" + id + "/" + file);
        if (file == "network-awards.png" && (data.Length < 24 ||
            !data.AsSpan(0,8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            !data.AsSpan(12,4).SequenceEqual("IHDR"u8) ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16,4)) != 432 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20,4)) != 144))
            throw new InvalidDataException("Expected 6×2 grid of 72 px award icons");
        if (file == "twemoji-colr.ttf")
        {
            if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual(new byte[] { 0x00, 0x01, 0x00, 0x00 }))
                throw new InvalidDataException("Expected TrueType sfnt header for twemoji-colr.ttf");
            int tableCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
            if (data.Length < 12 + tableCount * 16)
                throw new InvalidDataException("Truncated OpenType table directory in twemoji-colr.ttf");
            bool hasColrV0 = false, hasCpal = false;
            for (int t = 0; t < tableCount; t++)
            {
                ReadOnlySpan<byte> rec = data.AsSpan(12 + t * 16, 16);
                if (rec[..4].SequenceEqual("COLR"u8))
                {
                    int colrOff = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(8, 4));
                    if (colrOff >= 0 && colrOff + 2 <= data.Length &&
                        System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(colrOff, 2)) == 0)
                        hasColrV0 = true;
                }
                else if (rec[..4].SequenceEqual("CPAL"u8))
                {
                    hasCpal = true;
                }
            }
            if (!hasColrV0 || !hasCpal)
                throw new InvalidDataException("Expected COLR v0 + CPAL tables in twemoji-colr.ttf");
        }
        if (pack.ReadInt64() != next - start || pack.ReadInt64() != data.Length ||
            !pack.ReadBytes(16).SequenceEqual(MD5.HashData(data)) || pack.ReadUInt32() != 0)
            throw new InvalidDataException("Unexpected PCK entry " + path);
        long cursor = pack.BaseStream.Position;
        pack.BaseStream.Position = next;
        int padding = (32 - data.Length % 32) % 32;
        if (!pack.ReadBytes(data.Length).SequenceEqual(data) || pack.ReadBytes(padding).Any(b => b != 0))
            throw new InvalidDataException("Asset mismatch " + path);
        next = pack.BaseStream.Position;
        pack.BaseStream.Position = cursor;
    }
    if (next != directory || pack.BaseStream.Position != pack.BaseStream.Length)
        throw new InvalidDataException("Extra PCK data");
}
Console.WriteLine("PASS channel, staged assembly, PCK paths, hashes and exact asset bytes");
foreach (bool steam in new[] {false,true})
{
    string suffix = steam ? "workshop" : "github";
    string output = Path.Combine(folder, "..", $"sts2-lan-connect-v{version}-{suffix}.zip");
    string temp = output + "." + Guid.NewGuid() + ".tmp";
    var contents = expected.Select(Mod).ToDictionary(p => (steam ? "content/" : id + "/") + Path.GetFileName(p));
    foreach (string file in notices) contents.Add((steam ? "" : id + "/") + "notices/" + file, file);
    try
    {
        using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            foreach (var entry in contents)
            {
                var item = archive.CreateEntry(entry.Key);
                item.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var input = File.OpenRead(entry.Value);
                using var stream = item.Open();
                input.CopyTo(stream);
            }
        using (var archive = ZipFile.OpenRead(temp))
            foreach (var entry in contents)
            {
                using var zipped = archive.GetEntry(entry.Key)!.Open();
                using var original = File.OpenRead(entry.Value);
                if (!SHA256.HashData(zipped).SequenceEqual(SHA256.HashData(original)))
                    throw new InvalidDataException(entry.Key);
            }
        File.Move(temp, output, true);
    }
    finally { File.Delete(temp); }
    using var package = File.OpenRead(output);
    File.WriteAllText(output + ".sha256", $"{Convert.ToHexStringLower(SHA256.HashData(package))}  {Path.GetFileName(output)}\n");
    Console.WriteLine("PASS verified ZIP contents and generated SHA256");
}
