using System;
using System.Collections.Generic;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

internal sealed class StructureEntry
{
    public string Path;
    public string Value;
}

internal sealed class StructureChange
{
    public string Path;
    public string Before;
    public string After;
}

/// <summary>
/// Whole-tree snapshot of the *string* fields of an assets file.
///
/// HotswapTool rewrites exactly three things, all of them strings: the PipelineManager
/// blueprintId, the AssetBundle identity strings and the root GameObject name. Before this
/// existed the only checks were "these fields hold the expected values afterwards" and "the
/// count of replaced strings in the AssetBundle was at least two". Neither says that nothing
/// *else* changed, so a bug in the recursive replacer could quietly damage an unrelated
/// string (a shader keyword, an animation path, a licence URL) and the upload would still
/// pass verification.
///
/// Only strings are captured on purpose. Capturing every scalar made the snapshot grow with
/// the geometry: a single 148 MB avatar expands to ~7 million numeric fields (mesh vertices,
/// normals, UVs, bone weights), which costs gigabytes and kills the process while packing.
/// Numeric data is not what the patcher touches, so it is not what needs guarding.
/// </summary>
internal static class StructureSnapshot
{
    /// <summary>Upper bound on the fields visited per asset; mesh-sized arrays trip this and are skipped.</summary>
    private const int MaxFieldsPerAsset = 250000;

    /// <summary>Upper bound on captured entries for the whole file, so memory stays bounded.</summary>
    private const int MaxEntries = 400000;

    public static List<StructureEntry> Capture(AssetsManager am, AssetsFileInstance assets)
    {
        int skippedAssets;
        return Capture(am, assets, out skippedAssets);
    }

