using System;
using System.IO;
using System.Text;

// Focused regression tests for the CAB/AssetBundle association contract.
//
// The interesting property is not "does MD4 produce this string" but "can the
// caller prove the association before anything is mutated". Everything here runs
// against the real HotUploadNative.dll sitting next to this executable, so it
// also covers the compatibility shim that has to survive an exe-only upgrade.
static class CabAssociationTests
{
    static int _failures;
    static int _skips;
    static readonly string WorkDirectory = Directory.CreateDirectory(
        Path.Combine(Directory.GetCurrentDirectory(), "tmp")).FullName;

    static void Check(bool condition, string name, string detail = "")
    {
        if (condition)
        {
            Console.WriteLine("PASS " + name);
            return;
        }
        _failures++;
        Console.WriteLine("FAIL " + name + (detail.Length > 0 ? ": " + detail : ""));
    }

    static void Skip(string name, string reason)
    {
        _skips++;
        Console.WriteLine("SKIP " + name + ": " + reason);
    }

    static int Main()
    {
        Console.WriteLine("HotUploadNative.dll = " + Path.GetFullPath("HotUploadNative.dll"));

        var bundleOld = "prefab-id-v1_avtr_11111111-1111-1111-1111-111111111111.prefab.unity3d";
        var bundleNew = "prefab-id-v1_avtr_22222222-2222-2222-2222-222222222222.prefab.unity3d";

        // 1) The derivation helper must agree with a local reference MD4.
        var derived = NativeHotswapBridge.ComputeCabNameForBundle(bundleOld);
        var reference = "CAB-" + Md4HexLower(ToLowerInvariantAscii(bundleOld));
        if (derived == null)
            Skip("compute-cab-for-bundle", "installed HotUploadNative.dll has no hu_compute_cab_for_bundle export (rebuild the native library)");
        else
            Check(derived == reference, "compute-cab-for-bundle", "expected " + reference + " got " + derived);

        // 2) A payload whose CAB belongs to the previous bundle name must be rewritten
        //    to the new one.
        var staleCab = reference;
        var expectedNew = "CAB-" + Md4HexLower(ToLowerInvariantAscii(bundleNew));
        var payload = BuildPackage(staleCab, null, bundleNew);
        var path = Path.Combine(WorkDirectory, "cab-test-" + Guid.NewGuid().ToString("N") + ".raw");
        File.WriteAllBytes(path, payload);
        try
        {
            var result = NativeHotswapBridge.RewriteCabNamesInFile(path, null, false, "avtr_22222222-2222-2222-2222-222222222222",
                                                                   bundleOld, false);
            var legacyLibrary = result.StaleNativeLibrary;
            Check(result.Success, "rewrite-succeeds", result.Error);
            var text = Encoding.ASCII.GetString(File.ReadAllBytes(path));
            Check(text.Contains(expectedNew), "rewrite-uses-derived-cab", "missing " + expectedNew);
            Check(!text.Contains(staleCab), "rewrite-drops-previous-cab");

            // 3) A string that only looks like a CAB name must survive when the
            //    association is verified, and must not be silently clobbered.
            var unrelated = "CAB-0123456789abcdef0123456789abcdef";
            var multiPayload = BuildPackage(staleCab, unrelated, bundleNew);
            var multiPath = Path.Combine(WorkDirectory, "cab-test-" + Guid.NewGuid().ToString("N") + ".raw");
            File.WriteAllBytes(multiPath, multiPayload);
            try
            {
                var multiResult = NativeHotswapBridge.RewriteCabNamesInFile(
                    multiPath, null, false, "avtr_22222222-2222-2222-2222-222222222222", bundleOld, false);
                var multiText = Encoding.ASCII.GetString(File.ReadAllBytes(multiPath));
                if (legacyLibrary)
                    Check(!multiResult.Success, "legacy-library-reports-ambiguity",
                          "expected the historical single-CAB limitation to be reported");
                else
                    Check(multiResult.Success && multiText.Contains(unrelated) && multiText.Contains(expectedNew),
                          "rewrite-keeps-unrelated-cab-like-string", multiResult.Error + " " + multiResult.Summary);
            }
            finally
            {
                File.Delete(multiPath);
            }

            // 4) A package that does not follow the rule must never be mutated blindly.
            var mismatch = Encoding.ASCII.GetBytes(
                "header CAB-fedcba9876543210fedcba9876543210 tail " + bundleNew);
            var mismatchPath = Path.Combine(WorkDirectory, "cab-test-" + Guid.NewGuid().ToString("N") + ".raw");
            File.WriteAllBytes(mismatchPath, mismatch);
            try
            {
                var mismatchResult = NativeHotswapBridge.RewriteCabNamesInFile(
                    mismatchPath, null, false, "avtr_22222222-2222-2222-2222-222222222222", bundleOld, false);
                var mismatchText = Encoding.ASCII.GetString(File.ReadAllBytes(mismatchPath));
                if (legacyLibrary)
                {
                    Skip("unverified-package-left-byte-identical", "installed HotUploadNative.dll has no verifying entry point");
                }
                else
                {
                    Check(mismatchResult.AlgorithmUnverified && !mismatchResult.Success,
                          "unverified-package-detected", mismatchResult.Summary);
                    Check(mismatchText == Encoding.ASCII.GetString(mismatch), "unverified-package-left-byte-identical");
                }

                var strictResult = NativeHotswapBridge.RewriteCabNamesInFile(
                    mismatchPath, null, false, "avtr_22222222-2222-2222-2222-222222222222", bundleOld, true);
                if (legacyLibrary)
                    Skip("strict-mode-fails-closed", "installed HotUploadNative.dll has no verifying entry point");
                else
                    Check(!strictResult.Success && strictResult.AlgorithmUnverified, "strict-mode-fails-closed", strictResult.Summary);
            }
            finally
            {
                File.Delete(mismatchPath);
            }
        }
        finally
        {
            File.Delete(path);
        }

        Console.WriteLine();
        Console.WriteLine("failures=" + _failures + " skips=" + _skips);
        return _failures == 0 ? 0 : 1;
    }

