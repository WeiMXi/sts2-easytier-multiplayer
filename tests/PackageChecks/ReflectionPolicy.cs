using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Workshop Rule 2 guard: ensures shipped reflection/Harmony lookups pass
// compile-time string literals (ldstr), never local/parameter variables.
internal static class ReflectionPolicy
{
    private static bool IsBanned(string owner, string name) =>
        (owner == "HarmonyLib.AccessTools" && name == "TypeByName")
        || (owner == "System.Type" && name == "GetType");

    private static bool RequiresLiteralMemberName(string owner, string name, bool hasStringParam) =>
        hasStringParam && (
            (owner == "HarmonyLib.AccessTools" && name is "Method" or "DeclaredMethod" or "Field" or "DeclaredField"
                or "Property" or "PropertyGetter" or "PropertySetter")
            || (owner == "System.Type" && name is "GetMethod" or "GetField" or "GetProperty")
            || (owner == "System.Reflection.Assembly" && name == "GetType")
            || (owner == "HarmonyLib.HarmonyMethod" && name == ".ctor")
        );

    private static bool SignatureHasStringParam(MetadataReader metadata, BlobHandle signatureHandle)
    {
        var reader = metadata.GetBlobReader(signatureHandle);
        var header = reader.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method) return false;
        if (header.IsGeneric) reader.ReadCompressedInteger();
        int paramCount = reader.ReadCompressedInteger();
        // Skip return type
        if (!SkipType(ref reader)) return false;
        for (int i = 0; i < paramCount; i++)
        {
            if (reader.RemainingBytes <= 0) return false;
            byte code = reader.ReadByte();
            if (code == 0x0E) return true; // ELEMENT_TYPE_STRING
            reader.Offset--;
            if (!SkipType(ref reader)) return false;
        }
        return false;
    }

    private static bool SkipType(ref BlobReader reader)
    {
        if (reader.RemainingBytes <= 0) return false;
        byte code = reader.ReadByte();
        switch (code)
        {
            case 0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x07 or 0x08 or 0x09
                or 0x0A or 0x0B or 0x0C or 0x0D or 0x0E or 0x16 or 0x18 or 0x19 or 0x1C:
                return true;
            case 0x0F or 0x10 or 0x1D or 0x45: // PTR, BYREF, SZARRAY, PINNED
                return SkipType(ref reader);
            case 0x11 or 0x12 or 0x13 or 0x1E: // VALUETYPE, CLASS, VAR, MVAR
                reader.ReadCompressedInteger();
                return true;
            case 0x1F or 0x20: // CMOD_REQD, CMOD_OPT
                reader.ReadCompressedInteger();
                return SkipType(ref reader);
            case 0x15: // GENERICINST
                if (!SkipType(ref reader)) return false;
                int argCount = reader.ReadCompressedInteger();
                for (int i = 0; i < argCount; i++)
                    if (!SkipType(ref reader)) return false;
                return true;
            case 0x14: // ARRAY
                if (!SkipType(ref reader)) return false;
                reader.ReadCompressedInteger(); // rank
                int sizes = reader.ReadCompressedInteger();
                for (int i = 0; i < sizes; i++) reader.ReadCompressedInteger();
                int bounds = reader.ReadCompressedInteger();
                for (int i = 0; i < bounds; i++) reader.ReadCompressedSignedInteger();
                return true;
            default:
                return false;
        }
    }

    internal static void CheckAssembly(PEReader pe, MetadataReader metadata)
    {
        int checkedCalls = 0;
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0) continue;
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            var il = body.GetILReader();
            string caller = metadata.GetString(method.Name);
            checkedCalls += ScanMethodIl(metadata, il, caller);
        }
        Console.WriteLine($"PASS IL reflection policy ({checkedCalls} literal reflection lookups verified, no dynamic names or TypeByName)");
    }

    internal static int ScanMethodIl(MetadataReader metadata, BlobReader il, string caller)
    {
        bool sawLdstr = false;
        int checkedCalls = 0;
        while (il.RemainingBytes > 0)
        {
            byte op = il.ReadByte();
            if (op == 0xFE)
            {
                if (il.RemainingBytes <= 0) break;
                byte op2 = il.ReadByte();
                SkipTwoByteOperand(ref il, op2);
                continue;
            }

            if (op == 0x72) // ldstr
            {
                il.ReadInt32();
                sawLdstr = true;
                continue;
            }

            if (op is 0x28 or 0x6F or 0x73) // call, callvirt, newobj
            {
                int token = il.ReadInt32();
                var target = MetadataTokens.EntityHandle(token);
                if (target.Kind == HandleKind.MemberReference)
                {
                    var member = metadata.GetMemberReference((MemberReferenceHandle)target);
                    if (member.Parent.Kind == HandleKind.TypeReference)
                    {
                        var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
                        string owner = metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
                        string name = metadata.GetString(member.Name);
                        if (owner == "System.Type" && name == "GetTypeFromHandle")
                            continue;
                        if (IsBanned(owner, name))
                            throw new InvalidDataException($"Reflection policy: banned call {owner}.{name} in {caller}");
                        if (RequiresLiteralMemberName(owner, name, SignatureHasStringParam(metadata, member.Signature)))
                        {
                            if (!sawLdstr)
                                throw new InvalidDataException($"Reflection policy: non-literal member name passed to {owner}.{name} in {caller}");
                            checkedCalls++;
                        }
                    }
                }
                sawLdstr = false;
                continue;
            }

            SkipSingleByteOperand(ref il, op);
            if (ResetsStatementBoundary(op)) sawLdstr = false;
        }
        return checkedCalls;
    }

    private static bool ResetsStatementBoundary(byte op) => op is
        0x0A or 0x0B or 0x0C or 0x0D or 0x13 or // stloc.*
        0x26 or 0x2A or // pop, ret
        0x2B or 0x2C or 0x2D or 0x2E or 0x2F or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 or 0x35 or 0x36 or 0x37 or // br*.s
        0x38 or 0x39 or 0x3A or 0x3B or 0x3C or 0x3D or 0x3E or 0x3F or 0x40 or 0x41 or 0x42 or 0x43 or 0x44 or // br*
        0x45 or // switch
        0x7D or 0x80; // stfld, stsfld

    private static void SkipSingleByteOperand(ref BlobReader il, byte op)
    {
        switch (op)
        {
            case 0x0E or 0x0F or 0x10 or 0x11 or 0x12 or 0x13 or 0x1F or
                 0x2B or 0x2C or 0x2D or 0x2E or 0x2F or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 or 0x35 or 0x36 or 0x37 or
                 0xDE:
                il.Offset += 1;
                break;
            case 0x20 or 0x22 or 0x27 or 0x28 or 0x29 or
                 0x38 or 0x39 or 0x3A or 0x3B or 0x3C or 0x3D or 0x3E or 0x3F or 0x40 or 0x41 or 0x42 or 0x43 or 0x44 or
                 0x6F or 0x70 or 0x71 or 0x72 or 0x73 or 0x74 or 0x75 or 0x79 or 0x7B or 0x7C or 0x7D or 0x7E or 0x7F or 0x80 or 0x81 or
                 0x8C or 0x8D or 0x8F or 0xA3 or 0xA4 or 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xDD:
                il.Offset += 4;
                break;
            case 0x21 or 0x23:
                il.Offset += 8;
                break;
            case 0x45: // switch
                int count = il.ReadInt32();
                il.Offset += count * 4;
                break;
        }
    }

    private static void SkipTwoByteOperand(ref BlobReader il, byte op2)
    {
        switch (op2)
        {
            case 0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x0E:
                il.Offset += 2;
                break;
            case 0x06 or 0x07 or 0x15 or 0x16 or 0x1C:
                il.Offset += 4;
                break;
            case 0x12 or 0x19: // unaligned., no.
                il.Offset += 1;
                break;
        }
    }

    internal static void CheckSource(string scriptsDir)
    {
        int verified = 0;
        foreach (string file in Directory.EnumerateFiles(scriptsDir, "*.cs", SearchOption.AllDirectories))
        {
            string source = StripComments(File.ReadAllText(file));
            if (source.Contains("AccessTools.TypeByName", StringComparison.Ordinal))
                throw new InvalidDataException($"Source reflection policy: AccessTools.TypeByName in {file}");
            if (source.Contains("Type.GetType(", StringComparison.Ordinal))
                throw new InvalidDataException($"Source reflection policy: Type.GetType in {file}");

            foreach (var (marker, argIndex) in new[]
            {
                ("AccessTools.Method(", 1),
                ("AccessTools.DeclaredMethod(", 1),
                ("AccessTools.Field(", 1),
                ("AccessTools.DeclaredField(", 1),
                ("AccessTools.Property(", 1),
                ("AccessTools.PropertyGetter(", 1),
                ("AccessTools.PropertySetter(", 1),
                ("new HarmonyMethod(", 1),
                (".GetMethod(", 0),
                (".GetField(", 0),
                (".GetProperty(", 0),
                (".Assembly.GetType(", 0),
            })
            {
                int pos = 0;
                while ((pos = source.IndexOf(marker, pos, StringComparison.Ordinal)) >= 0)
                {
                    int openParen = pos + marker.Length - 1;
                    var args = SplitArguments(source, openParen);
                    pos += marker.Length;
                    if (args.Count == 0) continue;
                    int checkIndex = argIndex;
                    if (marker.StartsWith("AccessTools.", StringComparison.Ordinal) && args.Count == 1)
                        checkIndex = 0;
                    if (args.Count <= checkIndex) continue;
                    string arg = args[checkIndex].Trim();
                    // new HarmonyMethod(MethodInfo) has 1 arg; argIndex 1 only applies to (Type, string, ...).
                    if (!IsLiteralStringOrNameof(arg))
                        throw new InvalidDataException($"Source reflection policy: non-literal argument '{arg}' in {marker} at {file}");
                    verified++;
                }
            }
        }
        Console.WriteLine($"PASS source reflection policy ({verified} literal reflection calls verified across {scriptsDir})");
    }

    private static bool IsLiteralStringOrNameof(string expression)
    {
        if (expression.Length >= 2 && expression[0] == '"' && expression[^1] == '"')
        {
            for (int i = 1; i < expression.Length - 1; i++)
            {
                if (expression[i] == '\\') { i++; continue; }
                if (expression[i] == '"') return false;
            }
            return true;
        }
        if (expression.StartsWith("nameof(", StringComparison.Ordinal) && expression.EndsWith(')'))
        {
            int depth = 0;
            for (int i = "nameof".Length; i < expression.Length; i++)
            {
                if (expression[i] == '(') depth++;
                else if (expression[i] == ')')
                {
                    depth--;
                    if (depth == 0 && i != expression.Length - 1) return false;
                }
            }
            return depth == 0;
        }
        return false;
    }

    private static List<string> SplitArguments(string source, int openParenIndex)
    {
        var result = new List<string>();
        int depth = 0, start = openParenIndex + 1;
        bool inString = false, inVerbatim = false, inChar = false;
        for (int i = openParenIndex; i < source.Length; i++)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (inVerbatim)
            {
                if (c == '"' && next == '"') { i++; continue; }
                if (c == '"') inVerbatim = false;
                continue;
            }
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inString = false;
                continue;
            }
            if (inChar)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') inChar = false;
                continue;
            }
            if (c == '@' && next == '"') { inVerbatim = true; i++; continue; }
            if (c == '"') { inString = true; continue; }
            if (c == '\'') { inChar = true; continue; }
            if (c is '(' or '[' or '{') { depth++; continue; }
            if (c is ')' or ']' or '}')
            {
                depth--;
                if (depth == 0)
                {
                    string tail = source[start..i].Trim();
                    if (tail.Length > 0) result.Add(tail);
                    return result;
                }
                continue;
            }
            if (c == ',' && depth == 1)
            {
                result.Add(source[start..i]);
                start = i + 1;
            }
        }
        return result;
    }

    private static string StripComments(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length);
        bool inString = false, inVerbatim = false, inChar = false;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (inVerbatim)
            {
                sb.Append(c);
                if (c == '"' && next == '"') { sb.Append(next); i++; }
                else if (c == '"') inVerbatim = false;
                continue;
            }
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < source.Length) { sb.Append(next); i++; }
                else if (c == '"') inString = false;
                continue;
            }
            if (inChar)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < source.Length) { sb.Append(next); i++; }
                else if (c == '\'') inChar = false;
                continue;
            }
            if (c == '/' && next == '/')
            {
                while (i < source.Length && source[i] != '\n') i++;
                if (i < source.Length) sb.Append('\n');
                continue;
            }
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                i++;
                continue;
            }
            if (c == '@' && next == '"') { inVerbatim = true; sb.Append(c); sb.Append(next); i++; continue; }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == '\'') { inChar = true; sb.Append(c); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    internal static void SelfTest()
    {
        if (!IsBanned("HarmonyLib.AccessTools", "TypeByName") || !IsBanned("System.Type", "GetType"))
            throw new InvalidOperationException("ReflectionPolicy failed banned-call check");
        if (!RequiresLiteralMemberName("HarmonyLib.AccessTools", "Method", true) ||
            !RequiresLiteralMemberName("HarmonyLib.AccessTools", "DeclaredMethod", true) ||
            !RequiresLiteralMemberName("System.Type", "GetMethod", true) ||
            !RequiresLiteralMemberName("HarmonyLib.HarmonyMethod", ".ctor", true) ||
            RequiresLiteralMemberName("HarmonyLib.HarmonyMethod", ".ctor", false))
            throw new InvalidOperationException("ReflectionPolicy failed literal-requirement check");
        if (!IsLiteralStringOrNameof("\"GetPlayerNameRaw\"") ||
            !IsLiteralStringOrNameof("nameof(PlatformUtil.GetPlayerName)") ||
            IsLiteralStringOrNameof("method") ||
            IsLiteralStringOrNameof("writer ? \"WriteUInt\" : \"ReadUInt\"") ||
            IsLiteralStringOrNameof("\"Get\" + suffix + \"Name\"") ||
            IsLiteralStringOrNameof("nameof(A) + dyn + nameof(B)"))
            throw new InvalidOperationException("ReflectionPolicy failed source-literal check");
        Console.WriteLine("PASS reflection policy regression cases");
    }
}