    /// <param name="skippedAssets">
    /// Assets that were too large to walk (or could not be read). Their strings are not
    /// covered by the diff; the caller reports the count.
    /// </param>
    public static List<StructureEntry> Capture(AssetsManager am, AssetsFileInstance assets, out int skippedAssets)
    {
        skippedAssets = 0;
        var entries = new List<StructureEntry>();
        if (am == null || assets == null) return entries;

        foreach (var info in assets.file.AssetInfos)
        {
            // Only the types this patcher can touch, plus every script component (MonoBehaviour),
            // are walked. Reading anything else means GetBaseField building a field object per
            // array element - a 148 MB avatar carries ~7 million of them across its meshes and
            // animation curves - which is both slow and enough memory to kill the process.
            if (!IsInspectedType(info.TypeId)) { skippedAssets++; continue; }

            AssetTypeValueField root;
            try { root = am.GetBaseField(assets, info); }
            catch { skippedAssets++; continue; }
            if (root == null) { skippedAssets++; continue; }

            var pending = new Stack<KeyValuePair<AssetTypeValueField, string>>();
            pending.Push(new KeyValuePair<AssetTypeValueField, string>(
                root, info.TypeId + ":" + info.PathId + ":" + root.FieldName));

            var visited = 0;
            var tooLarge = false;

            while (pending.Count > 0)
            {
                var item = pending.Pop();
                var field = item.Key;
                if (field == null) continue;

                if (++visited > MaxFieldsPerAsset) { tooLarge = true; break; }

                var value = ReadString(field);
                if (value != null)
                {
                    entries.Add(new StructureEntry { Path = item.Value, Value = value });
                    if (entries.Count >= MaxEntries) return Finish(entries, skippedAssets);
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

            if (tooLarge) skippedAssets++;
        }

        return Finish(entries, skippedAssets);
    }

    /// <summary>GameObject (names), MonoBehaviour (every avatar script) and AssetBundle (identity strings).</summary>
    private static bool IsInspectedType(int typeId)
    {
        return typeId == 1 || typeId == 43 || typeId == 114 || typeId == 142;
    }

    private static List<StructureEntry> Finish(List<StructureEntry> entries, int skippedAssets)
    {
        entries.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
        return entries;
    }

    /// <summary>
    /// Returns the field as text when it is a string, otherwise null. Pointers and byte blobs
    /// are skipped by construction: their indices are layout data, not content.
    /// </summary>
    private static string ReadString(AssetTypeValueField field)
    {
        var type = field.TypeName;
        if (string.IsNullOrEmpty(type) || type != "string") return null;
        try { return field.AsString; }
        catch { return null; }
    }

    public static List<StructureChange> Diff(List<StructureEntry> before, List<StructureEntry> after)
    {
        var changes = new List<StructureChange>();
        var previous = new Dictionary<string, string>(StringComparer.Ordinal);
        if (before != null)
            foreach (var entry in before)
                previous[entry.Path] = entry.Value;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (after != null)
        {
            foreach (var entry in after)
            {
                seen.Add(entry.Path);
                string old;
                if (!previous.TryGetValue(entry.Path, out old))
                {
                    changes.Add(new StructureChange { Path = entry.Path, Before = null, After = entry.Value });
                    continue;
                }
                if (!string.Equals(old, entry.Value, StringComparison.Ordinal))
                    changes.Add(new StructureChange { Path = entry.Path, Before = old, After = entry.Value });
            }
        }

        if (before != null)
        {
            foreach (var entry in before)
            {
                if (seen.Contains(entry.Path)) continue;
                changes.Add(new StructureChange { Path = entry.Path, Before = entry.Value, After = null });
            }
        }

        changes.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
        return changes;
    }

    /// <summary>
    /// The change set the avatar patch is allowed to produce: the authoritative
    /// blueprintId, the AssetBundle identity strings and the root GameObject name.
    /// </summary>
    public static bool IsExpectedChange(StructureChange change, string oldAvatarId, string newAvatarId, string expectedRootName)
    {
        if (change == null || string.IsNullOrEmpty(change.Path)) return false;

        if (change.Path.IndexOf(".blueprintId[", StringComparison.Ordinal) >= 0)
            return string.Equals(change.Before, oldAvatarId, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(change.After, newAvatarId, StringComparison.OrdinalIgnoreCase);

        // Everything on the AssetBundle asset is identity text: m_Name, m_AssetBundleName,
        // m_Dependencies, m_AssetBundleVariant and the m_Container keys all carry the id.
        if (change.Path.StartsWith("142:", StringComparison.Ordinal))
            return IsIdOnlyRewrite(change.Before, change.After, oldAvatarId, newAvatarId);

        if (change.Path.IndexOf(".m_AssetBundleName[", StringComparison.Ordinal) >= 0)
            return IsIdOnlyRewrite(change.Before, change.After, oldAvatarId, newAvatarId);

        if (change.Path.IndexOf(".m_Dependencies[", StringComparison.Ordinal) >= 0)
            return IsIdOnlyRewrite(change.Before, change.After, oldAvatarId, newAvatarId);

        if (change.Path.IndexOf(".m_AssetBundleVariant[", StringComparison.Ordinal) >= 0)
            return IsIdOnlyRewrite(change.Before, change.After, oldAvatarId, newAvatarId);

        if (change.Path.StartsWith("1:", StringComparison.Ordinal)
            && change.Path.IndexOf(".m_Name[", StringComparison.Ordinal) >= 0)
        {
            if (string.IsNullOrEmpty(expectedRootName)) return false;
            return string.Equals(change.After, expectedRootName, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsIdOnlyRewrite(string before, string after, string oldAvatarId, string newAvatarId)
    {
        if (before == null || after == null) return false;
        if (string.IsNullOrEmpty(oldAvatarId) || string.IsNullOrEmpty(newAvatarId)) return false;

        var expected = ReplaceOrdinalIgnoreCase(before, oldAvatarId, newAvatarId);
        return string.Equals(expected, after, StringComparison.Ordinal);
    }

    private static string ReplaceOrdinalIgnoreCase(string text, string oldValue, string newValue)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(oldValue)) return text;

        var result = new StringBuilder(text.Length);
        var index = 0;
        while (true)
        {
            var found = text.IndexOf(oldValue, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                result.Append(text, index, text.Length - index);
                break;
            }
            result.Append(text, index, found - index);
            result.Append(newValue);
            index = found + oldValue.Length;
        }
        return result.ToString();
    }

    public static string Describe(IEnumerable<StructureChange> changes, int limit)
    {
        var builder = new StringBuilder();
        var count = 0;
        foreach (var change in changes)
        {
            if (count >= limit)
            {
                builder.Append("...");
                break;
            }
            if (count > 0) builder.Append("; ");
            builder.Append(change.Path)
                   .Append(": ")
                   .Append(change.Before == null ? "<absent>" : change.Before)
                   .Append(" -> ")
                   .Append(change.After == null ? "<absent>" : change.After);
            count++;
        }
        return builder.ToString();
    }
}
