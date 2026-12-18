using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using VrcaUploader;

/// <summary>
/// End-to-end checks for the optional Mianchuan unlock engine adapter.
/// The sample avatars are NOT shipped with the repository: point the
/// ZEROX_LOCK_SAMPLES environment variable (or the third argument) at a folder
/// that holds them to run these checks. Without samples the suite reports SKIP
/// and CI stays green.
/// </summary>
internal static class RustLockEngineTests
{
    private static int failures;
    private static int skips;

    private static void Check(string name, bool condition, string detail)
    {
        if (condition) Console.WriteLine("PASS " + name);
        else { failures++; Console.WriteLine("FAIL " + name + " :: " + (detail ?? "")); }
    }

    private static void Skip(string name, string why)
    {
        skips++;
        Console.WriteLine("SKIP " + name + " :: " + why);
    }

    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL " + ex.GetType().Name + ": " + ex.Message);
            return 2;
        }
    }

    private static int Run(string[] args)
    {
        string toolsDir = args.Length > 0 ? args[0] : Path.Combine(Environment.CurrentDirectory, "tools");
        string workDir = args.Length > 1 ? args[1] : Path.Combine(Environment.CurrentDirectory, "tmp");
        string engine = Path.Combine(toolsDir, "VRCA-ReverseUnlocker.exe");
        // Never assume a desktop layout: the samples are private test fixtures supplied by
        // whoever runs the suite, either as the third argument or via ZEROX_LOCK_SAMPLES.
        string samples = args.Length > 2 ? args[2] : (Environment.GetEnvironmentVariable("ZEROX_LOCK_SAMPLES") ?? "");
        if (String.IsNullOrEmpty(samples)) samples = Path.Combine(toolsDir, "samples");

        if (!File.Exists(engine))
        {
            Skip("engine-present", "VRCA-ReverseUnlocker.exe not shipped in " + toolsDir);
            Console.WriteLine("SUMMARY|failures=0|skips=" + skips);
            return 0;
        }

        string kip = Path.Combine(samples, "万圣节kip.vrca");
        string choco = Path.Combine(samples, "巧克力Hmgo.vrca");
        if (!File.Exists(kip))
        {
            Skip("kip-scan", "sample missing (set ZEROX_LOCK_SAMPLES to a folder holding 万圣节kip.vrca): " + kip);
        }
        else
        {
            var watch = Stopwatch.StartNew();
            var scan = RustLockEngine.Scan(engine, kip);
            watch.Stop();
            Check("kip-scan-ok", scan.Ok, scan.Error);
            Check("kip-scan-candidate", scan.Candidates.Count > 0, "count=" + scan.Candidates.Count);
            if (scan.Candidates.Count > 0)
            {
                var c = scan.Candidates[0];
                Check("kip-digits-354261", c.Digits == "354261", "digits=" + c.Digits + " raw=" + c.Code);
                Check("kip-display-code-keeps-engine-wording", c.Code.IndexOf("第3项", StringComparison.Ordinal) >= 0, c.Code);
                Check("kip-parameter-is-passcode", c.Parameter == "Passcode", c.Parameter);
                Check("kip-six-steps", c.StepLabels.Count == 6, "steps=" + c.StepLabels.Count);
                Check("kip-route-present", c.Route.Length > 0, "");
                Console.WriteLine("INFO|kip-ms=" + watch.ElapsedMilliseconds + "|engine-ms=" + scan.ElapsedMs + "|method=" + c.Method);
            }
            Check("kip-scan-under-15s", watch.ElapsedMilliseconds < 15000, watch.ElapsedMilliseconds + " ms");

            // --unlock-test writes a new, unlocked bundle and a receipt we can parse.
            Directory.CreateDirectory(workDir);
            string source = Path.Combine(workDir, "kip-locked-copy.vrca");
            string unlocked = Path.Combine(workDir, "kip-unlocked.vrca");
            File.Copy(kip, source, true);
            if (File.Exists(unlocked)) File.Delete(unlocked);
            var unlock = RustLockEngine.Unlock(engine, source, unlocked);
            if (!unlock.Ok)
            {
                Check("kip-unlock-ok", false, unlock.Error);
            }
            else
            {
                Check("kip-unlock-ok", true, "");
                Check("kip-unlock-patched", unlock.PatchCount > 0, "patches=" + unlock.PatchCount);
                Check("kip-unlock-frame0-verified", unlock.Frame0Verified, "frame0=" + unlock.Frame0Verified);
                Check("kip-unlock-file-written", File.Exists(unlocked), unlocked);
                // The engine re-saves the unlocked bundle as a new file; its container may be
                // repacked (size can differ from the locked original), but it must be a full bundle.
                long lockedLength = new FileInfo(kip).Length;
                long openLength = File.Exists(unlocked) ? new FileInfo(unlocked).Length : 0;
                Check("kip-unlock-output-not-empty", openLength > 1024 * 1024, "locked=" + lockedLength + " unlocked=" + openLength);
                Check("kip-unlock-content-changed", File.Exists(unlocked) && Sha256(unlocked) != Sha256(kip), "");
                Check("kip-unlock-receipt-sha-matches", File.Exists(unlocked) && string.Equals(unlock.OutputSha256, Sha256(unlocked), StringComparison.OrdinalIgnoreCase), unlock.OutputSha256);
                Console.WriteLine("INFO|unlock-ms=" + unlock.ElapsedMs + "|patches=" + unlock.PatchCount + "|bytes=" + unlock.PatchedBytes + "|actions=" + unlock.Actions.Count +
                                  "|locked-size=" + lockedLength + "|unlocked-size=" + openLength);
            }
        }

        if (!File.Exists(choco))
        {
            Skip("choco-scan", "sample missing (set ZEROX_LOCK_SAMPLES to a folder holding 巧克力Hmgo.vrca): " + choco);
        }
        else
        {
            var scan = RustLockEngine.Scan(engine, choco);
            Check("choco-scan-ok", scan.Ok && scan.Candidates.Count > 0, scan.Error);
            if (scan.Candidates.Count > 0)
            {
                var c = scan.Candidates[0];
                Check("choco-digits-7347", c.Digits == "7347", "digits=" + c.Digits + " raw=" + c.Code);
            }
        }

        Console.WriteLine("SUMMARY|failures=" + failures + "|skips=" + skips);
        return failures == 0 ? 0 : 1;
    }

    private static string Sha256(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
        {
            var hash = sha.ComputeHash(stream);
            var sb = new System.Text.StringBuilder();
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
