using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

/// <summary>
/// Looks for the material a locked avatar keeps inside its own package.
///
/// A VRChat menu lock ("输入密码解锁") is a client-side check: the password, or the flag the
/// check flips, has to live in the bundle itself because the avatar runs offline in the client.
/// That means the string is readable from the .vrca without touching the game.
///
/// Two passes, because locks come in two shapes:
///   --scan-fields   walks the asset tree and prints string fields whose name or value looks
///                   like a credential (UdonSharp serialised fields, animator driver inputs).
///   --scan-strings  scans the raw bundle bytes and prints ASCII / UTF-16 strings that look
///                   like a credential (constants baked into an Udon program heap).
/// </summary>
internal static class SecretScan
{
    /// <summary>
    /// Matched against the whole text of a string constant. Kept reasonably specific: short
    /// fragments such as "pin" or "key" appear inside harmless words like "PropInfo".
    /// </summary>
    private static readonly string[] DefaultKeywords =
    {
        "password", "passwd", "passcode", "passphrase", "pass_word", "pwd",
        "unlock", "locked", "secret", "authcode", "answer",
        "密码", "密碼", "解锁", "解鎖", "口令", "暗号"
    };

    /// <summary>Matched against the last segment of a field path, e.g. <c>m_Password</c>.</summary>
    private static readonly string[] DefaultFieldKeywords =
    {
        "password", "passwd", "passcode", "passphrase", "pwd", "pin", "code", "key",
        "unlock", "locked", "secret", "answer", "flag"
    };

    private const int MaxOutput = 120;

    private static bool IsScannedType(int typeId)
    {
        // Only types that can carry gameplay state. Shaders, materials and textures are noise.
        return typeId == 1      // GameObject
               || typeId == 74  // AnimationClip
               || typeId == 90  // Avatar
               || typeId == 91  // Animator
               || typeId == 95  // AnimatorController
               || typeId == 110 // Animation
               || typeId == 111 // AnimatorStateMachine-ish
               || typeId == 114 // MonoBehaviour (UdonSharp behaviour)
               || typeId == 115; // MonoScript
    }

