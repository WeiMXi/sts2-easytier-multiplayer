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
string[] notices = ["LICENSE", "THIRD_PARTY_NOTICES.md", "third_party/GPL-3.0.txt"];
foreach (string file in notices)
    if (new FileInfo(file).Length == 0) throw new InvalidDataException(file);
Console.WriteLine($"PASS version {version}, manifest and notices");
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
    foreach (var handle in metadata.TypeDefinitions)
        if (metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "DirectLaneLab")
            throw new InvalidDataException("Lab code in release");
}
using (var pack = new BinaryReader(File.OpenRead(Mod("pck"))))
    if (!pack.ReadBytes(4).SequenceEqual("GDPC"u8.ToArray()) || pack.BaseStream.Length < 100)
        throw new InvalidDataException("Invalid PCK header or size");
Console.WriteLine("PASS staged assembly, PCK header and allowed files");

string output = Path.Combine(folder, "..", $"sts2-lan-connect-v{version}-managed.zip");
string temp = output + "." + Guid.NewGuid() + ".tmp";
var contents = expected.Select(Mod).ToDictionary(p => id + "/" + Path.GetFileName(p));
foreach (string file in notices) contents.Add(id + "/notices/" + file, file);
try
{
    using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
        foreach (var entry in contents) archive.CreateEntryFromFile(entry.Value, entry.Key);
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
