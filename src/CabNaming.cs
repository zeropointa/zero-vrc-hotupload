using System;
using System.Text;

/// <summary>
/// Unity 的 CAB 名派生规则：CAB- 加上「assetBundleName 转小写后的 MD4」的十六进制。
///
/// 这条规则原本只实现在 native/HotUploadNative.cpp 里（Md4Hex + MaybeRewriteCabNames），
/// 也就是说：没重新编译原生库的用户拿不到任何 CAB 校验能力，只能沿用「整体替换」的
/// 历史行为。把规则在托管侧再实现一份，是为了让校验在没有新原生库时也能生效——
/// 两份实现共用同一批 RFC 1320 测试向量与同一批真实样板，不一致会被测出来。
/// </summary>
internal static class CabNaming
{
    public const string Prefix = "CAB-";

    /// <summary>assetBundleName 的字节表示（Unity 里这些名字恒为 ASCII）。</summary>
    public static byte[] ToAsciiBytes(string value)
    {
        var bytes = new byte[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch > 0x7F)
                throw new ArgumentException("assetBundleName 含非 ASCII 字符：" + value, "value");
            bytes[i] = (byte)ch;
        }
        return bytes;
    }

    /// <summary>只折叠 A-Z，与原生侧 LowerAsciiCopy 完全一致。</summary>
    public static string ToLowerAscii(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (ch >= 'A' && ch <= 'Z') chars[i] = (char)(ch + ('a' - 'A'));
        }
        return new string(chars);
    }

    public static string DeriveCabName(string bundleName)
    {
        if (bundleName == null) throw new ArgumentNullException("bundleName");
        return Prefix + Md4HexOfAscii(ToLowerAscii(bundleName));
    }

    public static string Md4HexOfAscii(string ascii)
    {
        var hash = Md4(ToAsciiBytes(ascii));
        var sb = new StringBuilder(32);
        for (var i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    public static string Md4HexUtf8(string text)
    {
        // 仅用于测试向量（RFC 1320 里的 "message digest" 之类都是 ASCII，UTF-8 等价）。
        var hash = Md4(Encoding.UTF8.GetBytes(text));
        var sb = new StringBuilder(32);
        for (var i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    private static uint F(uint x, uint y, uint z) { return (x & y) | (~x & z); }
    private static uint G(uint x, uint y, uint z) { return (x & y) | (x & z) | (y & z); }
    private static uint H(uint x, uint y, uint z) { return x ^ y ^ z; }

    private static uint Rol(uint value, int bits)
    {
        return (value << bits) | (value >> (32 - bits));
    }

    public static byte[] Md4(byte[] message)
    {
        if (message == null) throw new ArgumentNullException("message");

        uint a0 = 0x67452301u, b0 = 0xefcdab89u, c0 = 0x98badcfeu, d0 = 0x10325476u;

        // 补位：0x80 + 若干 0 + 64 位长度，总长为 64 的倍数（这里按字节序小端写长度）。
        var bitLength = (long)message.Length * 8L;
        var paddedLength = ((message.Length + 9 + 63) / 64) * 64;
        var buffer = new byte[paddedLength];
        Buffer.BlockCopy(message, 0, buffer, 0, message.Length);
        buffer[message.Length] = 0x80;
        for (var i = 0; i < 8; i++)
            buffer[paddedLength - 8 + i] = (byte)((bitLength >> (8 * i)) & 0xFF);

        var words = new uint[16];

        // 各轮的消息下标顺序与循环左移位数（RFC 1320）。
        var round2Order = new[] { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 };
        var round3Order = new[] { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
        var shift1 = new[] { 3, 7, 11, 19 };
        var shift2 = new[] { 3, 5, 9, 13 };
        var shift3 = new[] { 3, 9, 11, 15 };

        for (var offset = 0; offset < paddedLength; offset += 64)
        {
            for (var i = 0; i < 16; i++)
                words[i] = (uint)(buffer[offset + i * 4]
                                  | (buffer[offset + i * 4 + 1] << 8)
                                  | (buffer[offset + i * 4 + 2] << 16)
                                  | (buffer[offset + i * 4 + 3] << 24));

            uint a = a0, b = b0, c = c0, d = d0;

            for (var i = 0; i < 16; i++)
            {
                var step = i & 3;
                var shift = shift1[step];
                if (step == 0) a = Rol(a + F(b, c, d) + words[i], shift);
                else if (step == 1) d = Rol(d + F(a, b, c) + words[i], shift);
                else if (step == 2) c = Rol(c + F(d, a, b) + words[i], shift);
                else b = Rol(b + F(c, d, a) + words[i], shift);
            }

            for (var i = 0; i < 16; i++)
            {
                var step = i & 3;
                var shift = shift2[step];
                var word = words[round2Order[i]];
                if (step == 0) a = Rol(a + G(b, c, d) + word + 0x5a827999u, shift);
                else if (step == 1) d = Rol(d + G(a, b, c) + word + 0x5a827999u, shift);
                else if (step == 2) c = Rol(c + G(d, a, b) + word + 0x5a827999u, shift);
                else b = Rol(b + G(c, d, a) + word + 0x5a827999u, shift);
            }

            for (var i = 0; i < 16; i++)
            {
                var step = i & 3;
                var shift = shift3[step];
                var word = words[round3Order[i]];
                if (step == 0) a = Rol(a + H(b, c, d) + word + 0x6ed9eba1u, shift);
                else if (step == 1) d = Rol(d + H(a, b, c) + word + 0x6ed9eba1u, shift);
                else if (step == 2) c = Rol(c + H(d, a, b) + word + 0x6ed9eba1u, shift);
                else b = Rol(b + H(c, d, a) + word + 0x6ed9eba1u, shift);
            }

            a0 += a;
            b0 += b;
            c0 += c;
            d0 += d;
        }

        var result = new byte[16];
        WriteUInt32LE(result, 0, a0);
        WriteUInt32LE(result, 4, b0);
        WriteUInt32LE(result, 8, c0);
        WriteUInt32LE(result, 12, d0);
        return result;
    }

    private static void WriteUInt32LE(byte[] target, int offset, uint value)
    {
        target[offset] = (byte)(value & 0xFF);
        target[offset + 1] = (byte)((value >> 8) & 0xFF);
        target[offset + 2] = (byte)((value >> 16) & 0xFF);
        target[offset + 3] = (byte)((value >> 24) & 0xFF);
    }
}
