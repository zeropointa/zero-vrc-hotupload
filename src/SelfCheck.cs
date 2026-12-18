// SelfCheck.cs
// 离线自检 + 诊断报告。
//
// 这两件事在用户手里是最缺的：出问题时日志里只有"上传失败"，
// 而真正的原因往往是某个 DLL 没跟着一起更新、class.tpk 版本不对、
// 临时目录写不进去、.vrcw 根本没有签名 footer。
// 这里把它们做成可以直接跑的只读检查，输出一行一条的机器可读格式。
//
//   HotswapTool --self-check [in.vrcw|in.vrca]
//   HotswapTool --diagnostics <out.txt>
//
// 两者都不联网、不改任何文件（工作目录探测只写一个立刻删除的探针文件）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

/// <summary>离线环境自检与诊断报告。</summary>
static class SelfCheck
{
    const string WorkDirEnv = "HOTUPLOAD_WORK_DIR";

    static readonly string[] RequiredFiles = new string[]
    {
        "class.tpk",
        "AssetsTools.NET.dll",
        "netstandard.dll",
        "HotUploadNative.dll",
        "NativeLzma.dll",
    };

    sealed class Item
    {
        public string Level;   // OK / WARN / FAIL
        public string Code;
        public string Detail;
        public Item(string level, string code, string detail)
        {
            Level = level;
            Code = code;
            Detail = detail;
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32", SetLastError = true)]
    static extern bool FreeLibrary(IntPtr module);

    // ---- 入口 ----

    /// <summary>--self-check：检查运行环境，返回 0(可用) / 2(有致命问题)。</summary>
    public static int RunSelfCheck(string[] args)
    {
        var items = Collect();
        string sample = args != null && args.Length > 0 ? args[0] : null;
        if (!string.IsNullOrWhiteSpace(sample))
            CheckSample(sample, items);

        var ok = 0;
        var warn = 0;
        var fail = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Level == "FAIL") fail++;
            else if (items[i].Level == "WARN") warn++;
            else ok++;
            Console.WriteLine(items[i].Level + "|" + items[i].Code + "|" + items[i].Detail);
        }
        Console.WriteLine("SUMMARY|ok=" + ok + "|warn=" + warn + "|fail=" + fail);
        return fail == 0 ? 0 : 2;
    }

