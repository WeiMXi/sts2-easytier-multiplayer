namespace MegaCrit.Sts2.Core.Logging
{
    public static class Log
    {
        public static void Warn(string text) => Console.Error.WriteLine(text);
    }
}

// No game data or user preferences are touched by the storage fixture.
namespace MegaCrit.Sts2.Core.Modding
{
    internal sealed class ModStorage
    {
        private static readonly ModStorage Instance = new();
        private readonly Dictionary<string, string> files = new();
        internal static ModStorage For(string id) => Instance;
        internal bool Exists(string name) => files.ContainsKey(name);
        internal string? ReadText(string name) => files.GetValueOrDefault(name);
        internal bool RejectWrite { get; set; }
        internal Action? OnWrite { get; set; }
        internal bool WriteText(string name, string text)
        {
            OnWrite?.Invoke();
            if (RejectWrite) throw new IOException("simulated write failure");
            files[name] = text;
            return true;
        }
        internal bool WriteBytes(string name,byte[] bytes)
        {
            OnWrite?.Invoke();
            if(RejectWrite)return false;
            files[name]=Convert.ToBase64String(bytes);
            return true;
        }
        internal void WriteLog(string message) => WriteText("log.txt", message);
        internal void Delete(string name) => files.Remove(name);
    }
}
