using System;
using System.Collections.Generic;

internal static class StructureSnapshotTests
{
    private static int _failures;
    private static int _skips;

    private static void Main(string[] args)
    {
        Run("diff-detects-changed-value", DiffDetectsChangedValue);
        Run("diff-detects-added-and-removed", DiffDetectsAddedAndRemoved);
        Run("accepts-blueprint-id-swap", AcceptsBlueprintIdSwap);
        Run("rejects-foreign-change", RejectsForeignChange);
        Run("accepts-bundle-name-rewrite", AcceptsBundleNameRewrite);
        Run("rejects-bundle-name-other-edit", RejectsBundleNameOtherEdit);
        Run("accepts-root-name", AcceptsRootName);
        Run("rejects-name-on-non-gameobject", RejectsNameOnNonGameObject);
        Run("describe-truncates", DescribeTruncates);

        Console.WriteLine();
        Console.WriteLine("failures=" + _failures + " skips=" + _skips);
        Environment.Exit(_failures == 0 ? 0 : 1);
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
        }
        catch (SkipException skip)
        {
            _skips++;
            Console.WriteLine("SKIP " + name + ": " + skip.Message);
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine("FAIL " + name + ": " + ex.Message);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static StructureEntry E(string path, string value)
    {
        return new StructureEntry { Path = path, Value = value };
    }

    private static void DiffDetectsChangedValue()
    {
        var before = new List<StructureEntry> { E("1:5:Base.m_Name[0]", "old"), E("114:7:Base.blueprintId[0]", "avtr_aaaa") };
        var after = new List<StructureEntry> { E("1:5:Base.m_Name[0]", "new"), E("114:7:Base.blueprintId[0]", "avtr_bbbb") };
        var changes = StructureSnapshot.Diff(before, after);
        Assert(changes.Count == 2, "expected 2 changes, got " + changes.Count);
        Assert(changes.Exists(c => c.Path == "1:5:Base.m_Name[0]"), "root name change missing from diff");
        Assert(changes.Exists(c => c.Path == "114:7:Base.blueprintId[0]"), "blueprintId change missing from diff");
    }

    private static void DiffDetectsAddedAndRemoved()
    {
        var before = new List<StructureEntry> { E("a", "1") };
        var after = new List<StructureEntry> { E("b", "2") };
        var changes = StructureSnapshot.Diff(before, after);
        Assert(changes.Count == 2, "expected 2 changes, got " + changes.Count);
        Assert(changes[0].Path == "a" && changes[0].After == null, "removal not reported");
        Assert(changes[1].Path == "b" && changes[1].Before == null, "addition not reported");
    }

    private static void AcceptsBlueprintIdSwap()
    {
        var change = new StructureChange { Path = "114:-42:Base.blueprintId[0]", Before = "avtr_1111", After = "avtr_2222" };
        Assert(StructureSnapshot.IsExpectedChange(change, "avtr_1111", "avtr_2222", "root"), "blueprintId swap rejected");
    }

    private static void RejectsForeignChange()
    {
        var change = new StructureChange { Path = "21:-9:Base.m_ShaderKeywords[0].data[1]", Before = "LIGHTMAP_ON", After = "LIGHTMAP_OFF" };
        Assert(!StructureSnapshot.IsExpectedChange(change, "avtr_1111", "avtr_2222", "root"), "unrelated field accepted");
    }

    private static void AcceptsBundleNameRewrite()
    {
        var change = new StructureChange
        {
            Path = "142:-7:Base.m_AssetBundleName[0]",
            Before = "prefab-id-v1_avtr_1111-1111-1111-1111-111111111111.prefab.unity3d",
            After = "prefab-id-v1_avtr_2222-2222-2222-2222-222222222222.prefab.unity3d"
        };
        Assert(StructureSnapshot.IsExpectedChange(change, "avtr_1111-1111-1111-1111-111111111111", "avtr_2222-2222-2222-2222-222222222222", "root"), "bundle rename rejected");
    }

    private static void RejectsBundleNameOtherEdit()
    {
        var change = new StructureChange
        {
            Path = "142:-7:Base.m_AssetBundleName[0]",
            Before = "prefab-id-v1_avtr_1111.prefab.unity3d",
            After = "something-else.unity3d"
        };
        Assert(!StructureSnapshot.IsExpectedChange(change, "avtr_1111", "avtr_2222", "root"), "unrelated bundle edit accepted");
    }

    private static void AcceptsRootName()
    {
        var change = new StructureChange { Path = "1:-3:Base.m_Name[0]", Before = "prefab-id-v1_avtr_1111", After = "prefab-id-v1_avtr_2222" };
        Assert(StructureSnapshot.IsExpectedChange(change, "avtr_1111", "avtr_2222", "prefab-id-v1_avtr_2222"), "root name change rejected");
    }

    private static void RejectsNameOnNonGameObject()
    {
        var change = new StructureChange { Path = "21:-3:Base.m_Name[0]", Before = "x", After = "root" };
        Assert(!StructureSnapshot.IsExpectedChange(change, "avtr_1111", "avtr_2222", "root"), "non-GameObject m_Name accepted");
    }

    private static void DescribeTruncates()
    {
        var changes = new List<StructureChange>();
        for (var i = 0; i < 5; i++)
            changes.Add(new StructureChange { Path = "p" + i, Before = "a", After = "b" });
        var text = StructureSnapshot.Describe(changes, 2);
        Assert(text.Contains("p0") && text.Contains("p1") && !text.Contains("p2") && text.EndsWith("..."), "truncation wrong: " + text);
    }

    private sealed class SkipException : Exception
    {
        public SkipException(string message) : base(message) { }
    }
}