    static byte[] BuildPackage(string cab, string unrelatedCab, string bundleName)
    {
        var builder = new StringBuilder();
        builder.Append("UnityFS\0\0\0\0\0\0\0\0");
        builder.Append(cab);
        builder.Append('\0');
        if (!string.IsNullOrEmpty(unrelatedCab))
        {
            builder.Append(unrelatedCab);
            builder.Append('\0');
        }
        builder.Append(bundleName);
        builder.Append('\0');
        builder.Append("archive:/" + cab + "/" + cab);
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    static string ToLowerInvariantAscii(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] >= 'A' && chars[i] <= 'Z') chars[i] = (char)(chars[i] - 'A' + 'a');
        return new string(chars);
    }

    // Reference MD4 (RFC 1320) used only by the tests, so the assertion does not
    // depend on the implementation that is under test.
    static string Md4HexLower(string input)
    {
        var bytes = Encoding.ASCII.GetBytes(input);
        var bitLength = (ulong)bytes.Length * 8;
        var paddedLength = bytes.Length + 1;
        while (paddedLength % 64 != 56) paddedLength++;
        var data = new byte[paddedLength + 8];
        Array.Copy(bytes, data, bytes.Length);
        data[bytes.Length] = 0x80;
        for (var i = 0; i < 8; i++) data[paddedLength + i] = (byte)(bitLength >> (8 * i));

        uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;
        var x = new uint[16];
        for (var offset = 0; offset < data.Length; offset += 64)
        {
            for (var i = 0; i < 16; i++)
                x[i] = (uint)(data[offset + i * 4] | (data[offset + i * 4 + 1] << 8) |
                              (data[offset + i * 4 + 2] << 16) | (data[offset + i * 4 + 3] << 24));

            uint aa = a, bb = b, cc = c, dd = d;

            FF(ref a, b, c, d, x[0], 3); FF(ref d, a, b, c, x[1], 7); FF(ref c, d, a, b, x[2], 11); FF(ref b, c, d, a, x[3], 19);
            FF(ref a, b, c, d, x[4], 3); FF(ref d, a, b, c, x[5], 7); FF(ref c, d, a, b, x[6], 11); FF(ref b, c, d, a, x[7], 19);
            FF(ref a, b, c, d, x[8], 3); FF(ref d, a, b, c, x[9], 7); FF(ref c, d, a, b, x[10], 11); FF(ref b, c, d, a, x[11], 19);
            FF(ref a, b, c, d, x[12], 3); FF(ref d, a, b, c, x[13], 7); FF(ref c, d, a, b, x[14], 11); FF(ref b, c, d, a, x[15], 19);

            GG(ref a, b, c, d, x[0], 3); GG(ref d, a, b, c, x[4], 5); GG(ref c, d, a, b, x[8], 9); GG(ref b, c, d, a, x[12], 13);
            GG(ref a, b, c, d, x[1], 3); GG(ref d, a, b, c, x[5], 5); GG(ref c, d, a, b, x[9], 9); GG(ref b, c, d, a, x[13], 13);
            GG(ref a, b, c, d, x[2], 3); GG(ref d, a, b, c, x[6], 5); GG(ref c, d, a, b, x[10], 9); GG(ref b, c, d, a, x[14], 13);
            GG(ref a, b, c, d, x[3], 3); GG(ref d, a, b, c, x[7], 5); GG(ref c, d, a, b, x[11], 9); GG(ref b, c, d, a, x[15], 13);

            HH(ref a, b, c, d, x[0], 3); HH(ref d, a, b, c, x[8], 9); HH(ref c, d, a, b, x[4], 11); HH(ref b, c, d, a, x[12], 15);
            HH(ref a, b, c, d, x[2], 3); HH(ref d, a, b, c, x[10], 9); HH(ref c, d, a, b, x[6], 11); HH(ref b, c, d, a, x[14], 15);
            HH(ref a, b, c, d, x[1], 3); HH(ref d, a, b, c, x[9], 9); HH(ref c, d, a, b, x[5], 11); HH(ref b, c, d, a, x[13], 15);
            HH(ref a, b, c, d, x[3], 3); HH(ref d, a, b, c, x[11], 9); HH(ref c, d, a, b, x[7], 11); HH(ref b, c, d, a, x[15], 15);

            a += aa; b += bb; c += cc; d += dd;
        }

        var result = new byte[16];
        WriteUInt32LE(result, 0, a); WriteUInt32LE(result, 4, b);
        WriteUInt32LE(result, 8, c); WriteUInt32LE(result, 12, d);
        var text = new StringBuilder(32);
        foreach (var value in result) text.Append(value.ToString("x2"));
        return text.ToString();
    }

    static uint F(uint x, uint y, uint z) { return (x & y) | (~x & z); }
    static uint G(uint x, uint y, uint z) { return (x & y) | (x & z) | (y & z); }
    static uint H(uint x, uint y, uint z) { return x ^ y ^ z; }
    static uint Rol(uint x, int s) { return (x << s) | (x >> (32 - s)); }
    static void FF(ref uint a, uint b, uint c, uint d, uint x, int s) { a = Rol(a + F(b, c, d) + x, s); }
    static void GG(ref uint a, uint b, uint c, uint d, uint x, int s) { a = Rol(a + G(b, c, d) + x + 0x5a827999u, s); }
    static void HH(ref uint a, uint b, uint c, uint d, uint x, int s) { a = Rol(a + H(b, c, d) + x + 0x6ed9eba1u, s); }

    static void WriteUInt32LE(byte[] output, int offset, uint value)
    {
        output[offset] = (byte)value;
        output[offset + 1] = (byte)(value >> 8);
        output[offset + 2] = (byte)(value >> 16);
        output[offset + 3] = (byte)(value >> 24);
    }
}