    /// <summary>--diagnostics：把自检结果 + 环境 + 最近日志写进一个纯文本报告。</summary>
    public static int RunDiagnostics(string outPath, string[] args)
    {
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.WriteLine("Usage: HotswapTool --diagnostics <out.txt>");
            return 1;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# zerox VRC 热上传 — 诊断报告");
        sb.AppendLine("# 生成时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        sb.AppendLine("# 把这个文件整份贴进 issue 即可（日志已脱敏）。");
        sb.AppendLine();

        sb.AppendLine("## 版本");
        var asm = Assembly.GetExecutingAssembly();
        sb.AppendLine("HotswapTool: " + SafeVersion(asm));
        sb.AppendLine("工具目录: " + ToolDirectory());
        var exe = Path.Combine(ToolDirectory(), "..");
        sb.AppendLine("程序目录: " + (Directory.Exists(exe) ? Path.GetFullPath(exe) : "(未知)"));
        sb.AppendLine();

        sb.AppendLine("## 运行环境");
        sb.AppendLine("OS: " + Environment.OSVersion.VersionString + " (" + (Environment.Is64BitOperatingSystem ? "x64" : "x86") + ")");
        sb.AppendLine("CLR: " + Environment.Version);
        sb.AppendLine("进程位数: " + (Environment.Is64BitProcess ? "64" : "32"));
        sb.AppendLine("处理器数: " + Environment.ProcessorCount);
        sb.AppendLine("System TEMP: " + SafeTempPath());
        sb.AppendLine("HOTUPLOAD_WORK_DIR: " + (Environment.GetEnvironmentVariable(WorkDirEnv) ?? "(未设置)"));
        sb.AppendLine();

        sb.AppendLine("## 自检");
        var items = Collect();
        if (args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
            CheckSample(args[0], items);
        for (var i = 0; i < items.Count; i++)
            sb.AppendLine(items[i].Level + "|" + items[i].Code + "|" + items[i].Detail);
        sb.AppendLine();

        sb.AppendLine("## 工具目录文件");
        AppendDirectoryListing(sb, ToolDirectory());
        sb.AppendLine();

        var runtimeDir = FindRuntimeDir(ToolDirectory());
        sb.AppendLine("## 运行目录");
        sb.AppendLine("_runtime: " + (runtimeDir ?? "(未找到)"));
        sb.AppendLine();
        if (runtimeDir != null)
            AppendRecentLogs(sb, Path.Combine(runtimeDir, "logs"), 5, 400);

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 整份报告统一过一遍脱敏：用户名目录、JWT、凭据字段。
            File.WriteAllText(Path.GetFullPath(outPath), Redact(sb.ToString()), new UTF8Encoding(false));
            Console.WriteLine("DIAGNOSTICS|" + Path.GetFullPath(outPath) + "|bytes=" + new FileInfo(Path.GetFullPath(outPath)).Length);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("DIAGNOSTICS_FAILED|" + ex.GetType().Name + "|" + ex.Message);
            return 2;
        }
    }

    // ---- 具体检查项 ----

    static List<Item> Collect()
    {
        var items = new List<Item>();
        var toolDir = ToolDirectory();

        if (Environment.Is64BitProcess)
            items.Add(new Item("OK", "process-bitness", "64-bit"));
        else
            items.Add(new Item("WARN", "process-bitness", "32-bit；原生库按 x64 构建，改包会失败"));

        for (var i = 0; i < RequiredFiles.Length; i++)
        {
            var path = Path.Combine(toolDir, RequiredFiles[i]);
            if (File.Exists(path))
                items.Add(new Item("OK", "file:" + RequiredFiles[i], new FileInfo(path).Length + " bytes"));
            else
                items.Add(new Item("FAIL", "file:" + RequiredFiles[i], "缺失: " + path));
        }

        // xz.exe 只有世界原生编码路径需要，缺了会回落到托管打包，不算致命。
        var xz = Path.Combine(toolDir, "xz.exe");
        if (File.Exists(xz))
            items.Add(new Item("OK", "file:xz.exe", new FileInfo(xz).Length + " bytes"));
        else
            items.Add(new Item("WARN", "file:xz.exe", "缺失；世界包将回落到托管 LZMA 编码（慢）"));

        CheckClassPackage(toolDir, items);
        CheckNativeExports(toolDir, items);

        string workDir;
        string workDetail;
        if (TryResolveWorkDirectory(out workDir, out workDetail))
            items.Add(new Item("OK", "work-dir", workDetail));
        else
            items.Add(new Item("FAIL", "work-dir", workDetail));

        return items;
    }

    static void CheckClassPackage(string toolDir, List<Item> items)
    {
        var tpk = Path.Combine(toolDir, "class.tpk");
        if (!File.Exists(tpk)) return;
        try
        {
            var manager = new AssetsManager();
            manager.LoadClassPackage(tpk);
            items.Add(new Item("OK", "class-tpk", "loaded OK (" + new FileInfo(tpk).Length + " bytes)"));
        }
        catch (Exception ex)
        {
            items.Add(new Item("FAIL", "class-tpk", "无法加载: " + ex.GetType().Name + " " + ex.Message));
        }
    }

    static void CheckNativeExports(string toolDir, List<Item> items)
    {
        var dll = Path.Combine(toolDir, "HotUploadNative.dll");
        if (!File.Exists(dll)) return;

        var module = IntPtr.Zero;
        try
        {
            module = LoadLibrary(dll);
            if (module == IntPtr.Zero)
            {
                items.Add(new Item("FAIL", "native:HotUploadNative", "LoadLibrary 失败，Win32=" + Marshal.GetLastWin32Error()));
                return;
            }

            var legacy = GetProcAddress(module, "hu_rewrite_cab_names_file") != IntPtr.Zero;
            var extended = GetProcAddress(module, "hu_rewrite_cab_names_file_ex") != IntPtr.Zero;
            var derive = GetProcAddress(module, "hu_compute_cab_for_bundle") != IntPtr.Zero;

            if (legacy)
                items.Add(new Item("OK", "native:legacy-export", "hu_rewrite_cab_names_file"));
            else
                items.Add(new Item("FAIL", "native:legacy-export", "hu_rewrite_cab_names_file 缺失；DLL 不是本工具的原生库"));

            if (extended && derive)
                items.Add(new Item("OK", "native:verified-export", "hu_rewrite_cab_names_file_ex + hu_compute_cab_for_bundle"));
            else
                items.Add(new Item("OK", "native:verified-export",
                    "原生库是旧版（无 ex/derive 导出），已由托管 CabNaming 兜底：CAB 关联仍会先自证再替换。"
                    + "重跑 build.ps1（需 g++）可让原生侧也支持"));
        }
        finally
        {
            if (module != IntPtr.Zero) FreeLibrary(module);
        }

        var lzma = Path.Combine(toolDir, "NativeLzma.dll");
        if (File.Exists(lzma))
        {
            var m2 = IntPtr.Zero;
            try
            {
                m2 = LoadLibrary(lzma);
                if (m2 == IntPtr.Zero)
                    items.Add(new Item("WARN", "native:NativeLzma", "LoadLibrary 失败，Win32=" + Marshal.GetLastWin32Error()));
                else if (GetProcAddress(m2, "nlc_encode") == IntPtr.Zero)
                    items.Add(new Item("WARN", "native:NativeLzma", "缺 nlc_encode 导出"));
                else
                    items.Add(new Item("OK", "native:NativeLzma", "nlc_encode"));
            }
            finally
            {
                if (m2 != IntPtr.Zero) FreeLibrary(m2);
            }
        }
    }

    static void CheckSample(string samplePath, List<Item> items)
    {
        if (!File.Exists(samplePath))
        {
            items.Add(new Item("FAIL", "sample", "文件不存在: " + samplePath));
            return;
        }

        try
        {
            var info = new FileInfo(samplePath);
            var manager = new AssetsManager();
            var bundle = manager.LoadBundleFile(samplePath, false);
            try
            {
                var blocks = bundle.file.BlockAndDirInfo.BlockInfos;
                items.Add(new Item("OK", "sample:header",
                    "size=" + info.Length + " version=" + bundle.file.Header.Version +
                    " engine=" + bundle.file.Header.EngineVersion +
                    " compression=" + bundle.originalCompression +
                    " blocks=" + (blocks == null ? 0 : blocks.Length) +
                    " dirs=" + bundle.file.BlockAndDirInfo.DirectoryInfos.Count));
            }
            finally
            {
                bundle.file.Close();
            }
        }
        catch (Exception ex)
        {
            items.Add(new Item("FAIL", "sample:header", "无法解析 UnityFS: " + ex.GetType().Name + " " + ex.Message));
        }
    }

    // ---- 工作目录 ----

    static bool TryResolveWorkDirectory(out string directory, out string detail)
    {
        directory = "";
        var candidates = new List<string>();
        var forced = Environment.GetEnvironmentVariable(WorkDirEnv);
        if (!string.IsNullOrWhiteSpace(forced)) candidates.Add(forced.Trim());
        var temp = SafeTempPath();
        if (!string.IsNullOrEmpty(temp)) candidates.Add(temp);
        var root = Path.GetFullPath(Path.Combine(ToolDirectory(), ".."));
        candidates.Add(Path.Combine(root, "_runtime", "work"));
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
                candidates.Add(Path.Combine(local, "Mianchuan.VrcHotUpload", "work"));
        }
        catch { }

        for (var i = 0; i < candidates.Count; i++)
        {
            if (!TryProbeWritable(candidates[i])) continue;
            directory = candidates[i];
            var fromTemp = !string.IsNullOrEmpty(temp) && string.Equals(
                Path.GetFullPath(candidates[i]).TrimEnd('\\'),
                Path.GetFullPath(temp).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            detail = candidates[i] + (fromTemp ? "" : "（系统 TEMP 不可写，已回落）");
            return true;
        }

        detail = "所有候选目录都写不进去：" + string.Join("，", candidates.ToArray());
        return false;
    }

    static bool TryProbeWritable(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var probe = "";
        try
        {
            Directory.CreateDirectory(directory);
            probe = Path.Combine(directory, ".selfcheck-" + Guid.NewGuid().ToString("N"));
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16, FileOptions.None))
            {
                fs.WriteByte(0);
                fs.Flush();
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!string.IsNullOrEmpty(probe)) { try { File.Delete(probe); } catch { } }
        }
    }

    // ---- 报告辅助 ----

    static string ToolDirectory()
    {
        try
        {
            return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        }
        catch
        {
            return Directory.GetCurrentDirectory();
        }
    }

    static string SafeTempPath()
    {
        try { return Path.GetTempPath(); } catch { return ""; }
    }

    static string SafeVersion(Assembly asm)
    {
        try
        {
            var info = asm.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
            if (info != null && info.Length > 0)
                return ((AssemblyInformationalVersionAttribute)info[0]).InformationalVersion;
            return asm.GetName().Version.ToString();
        }
        catch
        {
            return "?";
        }
    }

    static string FindRuntimeDir(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(startDir);
            for (var i = 0; i < 4 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "_runtime");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        catch { }
        return null;
    }

    static void AppendDirectoryListing(StringBuilder sb, string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var files = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < files.Length; i++)
            {
                long size = 0;
                try { size = new FileInfo(files[i]).Length; } catch { }
                sb.AppendLine(Path.GetFileName(files[i]) + "\t" + size + "\t" + SafeStamp(files[i]));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("(列目录失败: " + ex.GetType().Name + ")");
        }
    }

    static void AppendRecentLogs(StringBuilder sb, string logDir, int maxFiles, int maxLinesPerFile)
    {
        sb.AppendLine("## 最近日志");
        try
        {
            if (!Directory.Exists(logDir))
            {
                sb.AppendLine("(日志目录不存在: " + logDir + ")");
                sb.AppendLine();
                return;
            }

            var files = Directory.GetFiles(logDir, "upload-*.log", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var start = Math.Max(0, files.Length - maxFiles);
            for (var i = start; i < files.Length; i++)
            {
                sb.AppendLine();
                sb.AppendLine("### " + Path.GetFileName(files[i]) + " (" + new FileInfo(files[i]).Length + " bytes)");
                var lines = File.ReadAllLines(files[i], Encoding.UTF8);
                var from = Math.Max(0, lines.Length - maxLinesPerFile);
                if (from > 0) sb.AppendLine("… 省略前 " + from + " 行 …");
                for (var l = from; l < lines.Length; l++)
                    sb.AppendLine(Redact(lines[l]));
            }
            sb.AppendLine();
            if (files.Length > maxFiles)
                sb.AppendLine("(共 " + files.Length + " 个日志，只保留最近 " + maxFiles + " 个)");
        }
        catch (Exception ex)
        {
            sb.AppendLine("(读日志失败: " + ex.GetType().Name + " " + ex.Message + ")");
        }
    }

    static string SafeStamp(string path)
    {
        try { return File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss"); } catch { return "?"; }
    }

    static string Redact(string line)
    {
        if (string.IsNullOrEmpty(line)) return line;
        line = Regex.Replace(line, "eyJ[A-Za-z0-9_\\-\\.]{8,}", "<jwt>");
        line = Regex.Replace(line, "(?i)([A-Z]:\\\\Users\\\\)[^\\\\\\r\\n]+", "$1<user>");
        line = Regex.Replace(line, "(?i)(authToken|auth_token|totp|password|apiKey|cookie)(\"?\\s*[:=]\\s*\"?)[^\",\\s}]+", "$1$2<redacted>");
        return line;
    }
}
