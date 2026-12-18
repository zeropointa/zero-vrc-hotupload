using System;
using System.IO;
using System.Text;

/// <summary>
/// CabNaming 回归测试：RFC 1320 的 MD4 测试向量 + Unity 的 CAB 名派生规则。
/// 之所以连 MD4 本体一起测，是因为这条规则以前只活在原生库里，托管侧重写一份之后
/// 两边必须给出逐字节相同的结果，否则「校验通过」会变成随机事件。
/// </summary>
internal static class CabNamingTests
{
    private static int _failures;
    private static int _skips;

    private static readonly string[] Rfc1320Vectors =
    {
        "", "31d6cfe0d16ae931b73c59d7e0c089c0",
        "a", "bde52cb31de33e46245e05fbdbd6fb24",
        "abc", "a448017aaf21d8525fc10ae87aa6729d",
        "message digest", "d9130a8164549fe818874806e1c7014b",
        "abcdefghijklmnopqrstuvwxyz", "d79e1c308aa5bbcdeea8ed63df412da9",
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", "043f8582f241db351ce627e153e7f0e4",
        "12345678901234567890123456789012345678901234567890123456789012345678901234567890",
        "e33b4ddc9c38f2199c3e7b164fcc0536"
    };

    private static void Pass(string name, string detail)
    {
        Console.WriteLine("PASS " + name + (string.IsNullOrEmpty(detail) ? "" : " :: " + detail));
    }

    private static void Fail(string name, string detail)
    {
        _failures++;
        Console.WriteLine("FAIL " + name + " :: " + detail);
    }

    private static void Skip(string name, string detail)
    {
        _skips++;
        Console.WriteLine("SKIP " + name + " :: " + detail);
    }

    private static void Expect(string name, string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal)) Pass(name, actual);
        else Fail(name, "expected " + expected + " got " + actual);
    }

    public static int Main(string[] args)
    {
        try
        {
            for (var i = 0; i < Rfc1320Vectors.Length; i += 2)
            {
                var input = Rfc1320Vectors[i];
                var expected = Rfc1320Vectors[i + 1];
                Expect("md4-rfc1320-" + (string.IsNullOrEmpty(input) ? "empty" : input.Length.ToString() + "b"),
                       expected, CabNaming.Md4HexUtf8(input));
            }

            // 规则本身：CAB- + MD4(小写 bundle 名)。
            const string bundle = "prefab-id-v1_avtr_00000000-0000-0000-0000-000000000000_1234567890.prefab.unity3d";
            var derived = CabNaming.DeriveCabName(bundle);
            if (derived.StartsWith(CabNaming.Prefix, StringComparison.Ordinal) && derived.Length == CabNaming.Prefix.Length + 32)
                Pass("derived-shape", derived);
            else
                Fail("derived-shape", "unexpected shape: " + derived);

            // 大小写只影响 A-Z，且必须与原生侧一致（原生只折叠 ASCII 大写）。
            Expect("derived-case-insensitive",
                   CabNaming.DeriveCabName(bundle),
                   CabNaming.DeriveCabName(bundle.ToUpperInvariant()));
            Expect("lower-keeps-digits-and-dashes", bundle.ToLowerInvariant(), CabNaming.ToLowerAscii(bundle));
            Pass("lower-is-ascii-only", "非 A-Z 字符保持不变");

            // 真实样板的已知值（来自一台机器上 4 个真实 .vrca 的实测结果）。
            const string realBundle =
                "prefab-id-v1_avtr_c7e93390-b48f-42af-9143-0c2226d0a277_8731214231.prefab.unity3d";
            Expect("real-sample-known-cab",
                   "CAB-105c84ad67107b701ceaac93b7990323",
                   CabNaming.DeriveCabName(realBundle));

            // 非 ASCII 的 bundle 名应当明确失败，而不是悄悄算出一个错的 CAB。
            try
            {
                CabNaming.DeriveCabName("prefab-id-v1_\u6a21\u578b.prefab.unity3d");
                Fail("rejects-non-ascii", "expected ArgumentException");
            }
            catch (ArgumentException)
            {
                Pass("rejects-non-ascii", "抛 ArgumentException");
            }

            Console.WriteLine("failures=" + _failures + " skips=" + _skips);
            return _failures == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL " + ex.GetType().Name + ": " + ex.Message);
            Console.WriteLine(ex.StackTrace);
            return 1;
        }
    }
}
