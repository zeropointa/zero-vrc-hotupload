using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

/// <summary>
/// 合成 fixture 端到端测试：不依赖任何真实 VRCA/VRCW 样本，也不依赖完整的 AssetsFile 内容。
///
/// 覆盖的是改包链里最容易写错、又最难用肉眼验证的那一段——UnityFS 容器本身的字节组装：
///   合成一个合法的未压缩单块 bundle  ->  用分段并行 LZMA 重新打包  ->  用 AssetsTools 读回
///   逐字节比对解压结果、块数、每块压缩类型、目录数。
///
/// 为什么造的是"空目录 bundle"而不是完整 avatar：
/// AssetsTools.NET 这个版本没有公开的「创建空 AssetsFile / 往包里添加资产」API，
/// 而手写 ISO 序列化的 AssetsFile metadata + TypeTree 等于重写一份 SDK。
/// 所以改包语义（blueprintId 改写、结构等价）由 StructureSnapshotTests 与真实样本覆盖，
/// 这里只负责容器层的端到端。
/// </summary>
static class SegmentedPackTests
{
    static int _failures;
    static int _skips;
    static string _work;

    static string _logPath;

    static void Log(string line)
    {
        Console.WriteLine(line);
        try { File.AppendAllText(_logPath, line + Environment.NewLine); } catch { }
    }

    static void Check(bool condition, string name, string detail)
    {
        if (condition)
        {
            Log("PASS " + name);
            return;
        }
        _failures++;
        Log("FAIL " + name + (string.IsNullOrEmpty(detail) ? "" : " :: " + detail));
    }

    static void Skip(string name, string reason)
    {
        _skips++;
        Log("SKIP " + name + " :: " + reason);
    }

    static int Main(string[] args)
    {
        _logPath = Path.Combine(Directory.GetCurrentDirectory(), "tmp", "segtest-log.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(_logPath));
        try { File.WriteAllText(_logPath, ""); } catch { }
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Log("FATAL " + ex.GetType().FullName + ": " + ex.Message);
            try { File.AppendAllText(_logPath, ex.ToString() + Environment.NewLine); } catch { }
            return 1;
        }
    }

    static int Run(string[] args)
    {
        var toolsDir = args.Length > 0 ? args[0] : Path.Combine(Directory.GetCurrentDirectory(), "tools");
        _work = Path.Combine(Directory.GetCurrentDirectory(), "tmp", "segtest");
        Directory.CreateDirectory(_work);

        var xzPath = Path.Combine(toolsDir, "xz.exe");
        var toolAssemblyPath = Path.Combine(toolsDir, "HotswapTool.exe");
        if (!File.Exists(xzPath))
        {
            Skip("segmented-pack", "xz.exe missing in " + toolsDir + " (build.ps1 会生成)");
            return Report();
        }
        if (!File.Exists(toolAssemblyPath))
        {
            Skip("segmented-pack", "HotswapTool.exe missing in " + toolsDir);
            return Report();
        }

        // 不能 Assembly.LoadFrom：本机这些路径会被 .NET 判成"网络位置"而拒绝加载（HRESULT 0x80131515）。
        // 直接按字节加载程序集，绕过路径信任检查。
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs resolveArgs)
        {
            var simpleName = new AssemblyName(resolveArgs.Name).Name + ".dll";
            var candidate = Path.Combine(toolsDir, simpleName);
            return File.Exists(candidate) ? Assembly.Load(File.ReadAllBytes(candidate)) : null;
        };
        var toolAssembly = Assembly.Load(File.ReadAllBytes(toolAssemblyPath));
        var programType = toolAssembly.GetType("Program");
        if (programType == null)
        {
            Skip("segmented-pack", "Program type not found in HotswapTool.exe");
            return Report();
        }
        // 程序集是按字节加载的，Assembly.Location 为空——必须显式告诉它工具目录在哪。
        var toolDirField = programType.GetField("ToolDirectoryOverride", BindingFlags.NonPublic | BindingFlags.Static);
        if (toolDirField != null) toolDirField.SetValue(null, toolsDir);
        var packMethod = programType.GetMethod("PackAvatarLzmaSegmented", BindingFlags.NonPublic | BindingFlags.Static);
        if (packMethod == null)
        {
            Skip("segmented-pack", "PackAvatarLzmaSegmented not found (build 过期?)");
            return Report();
        }

        // 可压缩的数据：重复模式 + 局部随机，压缩率和真实资源包相近。
        // 128 MiB / 32 MiB 下限 = 4 段，正好对齐 requestedSegments，断言可以写死块数。
        const int dataLength = 128 * 1024 * 1024;
        var data = new byte[dataLength];
        var rng = new Random(20261128);
        for (var i = 0; i < dataLength; i++)
            data[i] = (byte)((i % 4096 == 0) ? rng.Next(256) : (i % 64));

        var rawPath = Path.Combine(_work, "fixture.raw");
        var outPath = Path.Combine(_work, "fixture.packed");
        SafeDelete(rawPath);
        SafeDelete(outPath);

        AssetBundleFSHeaderFlags originalFlags;
        AssetBundleBlockInfo[] originalBlocks;
        BuildFixture(rawPath, data, out originalFlags, out originalBlocks);

        var manager = new AssetsManager();
        AssetBundleFile bundle;
        try
        {
            bundle = manager.LoadBundleFile(rawPath, false).file;
        }
        catch (Exception ex)
        {
            Check(false, "fixture-load", "AssetsTools 无法读回合成 fixture: " + ex.Message);
            return Report();
        }

