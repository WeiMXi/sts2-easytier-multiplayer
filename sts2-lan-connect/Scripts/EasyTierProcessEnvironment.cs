using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierProcessEnvironment
{
    internal static void Clean(ProcessStartInfo process)
    {
        foreach (string key in new List<string>(process.Environment.Keys))
            if (key.StartsWith("ET_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "RUST_LOG", StringComparison.OrdinalIgnoreCase))
                process.Environment.Remove(key);
    }
}
