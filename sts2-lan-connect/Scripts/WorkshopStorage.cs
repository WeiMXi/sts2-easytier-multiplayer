using MegaCrit.Sts2.Core.Modding;

namespace Sts2LanConnect.Scripts;

internal static class WorkshopStorage
{
    internal static ModStorage Data => ModStorage.For("sts2_lan_connect");

    // Missing data means a fresh install. Access errors must never reset seat ownership.
    internal static string? Read(string name, int limit)
    {
        try
        {
            var storage = Data;
            if (!storage.Exists(name)) return null;
            string text = storage.ReadText(name) ?? throw new IOException();
            CheckSize(text, limit);
            return text;
        }
        catch (Exception ex) { throw new IOException("无法读取模组数据。", ex); }
    }

    internal static void Write(string name, string text, int limit)
    {
        try
        {
            CheckSize(text, limit);
            var storage = Data;
            storage.WriteText(name, text);
            if (storage.ReadText(name) != text) throw new IOException("保存校验失败。");
        }
        catch (Exception ex) { throw new IOException("无法保存模组数据。", ex); }
    }

    private static void CheckSize(string text, int limit)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) > limit)
            throw new IOException("模组数据过大。");
    }
}