        Check(bundle.BlockAndDirInfo.BlockInfos.Length == 1, "fixture-single-block",
              "blocks=" + bundle.BlockAndDirInfo.BlockInfos.Length);
        Check(bundle.DataReader.BaseStream.Length == dataLength, "fixture-data-length",
              "len=" + bundle.DataReader.BaseStream.Length);

        const int segments = 4;   // 128 MiB / 32 MiB 下限 = 4，实现不会把它压到更少
        Log("[INFO] calling PackAvatarLzmaSegmented with segments=" + segments);
        try
        {
            packMethod.Invoke(null, new object[] { bundle, rawPath, outPath, false, originalFlags, originalBlocks, segments });
        }
        catch (TargetInvocationException ex)
        {
            Check(false, "segmented-pack-runs", (ex.InnerException ?? ex).Message);
            return Report();
        }

        Check(File.Exists(outPath), "segmented-output-exists", outPath);
        if (!File.Exists(outPath)) return Report();

        AssetBundleFile packed;
        try
        {
            packed = manager.LoadBundleFile(outPath, false).file;
        }
        catch (Exception ex)
        {
            Check(false, "segmented-loadable", "AssetsTools 无法读回输出包: " + ex.Message);
            return Report();
        }

        Check(packed.BlockAndDirInfo.BlockInfos.Length == segments, "segmented-block-count",
              "blocks=" + packed.BlockAndDirInfo.BlockInfos.Length);
        Check(packed.BlockAndDirInfo.DirectoryInfos.Count == 0, "segmented-directory-count",
              "dirs=" + packed.BlockAndDirInfo.DirectoryInfos.Count);

        long totalDecompressed = 0;
        var allLzma = true;
        foreach (var block in packed.BlockAndDirInfo.BlockInfos)
        {
            totalDecompressed += block.DecompressedSize;
            if ((block.Flags & 0x3f) != 1) allLzma = false;
        }
        Check(totalDecompressed == dataLength, "segmented-total-decompressed",
              "total=" + totalDecompressed + " expected=" + dataLength);
        Check(allLzma, "segmented-all-blocks-lzma", "每块 flags 低 6 位应为 1");

        // 真正的端到端断言：解包之后的字节必须与原始数据完全一致。
        // 打包输出是 LZMA 多块，DataReader 直接读会拿到压缩字节，所以先 Unpack 到文件再读。
        var unpackedPath = Path.Combine(_work, "fixture.unpacked");
        SafeDelete(unpackedPath);
        using (var unpackedWriter = new AssetsFileWriter(unpackedPath))
            packed.Unpack(unpackedWriter);

        var unpackedBundle = manager.LoadBundleFile(unpackedPath, false).file;
        var restored = new byte[dataLength];
        var read = 0;
        unpackedBundle.DataReader.Position = 0;
        while (read < dataLength)
        {
            var got = unpackedBundle.DataReader.Read(restored, read, Math.Min(1024 * 1024, dataLength - read));
            if (got <= 0) break;
            read += got;
        }
        Check(read == dataLength, "segmented-restored-length", "read=" + read);
        if (read == dataLength)
        {
            var mismatch = -1;
            for (var i = 0; i < dataLength; i++)
            {
                if (restored[i] != data[i]) { mismatch = i; break; }
            }
            Check(mismatch < 0, "segmented-roundtrip-identical",
                  mismatch < 0 ? "" : "首个不一致字节位于 " + mismatch);
        }

        try { packed.Close(); } catch { }
        return Report();
    }

    static int Report()
    {
        Log("SUMMARY|failures=" + _failures + "|skips=" + _skips);
        try { Directory.Delete(_work, true); } catch { }
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>写一个合法的未压缩 UnityFS：header + 未压缩 blocksInfo + 未压缩数据块。</summary>
    static void BuildFixture(string path, byte[] data, out AssetBundleFSHeaderFlags flags, out AssetBundleBlockInfo[] blocks)
    {
        flags = (AssetBundleFSHeaderFlags)0;   // blocksInfo 不压缩、目录在数据之前
        blocks = new[]
        {
            new AssetBundleBlockInfo
            {
                DecompressedSize = (uint)data.Length,
                CompressedSize = (uint)data.Length,
                Flags = 0                          // 块不压缩
            }
        };

        var blockAndDir = new AssetBundleBlockAndDirInfo
        {
            Hash = new Hash128(new byte[16]),
            BlockInfos = blocks,
            DirectoryInfos = new List<AssetBundleDirectoryInfo>()
        };

        byte[] infoBytes;
        using (var infoStream = new MemoryStream())
        using (var infoWriter = new AssetsFileWriter(infoStream))
        {
            infoWriter.BigEndian = true;
            blockAndDir.Write(infoWriter);
            infoBytes = infoStream.ToArray();
        }

        var header = new AssetBundleHeader
        {
            Signature = "UnityFS",
            Version = 6,
            GenerationVersion = "5.x.x",
            EngineVersion = "2022.3.22f1",
            FileStreamHeader = new AssetBundleFSHeader
            {
                TotalFileSize = 0,
                CompressedSize = (uint)infoBytes.Length,
                DecompressedSize = (uint)infoBytes.Length,
                Flags = flags
            }
        };

        using (var writer = new AssetsFileWriter(path))
        {
            header.Write(writer);
            writer.Write(infoBytes);
            writer.Write(data);
            header.FileStreamHeader.TotalFileSize = writer.Position;
            writer.Position = 0;
            header.Write(writer);
            writer.BaseStream.Flush();
        }
    }

    static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