    private static string LastFieldName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        int dot = path.LastIndexOf('.');
        var segment = dot >= 0 ? path.Substring(dot + 1) : path;
        int bracket = segment.IndexOf('[');
        return bracket >= 0 ? segment.Substring(0, bracket) : segment;
    }

    private static bool FieldNameMatches(string path, string[] fieldKeywords)
    {
        var name = LastFieldName(path);
        if (name.Length == 0) return false;
        return MatchesAny(name, fieldKeywords);
    }

    public static string[] ParseKeywords(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return DefaultKeywords;
        var parts = raw.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<string>();
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0) list.Add(trimmed);
        }
        return list.Count == 0 ? DefaultKeywords : list.ToArray();
    }

    private static string[] MergeKeywords(string[] defaults, string[] primary, string extra)
    {
        var list = new List<string>();
        foreach (var k in primary) if (!string.IsNullOrEmpty(k)) list.Add(k);
        if (extra != null)
            foreach (var k in ParseKeywords(extra)) if (!string.IsNullOrEmpty(k)) list.Add(k);
        foreach (var k in defaults) if (!list.Contains(k)) list.Add(k);
        return list.ToArray();
    }

    private static bool MatchesAny(string text, string[] keywords)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var lower = text.ToLowerInvariant();
        foreach (var keyword in keywords)
            if (keyword.Length > 0 && lower.Contains(keyword.ToLowerInvariant())) return true;
        return false;
    }

    /// <summary>4-10 digit run, the usual shape of a numeric keypad code.</summary>
    public static bool LooksLikeNumericCode(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length < 4 || trimmed.Length > 10) return false;
        foreach (var c in trimmed)
            if (c < '0' || c > '9') return false;
        return true;
    }

    public static int RunFields(string inputPath, string tpk, string[] keywords, string extra, bool digits, int limit)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var fieldKeywords = MergeKeywords(DefaultFieldKeywords, keywords, extra);
        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        int found = 0;
        int scanned = 0;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo == null || bun.file.BlockAndDirInfo.DirectoryInfos == null
                ? 0 : bun.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (IsResourceEntry(dirName)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (!IsScannedType(info.TypeId)) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    scanned++;
                    var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
                    pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                        root, info.TypeId + ":" + info.PathId + ":" + root.FieldName));

                    var visited = 0;
                    while (pending.Count > 0)
                    {
                        var item = pending.Pop();
                        var field = item.Key;
                        if (field == null) continue;
                        if (++visited > 120000) break;

                        if (field.TypeName == "string")
                        {
                            string value = null;
                            try { value = field.AsString; } catch { }
                            var valueHit = MatchesAny(value, keywords);
                            var nameHit = FieldNameMatches(item.Value, fieldKeywords);
                            var codeHit = digits && LooksLikeNumericCode(value);
                            if (nameHit || valueHit || codeHit)
                            {
                                found++;
                                if (found <= limit)
                                    Console.WriteLine("FIELD|asset=" + info.TypeId + ":" + info.PathId
                                                      + "|field=" + LastFieldName(item.Value)
                                                      + "|path=" + item.Value
                                                      + "|value=" + OneLine(value));
                            }
                        }

                        if (field.Children == null || field.Children.Count == 0) continue;
                        for (var i = field.Children.Count - 1; i >= 0; i--)
                        {
                            var child = field.Children[i];
                            if (child == null) continue;
                            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                                child, item.Value + "." + child.FieldName + "[" + i + "]"));
                        }
                    }
                }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        Console.WriteLine("SUMMARY|assets=" + scanned + "|hits=" + found + (found > limit ? "|truncated=yes" : ""));
        Console.WriteLine("HINT|字段命中即为可读的明文/code；UdonSharp 的密码常量通常就在 m_ 开头的 string 字段里。");
        return found > 0 ? 0 : 1;
    }

    public static int RunStrings(string inputPath, string tpk, string[] keywords, string extra, bool digits, int limit)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        int hits = 0;
        try
        {
            var reader = bun.file.DataReader;
            long originalPosition = reader.Position;
            reader.Position = 0;
            try
            {
                const int chunkSize = 4 * 1024 * 1024;
                var buffer = new byte[chunkSize + 256];
                var text = new StringBuilder();
                var wide = new StringBuilder();
                long chunkStart = 0;
                int carry = 0;

                while (true)
                {
                    int read = reader.Read(buffer, carry, chunkSize);
                    if (read <= 0) break;
                    int length = carry + read;

                    ScanAscii(buffer, length, chunkStart - carry, keywords, extra, digits, ref hits, limit);
                    ScanUtf16(buffer, length, chunkStart - carry, keywords, extra, digits, ref hits, limit);

                    // Keep the tail so a string split across the boundary is still reported.
                    carry = Math.Min(256, length);
                    Buffer.BlockCopy(buffer, length - carry, buffer, 0, carry);
                    chunkStart += length - carry;
                }
            }
            finally
            {
                try { reader.Position = originalPosition; } catch { }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        Console.WriteLine("SUMMARY|strings-hits=" + hits + (hits > limit ? "|truncated=yes" : ""));
        return hits > 0 ? 0 : 1;
    }

    /// <summary>
    /// Finds an integer constant anywhere in the asset tree. A keypad lock usually compares the
    /// entered code against a serialised int or an animator transition value, so matching the
    /// candidate number tells you whether the code really is baked into the package.
    /// </summary>
    public static int RunNumber(string inputPath, string tpk, long target, int limit)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        int found = 0;
        int scanned = 0;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo == null || bun.file.BlockAndDirInfo.DirectoryInfos == null
                ? 0 : bun.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (IsResourceEntry(dirName)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId == 43 || info.TypeId == 28) continue; // mesh / texture: no gameplay data
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    scanned++;
                    var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
                    pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                        root, info.TypeId + ":" + info.PathId + ":" + root.FieldName));

                    var visited = 0;
                    while (pending.Count > 0)
                    {
                        var item = pending.Pop();
                        var field = item.Key;
                        if (field == null) continue;
                        if (++visited > 400000) break;

                        if (IsIntegerType(field.TypeName))
                        {
                            long value;
                            if (TryReadInteger(field, out value) && value == target)
                            {
                                found++;
                                if (found <= limit)
                                    Console.WriteLine("NUM|asset=" + info.TypeId + ":" + info.PathId
                                                      + "|path=" + item.Value
                                                      + "|type=" + field.TypeName
                                                      + "|value=" + value);
                            }
                        }

                        if (field.Children == null || field.Children.Count == 0) continue;
                        for (var i = field.Children.Count - 1; i >= 0; i--)
                        {
                            var child = field.Children[i];
                            if (child == null) continue;
                            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                                child, item.Value + "." + child.FieldName + "[" + i + "]"));
                        }
                    }
                }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        Console.WriteLine("SUMMARY|assets=" + scanned + "|number-hits=" + found);
        return found > 0 ? 0 : 1;
    }

    /// <summary>
    /// Lists every integer field value of one asset type. AnimatorControllers keep their state
    /// machine thresholds here (m_EventTreshold / m_ConditionMode), which is where a digit-by-digit
    /// keypad comparison hides when the code never appears as a plain string.
    /// </summary>
    public static int RunInts(string inputPath, string tpk, int typeId, int limit, string filter)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        int printed = 0;
        int assets = 0;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo == null || bun.file.BlockAndDirInfo.DirectoryInfos == null
                ? 0 : bun.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (IsResourceEntry(dirName)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (typeId >= 0 && info.TypeId != typeId) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    assets++;
                    var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
                    pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                        root, info.TypeId + ":" + info.PathId + ":" + root.FieldName));
                    int visited = 0;
                    while (pending.Count > 0)
                    {
                        var item = pending.Pop();
                        var field = item.Key;
                        if (field == null) continue;
                        if (++visited > 400000) break;

                        if (IsNumericType(field.TypeName))
                        {
                            string rendered = null;
                            if (field.TypeName == "bool")
                            {
                                try { rendered = field.AsBool ? "true" : "false"; } catch { }
                            }
                            else if (IsIntegerType(field.TypeName))
                            {
                                long number;
                                if (TryReadInteger(field, out number)) rendered = number.ToString(CultureInfo.InvariantCulture);
                            }
                            else
                            {
                                try { rendered = field.AsFloat.ToString("R", CultureInfo.InvariantCulture); }
                                catch { }
                            }

                            if (rendered != null && (filter.Length == 0 || item.Value.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                printed++;
                                if (printed <= limit)
                                    Console.WriteLine("INT|asset=" + info.TypeId + ":" + info.PathId
                                                      + "|path=" + item.Value
                                                      + "|value=" + rendered);
                            }
                        }

                        if (field.Children == null || field.Children.Count == 0) continue;
                        for (var i = field.Children.Count - 1; i >= 0; i--)
                        {
                            var child = field.Children[i];
                            if (child == null) continue;
                            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                                child, item.Value + "." + child.FieldName + "[" + i + "]"));
                        }
                    }
                }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        Console.WriteLine("SUMMARY|assets=" + assets + "|ints=" + printed);
        return 0;
    }

    /// <summary>
    /// Lists the string fields of one asset type, so a class name or state table can be read
    /// without guessing keywords.
    /// </summary>
    public static int RunTypeStrings(string inputPath, string tpk, int typeId, int limit)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        int printed = 0;
        int assets = 0;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo == null || bun.file.BlockAndDirInfo.DirectoryInfos == null
                ? 0 : bun.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (IsResourceEntry(dirName)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (typeId >= 0 && info.TypeId != typeId) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    assets++;
                    var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
                    pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                        root, info.TypeId + ":" + info.PathId + ":" + root.FieldName));
                    int visited = 0;
                    while (pending.Count > 0)
                    {
                        var item = pending.Pop();
                        var field = item.Key;
                        if (field == null) continue;
                        if (++visited > 400000) break;

                        if (field.TypeName == "string")
                        {
                            string value = null;
                            try { value = field.AsString; } catch { }
                            if (!string.IsNullOrEmpty(value))
                            {
                                printed++;
                                if (printed <= limit)
                                    Console.WriteLine("STRF|asset=" + info.TypeId + ":" + info.PathId
                                                      + "|path=" + item.Value
                                                      + "|value=" + OneLine(value));
                            }
                        }

                        if (field.Children == null || field.Children.Count == 0) continue;
                        for (var i = field.Children.Count - 1; i >= 0; i--)
                        {
                            var child = field.Children[i];
                            if (child == null) continue;
                            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                                child, item.Value + "." + child.FieldName + "[" + i + "]"));
                        }
                    }
                }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        Console.WriteLine("SUMMARY|assets=" + assets + "|strings=" + printed);
        return 0;
    }

    /// <summary>
    /// Prints every printable ASCII run inside one decompressed byte window. Handy when a scan
    /// points at a symbol table and the surrounding text has to be read in context.
    /// </summary>
    public static int RunWindow(string inputPath, long offset, int length, int minLength)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var am = new AssetsManager();
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        try
        {
            var reader = bun.file.DataReader;
            reader.Position = offset;
            var buffer = reader.ReadBytes(length);
            var current = new StringBuilder();
            for (int i = 0; i < buffer.Length; i++)
            {
                byte b = buffer[i];
                if (b >= 0x20 && b <= 0x7E)
                {
                    current.Append((char)b);
                    continue;
                }

                if (current.Length >= minLength)
                    Console.WriteLine("WIN|0x" + (offset + i - current.Length).ToString("X") + "|" + current.ToString());
                current.Length = 0;
            }
            if (current.Length >= minLength)
                Console.WriteLine("WIN|0x" + (offset + buffer.Length - current.Length).ToString("X") + "|" + current.ToString());
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }
        return 0;
    }
    /// <summary>
    /// Rebuilds a keypad code from an AnimatorController. These locks do not store the code as a
    /// constant: every state branches on "Passcode != digit", so the digits are the transition
    /// thresholds. Walking the states in order yields the code.
    /// </summary>
    public static int RunSolveLock(string inputPath, string tpk, int limit)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var statePattern = new Regex(
            @"m_StateConstantArray\[\d+\]\.Array\[\d+\]\.data\[(\d+)\]\.data\[\d+\]\.m_Name(?:\[\d+\])?$");
        var conditionPattern = new Regex(
            @"m_StateConstantArray\[\d+\]\.Array\[\d+\]\.data\[(\d+)\]\.data\[\d+\]\.m_TransitionConstantArray\[\d+\]\.Array\[\d+\]\.data\[(\d+)\]\.data\[\d+\]\.m_ConditionConstantArray\[\d+\]\.Array\[\d+\]\.data\[(\d+)\]\.data\[\d+\]\.(m_ConditionMode|m_EventThreshold)(?:\[\d+\])?$");

        var stateNames = new Dictionary<int, string>();
        var modes = new Dictionary<string, int>();
        var thresholds = new Dictionary<string, double>();
        var order = new List<string>();

        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo == null || bun.file.BlockAndDirInfo.DirectoryInfos == null
                ? 0 : bun.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (IsResourceEntry(dirName)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId != 91) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
                    pending.Push(new KeyValuePair<AssetTypeValueField, string>(root, root.FieldName));
                    int visited = 0;
                    while (pending.Count > 0)
                    {
                        var item = pending.Pop();
                        var field = item.Key;
                        if (field == null) continue;
                        if (++visited > 800000) break;

                        var path = item.Value;

                        var stateMatch = statePattern.Match(path);
                        if (stateMatch.Success && field.TypeName == "string")
                        {
                            int stateIndex;
                            if (int.TryParse(stateMatch.Groups[1].Value, out stateIndex))
                            {
                                string name = null;
                                try { name = field.AsString; } catch { }
                                if (!string.IsNullOrEmpty(name) && !stateNames.ContainsKey(stateIndex))
                                    stateNames[stateIndex] = name;
                            }
                        }

                        var conditionMatch = conditionPattern.Match(path);
                        if (conditionMatch.Success)
                        {
                            string key = conditionMatch.Groups[1].Value + "|"
                                         + conditionMatch.Groups[2].Value + "|"
                                         + conditionMatch.Groups[3].Value;
                            var member = conditionMatch.Groups[4].Value;
                            if (member == "m_ConditionMode" && IsIntegerType(field.TypeName))
                            {
                                long mode;
                                if (TryReadInteger(field, out mode))
                                {
                                    if (!modes.ContainsKey(key)) order.Add(key);
                                    modes[key] = (int)mode;
                                }
                            }
                            else if (member == "m_EventThreshold")
                            {
                                double value;
                                try { value = field.AsFloat; }
                                catch { value = 0; }
                                if (!thresholds.ContainsKey(key)) order.Add(key);
                                thresholds[key] = value;
                            }
                        }

                        if (field.Children == null || field.Children.Count == 0) continue;
                        for (var i = field.Children.Count - 1; i >= 0; i--)
                        {
                            var child = field.Children[i];
                            if (child == null) continue;
                            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                                child, path + "." + child.FieldName + "[" + i + "]"));
                        }
                    }

                    var printed = new List<string>();
                    var digits = new List<KeyValuePair<int, int>>();
                    foreach (var key in order)
                    {
                        var parts = key.Split('|');
                        int stateIndex;
                        int transIndex;
                        int.TryParse(parts[0], out stateIndex);
                        int.TryParse(parts[1], out transIndex);

                        int mode = modes.ContainsKey(key) ? modes[key] : -1;
                        double threshold = thresholds.ContainsKey(key) ? thresholds[key] : double.NaN;

                        string stateName;
                        if (!stateNames.TryGetValue(stateIndex, out stateName)) stateName = "";

                        if (printed.Count < limit)
                        {
                            printed.Add("STATE|k=" + stateIndex + "|t=" + transIndex
                                        + "|name=" + OneLine(stateName)
                                        + "|mode=" + mode
                                        + "|threshold=" + threshold.ToString("R", CultureInfo.InvariantCulture));
                        }

                        // mode 2 = IfNot: "Passcode != digit" is the wrong-digit exit of that state.
                        if (mode == 2 && threshold >= 1 && threshold <= 9 && threshold == Math.Floor(threshold))
                            digits.Add(new KeyValuePair<int, int>(stateIndex, (int)threshold));
                    }

                    foreach (var line in printed) Console.WriteLine(line);

                    digits.Sort(delegate (KeyValuePair<int, int> a, KeyValuePair<int, int> b)
                    {
                        return a.Key.CompareTo(b.Key);
                    });

                    if (digits.Count > 0)
                    {
                        var code = new StringBuilder();
                        foreach (var pair in digits) code.Append(pair.Value);
                        Console.WriteLine("PASSWORD|" + code + "|digits=" + digits.Count);
                    }
                    else
                    {
                        Console.WriteLine("PASSWORD|none|digits=0");
                    }
                }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        return 0;
    }

    private static bool IsNumericType(string typeName)
    {
        return IsIntegerType(typeName) || typeName == "bool" || typeName == "float" || typeName == "double" || typeName == "Single" || typeName == "Decimal";
    }

    private static bool IsIntegerType(string typeName)
    {
        return typeName == "SInt8" || typeName == "SInt16" || typeName == "SInt32" || typeName == "SInt64"
               || typeName == "UInt8" || typeName == "UInt16" || typeName == "UInt32" || typeName == "UInt64";
    }

    private static bool TryReadInteger(AssetTypeValueField field, out long value)
    {
        value = 0;
        try
        {
            switch (field.TypeName)
            {
                case "UInt64": value = (long)field.AsULong; return true;
                case "UInt32": value = field.AsUInt; return true;
                case "UInt16": value = field.AsUShort; return true;
                case "UInt8": value = field.AsByte; return true;
                default: value = field.AsLong; return true;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Dumps every binary blob (TypelessData) carried by MonoBehaviour behaviours — Udon's
    /// serialized program and UdonSharp's public-variable block live there, and a lock that
    /// never shows up as a plain string field usually keeps its code inside that block.
    /// </summary>
    public static int RunUdon(string inputPath, string tpk, int limit)
    {
        if (string.IsNullOrEmpty(inputPath) || !System.IO.File.Exists(inputPath))
        {
            Console.WriteLine("ERROR|input-not-found|" + inputPath);
            return 2;
        }

        var am = new AssetsManager();
        am.LoadClassPackage(tpk);
        var opened = Program.OpenForReading(am, inputPath);
        var bun = opened.Bundle;
        int blobs = 0;
        try
        {
            int dirCount = bun.file.BlockAndDirInfo == null || bun.file.BlockAndDirInfo.DirectoryInfos == null
                ? 0 : bun.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < dirCount; index++)
            {
                var dirName = bun.file.BlockAndDirInfo.DirectoryInfos[index].Name ?? "";
                if (IsResourceEntry(dirName)) continue;

                AssetsFileInstance afi;
                try { afi = am.LoadAssetsFileFromBundle(bun, index, true); }
                catch { continue; }
                if (afi == null || afi.file == null) continue;

                foreach (var info in afi.file.AssetInfos)
                {
                    if (info.TypeId != 114) continue;
                    AssetTypeValueField root;
                    try { root = am.GetBaseField(afi, info); }
                    catch { continue; }
                    if (root == null) continue;

                    var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
                    pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                        root, info.TypeId + ":" + info.PathId + ":" + root.FieldName));
                    int visited = 0;
                    while (pending.Count > 0)
                    {
                        var item = pending.Pop();
                        var field = item.Key;
                        if (field == null) continue;
                        if (++visited > 20000) break;

                        if (field.TypeName == "TypelessData")
                        {
                            byte[] bytes;
                            if (TryGetBytes(field, out bytes) && bytes != null && bytes.Length > 0)
                            {
                                blobs++;
                                if (blobs <= limit)
                                {
                                    Console.WriteLine("BLOB|asset=" + info.TypeId + ":" + info.PathId
                                                      + "|path=" + item.Value
                                                      + "|len=" + bytes.Length
                                                      + "|head=" + ToHex(bytes, 96));
                                    foreach (var text in PrintableStrings(bytes, 4, 40, 200))
                                        Console.WriteLine("  TEXT|" + text);
                                }
                            }
                        }

                        if (field.Children == null || field.Children.Count == 0) continue;
                        for (var i = field.Children.Count - 1; i >= 0; i--)
                        {
                            var child = field.Children[i];
                            if (child == null) continue;
                            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                                child, item.Value + "." + child.FieldName + "[" + i + "]"));
                        }
                    }
                }
            }
        }
        finally
        {
            opened.Dispose();
            try { am.UnloadAll(); } catch { }
        }

        Console.WriteLine("SUMMARY|blobs=" + blobs);
        return 0;
    }

    private static bool TryGetBytes(AssetTypeValueField field, out byte[] bytes)
    {
        bytes = null;
        try
        {
            bytes = field.AsByteArray;
            if (bytes != null) return true;
        }
        catch { }
        try
        {
            if (field.Value != null)
            {
                bytes = field.Value.AsObject as byte[];
                if (bytes != null) return true;
            }
        }
        catch { }
        return false;
    }

    private static string ToHex(byte[] bytes, int max)
    {
        var sb = new StringBuilder();
        int count = Math.Min(max, bytes.Length);
        for (int i = 0; i < count; i++) sb.Append(bytes[i].ToString("x2"));
        if (bytes.Length > max) sb.Append("...");
        return sb.ToString();
    }

    private static List<string> PrintableStrings(byte[] bytes, int minLength, int maxCount, int maxLength)
    {
        var found = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < bytes.Length && found.Count < maxCount; i++)
        {
            byte b = bytes[i];
            bool printable = b >= 0x20 && b <= 0x7E;
            if (printable)
            {
                current.Append((char)b);
                if (current.Length > maxLength) current.Length = maxLength;
                continue;
            }

            if (current.Length >= minLength) found.Add(current.ToString());
            current.Length = 0;
        }
        if (current.Length >= minLength && found.Count < maxCount) found.Add(current.ToString());
        return found;
    }

    private static void ScanAscii(byte[] buffer, int length, long baseOffset, string[] keywords, string extra, bool digits,
                                  ref int hits, int limit)
    {
        var builder = new StringBuilder();
        int start = 0;
        for (int i = 0; i < length; i++)
        {
            var b = buffer[i];
            if (b >= 0x20 && b <= 0x7E)
            {
                if (builder.Length == 0) start = i;
                builder.Append((char)b);
                continue;
            }
            Emit(builder, baseOffset + start, keywords, extra, digits, ref hits, limit, "ascii");
            builder.Length = 0;
        }
        Emit(builder, baseOffset + start, keywords, extra, digits, ref hits, limit, "ascii");
    }

    private static void ScanUtf16(byte[] buffer, int length, long baseOffset, string[] keywords, string extra, bool digits,
                                  ref int hits, int limit)
    {
        var builder = new StringBuilder();
        int start = 0;
        for (int i = 0; i + 1 < length; i += 2)
        {
            var low = buffer[i];
            var high = buffer[i + 1];
            if (high == 0 && low >= 0x20 && low <= 0x7E)
            {
                if (builder.Length == 0) start = i;
                builder.Append((char)low);
                continue;
            }
            Emit(builder, baseOffset + start, keywords, extra, digits, ref hits, limit, "utf16");
            builder.Length = 0;
        }
        Emit(builder, baseOffset + start, keywords, extra, digits, ref hits, limit, "utf16");
    }

    private static void Emit(StringBuilder builder, long offset, string[] keywords, string extra, bool digits,
                             ref int hits, int limit, string kind)
    {
        if (builder.Length < 3 || builder.Length > 200) return;
        var text = builder.ToString();
        var hit = MatchesAny(text, keywords)
                  || (extra != null && MatchesAny(text, ParseKeywords(extra)))
                  || (digits && LooksLikeNumericCode(text));
        if (!hit) return;
        hits++;
        if (hits <= limit)
            Console.WriteLine("STR|" + kind + "|offset=0x" + offset.ToString("X", CultureInfo.InvariantCulture)
                              + "|text=" + OneLine(text));
    }

    private static string OneLine(string value)
    {
        if (value == null) return "";
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(c == '\r' || c == '\n' || c == '\t' ? ' ' : c);
        var result = builder.ToString().Trim();
        return result.Length > 160 ? result.Substring(0, 160) + "..." : result;
    }

    private static bool IsResourceEntry(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".assets.resS", StringComparison.OrdinalIgnoreCase);
    }
}
