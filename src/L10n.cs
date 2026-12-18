using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

// Tiny translation layer for the shell. The UI is authored in Simplified Chinese, so every
// user visible string is looked up by its own source text: Chinese machines get the text
// back unchanged, Traditional ones get it converted, everything else gets the English table.
// Missing entries fall back to the source text instead of blowing up the layout.
internal static class L10n
{
    public enum UiLanguage
    {
        English = 0,
        SimplifiedChinese = 1,
        TraditionalChinese = 2
    }

    private static UiLanguage current = UiLanguage.SimplifiedChinese;
    private static bool initialized;
    private static string settingsPath;

    public static UiLanguage Current { get { EnsureInitialized(); return current; } }

    public static string Code
    {
        get
        {
            switch (Current)
            {
                case UiLanguage.English: return "en";
                case UiLanguage.TraditionalChinese: return "zh-Hant";
                default: return "zh-Hans";
            }
        }
    }

    public static string DisplayName
    {
        get
        {
            switch (Current)
            {
                case UiLanguage.English: return "EN";
                case UiLanguage.TraditionalChinese: return "繁";
                default: return "简";
            }
        }
    }

    public static void Initialize(string baseDirectory)
    {
        settingsPath = string.IsNullOrEmpty(baseDirectory)
            ? null
            : Path.Combine(baseDirectory, "_runtime", "ui-lang.txt");

        var forced = Environment.GetEnvironmentVariable("ZEROX_UI_LANG");
        if (!string.IsNullOrEmpty(forced))
        {
            current = Parse(forced);
            initialized = true;
            return;
        }

        var saved = ReadSettings();
        if (!string.IsNullOrEmpty(saved))
        {
            current = Parse(saved);
            initialized = true;
            return;
        }

        current = DetectFromSystem();
        initialized = true;
    }

    private static void EnsureInitialized()
    {
        if (initialized) return;
        current = DetectFromSystem();
        initialized = true;
    }

    public static bool HasSavedChoice()
    {
        var saved = ReadSettings();
        return !string.IsNullOrEmpty(saved);
    }

    public static void SetLanguage(UiLanguage language)
    {
        current = language;
        initialized = true;
        WriteSettings(language);
    }

    public static UiLanguage Next()
    {
        switch (Current)
        {
            case UiLanguage.English: return UiLanguage.SimplifiedChinese;
            case UiLanguage.SimplifiedChinese: return UiLanguage.TraditionalChinese;
            default: return UiLanguage.English;
        }
    }

    private static UiLanguage Parse(string value)
    {
        if (string.IsNullOrEmpty(value)) return UiLanguage.SimplifiedChinese;
        var v = value.Trim().ToLowerInvariant();
        if (v.StartsWith("en")) return UiLanguage.English;
        if (v.StartsWith("zh-hant") || v.StartsWith("zh-tw") || v.StartsWith("zh-hk") || v.StartsWith("zh-mo")
            || v == "traditional" || v == "繁")
            return UiLanguage.TraditionalChinese;
        if (v.StartsWith("zh")) return UiLanguage.SimplifiedChinese;
        return UiLanguage.English;
    }

    private static UiLanguage DetectFromSystem()
    {
        string name = "";
        try { name = CultureInfo.CurrentUICulture.Name; } catch { }
        if (string.IsNullOrEmpty(name))
        {
            try { name = CultureInfo.InstalledUICulture.Name; } catch { }
        }

        if (!string.IsNullOrEmpty(name) && name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            if (name.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0
                || name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase))
                return UiLanguage.TraditionalChinese;
            return UiLanguage.SimplifiedChinese;
        }

        // Everything else — English, German, Japanese, ... — lands on the English UI.
        return UiLanguage.English;
    }

    private static string ReadSettings()
    {
        try
        {
            if (string.IsNullOrEmpty(settingsPath) || !File.Exists(settingsPath)) return null;
            return File.ReadAllText(settingsPath).Trim();
        }
        catch { return null; }
    }

    private static void WriteSettings(UiLanguage language)
    {
        try
        {
            if (string.IsNullOrEmpty(settingsPath)) return;
            var dir = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(settingsPath, Code);
        }
        catch { }
    }

    /// <summary>Translate one source (Simplified Chinese) string.</summary>
    public static string T(string source)
    {
        if (string.IsNullOrEmpty(source)) return source;
        switch (Current)
        {
            case UiLanguage.English:
                string english;
                if (English.TryGetValue(source, out english)) return english;
                // Multi-line placeholders are authored as one literal; translate line by line.
                if (source.IndexOf('\n') >= 0)
                {
                    var parts = source.Replace("\r\n", "\n").Split('\n');
                    for (var i = 0; i < parts.Length; i++)
                    {
                        string line;
                        parts[i] = English.TryGetValue(parts[i], out line) ? line : parts[i];
                    }
                    return string.Join("\r\n", parts);
                }
                return source;
            case UiLanguage.TraditionalChinese:
                return ToTraditional(source);
            default:
                return source;
        }
    }

    public static string T(string source, params object[] args)
    {
        var text = T(source);
        if (args == null || args.Length == 0) return text;
        try { return string.Format(text, args); }
        catch { return text; }
    }

    private static string ToTraditional(string source)
    {
        try
        {
            return Microsoft.VisualBasic.Strings.StrConv(source, Microsoft.VisualBasic.VbStrConv.TraditionalChinese, 0);
        }
        catch { return source; }
    }

    /// <summary>
    /// Walk a freshly built window and translate whatever text the construction code
    /// assigned directly. Idempotent: already translated strings miss the table and stay.
    /// </summary>
    public static void Localize(System.Windows.Forms.Control root)
    {
        if (root == null) return;
        if (Current == UiLanguage.SimplifiedChinese) return;
        try
        {
            var text = root.Text;
            if (!string.IsNullOrEmpty(text))
            {
                var translated = T(text);
                if (!string.Equals(translated, text, StringComparison.Ordinal)) root.Text = translated;
            }
            var listView = root as System.Windows.Forms.ListView;
            if (listView != null)
            {
                foreach (System.Windows.Forms.ColumnHeader column in listView.Columns)
                {
                    var header = T(column.Text);
                    if (!string.Equals(header, column.Text, StringComparison.Ordinal)) column.Text = header;
                }
            }
            foreach (System.Windows.Forms.Control child in root.Controls) Localize(child);
        }
        catch { }
    }

    private static readonly Dictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // ── shell ───────────────────────────────────────────────────────────
        { "VRC 热上传 · zerox", "VRC Hot Upload · zerox" },
        { " · 独立账号", " · separate session" },
        { "热上传", "Hot Upload" },
        { "模型", "Avatar" },
        { "世界", "World" },
        { "扫描", "Scan" },
        { "队列", "Queue" },
        { "下载", "Download" },
        { "账号", "Account" },
        { "锁", "Locks" },
        { "日志", "Logs" },
        { "作者：zerox", "by zerox" },

        // ── page headings ───────────────────────────────────────────────────
        { "模型上传", "Upload avatar" },
        { "选择模型、配好封面，交给上传队列。", "Pick an avatar, set a thumbnail, hand it to the queue." },
        { "世界上传", "Upload world" },
        { "同一世界，依次上传 PC 与 Quest。", "One world, PC first then Quest." },
        { "文件夹扫描", "Folder scan" },
        { "文件夹扫描 · 模型与世界", "Folder scan · avatars and worlds" },
        { "选择包含 VRCA / VRCW / 封面图片的文件夹，工具会自动扫描子目录并分类。", "Pick a folder with VRCA / VRCW / thumbnails; subfolders are scanned and sorted automatically." },
        { "上传队列", "Upload queue" },
        { "本地处理、文件传输、服务器检测分阶段展示。", "Local build, transfer and server checks, stage by stage." },
        { "模型下载", "Download avatars" },
        { "多选模型，每个文件夹同时保存模型、封面和简介。", "Select several avatars; each folder gets the bundle, thumbnail and description." },
        { "账号管理", "Account" },
        { "管理 VRChat 登录状态与账号会话。", "Manage the VRChat login and its session." },

        // ── section tags ────────────────────────────────────────────────────
        { "模型文件", "Avatar file" },
        { "展示信息", "Listing" },
        { "PC / Quest 平台文件", "PC / Quest files" },
        { "世界信息", "World details" },

        // ── fields ──────────────────────────────────────────────────────────
        { "VRCA 文件", "VRCA file" },
        { "模型名称", "Avatar name" },
        { "模型名称：", "Avatar name: " },
        { "简介（可选）", "Description (optional)" },
        { "封面", "Thumbnail" },
        { "更换封面", "Change cover" },
        { "发布状态：", "Visibility: " },
        { "发布状态：公开", "Visibility: public" },
        { "发布状态：私有", "Visibility: private" },
        { "private：私有 / public：公开", "private: only you / public: listed" },
        { "世界名称", "World name" },
        { "PC 世界（必选，可同时选择两个平台）", "PC world (required, both platforms allowed)" },
        { "Quest 世界（可选，可清空路径移除）", "Quest world (optional, clear the path to drop it)" },
        { "PC 签名文本文件（可选）", "PC signature file (optional)" },
        { "Quest 签名文本文件（可选）", "Quest signature file (optional)" },
        { "更新现有世界 / World ID（留空则新建）", "Update existing world / World ID (empty = new world)" },
        { "用户名 / 邮箱", "Username / e-mail" },
        { "密码", "Password" },
        { "验证码（需要时再填写）", "2FA code (fill when asked)" },
        { "选择封面图片", "Choose a thumbnail" },

        // ── buttons ─────────────────────────────────────────────────────────
        { "登录", "Log in" },
        { "验证并登录", "Verify and log in" },
        { "退出账号", "Log out" },
        { "进入工作空间", "Enter workspace" },
        { "选择文件", "Browse" },
        { "选择文件夹", "Choose folder" },
        { "开始上传   →", "Start upload   →" },
        { "开始上传", "Start upload" },
        { "预检查", "Pre-check" },
        { "开始扫描", "Start scan" },
        { "停止扫描", "Stop scan" },
        { "全选", "All" },
        { "全不选", "Clear" },
        { "反选", "Invert" },
        { "取消选择", "Clear selection" },
        { "上传已选", "Upload" },
        { "下载选中模型", "Download selected" },
        { "刷新", "Refresh" },
        { "取消", "Cancel" },
        { "关闭", "Close" },
        { "移除", "Remove" },
        { "复制 ID", "Copy ID" },
        { "复制选中", "Copy selected" },
        { "设置封面", "Set thumbnail" },
        { "用默认封面", "Use default thumbnail" },
        { "停止", "Stop" },
        { "停止并关闭", "Stop and close" },
        { "选择", "Select" },
        { "打开完整文件", "Open full file" },
        { "检查登录", "Check login" },
        { "更新资料", "Update listing" },

        // ── login screen ────────────────────────────────────────────────────
        { "VRChat 账号", "VRChat account" },
        { "登录 VRChat 账号，上传你的模型与世界。", "Log in to upload your avatars and worlds." },
        { "已连接 VRChat", "Connected to VRChat" },
        { "登录会话独立保存，可在此退出当前账号。", "The session is stored separately; log out here any time." },
        { "未登录", "Not signed in" },
        { "未登录 VRChat", "Not signed in" },
        { "未登录，请输入账号密码。", "Not signed in — enter your credentials." },
        { "已登录", "Signed in" },
        { "准备就绪。先登录 VRChat，再选择文件。", "Ready. Log in, then pick a file." },
        { "请先登录 VRChat 账号。", "Log in first." },
        { "请输入用户名和密码。", "Enter your username and password." },
        { "请输入验证码。", "Enter the 2FA code." },
        { "需要验证码，请输入后点击验证。", "A 2FA code is required; enter it and verify." },
        { "正在认证...", "Signing in..." },
        { "正在校验验证码...", "Checking the code..." },
        { "正在检查本地会话...", "Checking the saved session..." },
        { "登录已过期，请重新登录。", "The session expired; log in again." },
        { "登录已过期，请重新登录后继续上传。", "The session expired; log in again to continue." },
        { "登录已过期，请重新登录后再下载。", "The session expired; log in again to download." },

        // ── queue / status ──────────────────────────────────────────────────
        { "任务队列", "Queue" },
        { "还没有任务", "Nothing queued" },
        { "选择文件后开始上传。", "Pick a file to start uploading." },
        { "等待", "Waiting" },
        { "排队中", "Queued" },
        { "运行中", "Running" },
        { "完成", "Done" },
        { "已停止", "Stopped" },
        { "停止中", "Stopping" },
        { "准备中", "Preparing" },
        { "失败", "Failed" },
        { "成功", "Success" },
        { "部分完成", "Partly done" },
        { "部分成功", "Partly succeeded" },
        { "上传成功", "Uploaded" },
        { "上传失败", "Upload failed" },
        { "上传中", "Uploading" },
        { "预检查完成", "Pre-check passed" },
        { "预检查发现问题", "Pre-check found problems" },
        { "本地处理", "Local build" },
        { "本地完成", "Built" },
        { "本地处理完成", "Local build done" },
        { "改写完成", "Rewritten" },
        { "改写 bundle", "Rewrite bundle" },
        { "校验数据", "Verifying" },
        { "上传文件", "Uploading file" },
        { "上传封面", "Uploading thumbnail" },
        { "安全检测", "Security check" },
        { "安全检测失败", "Security check failed" },
        { "安全失败", "Security failed" },
        { "创建 avatar", "Creating avatar" },
        { "更新 avatar", "Updating avatar" },
        { "更新上传信息", "Updating upload info" },
        { "创建上传任务", "Creating upload task" },
        { "创建记录", "Creating record" },
        { "上传模型", "Uploading avatar" },
        { "上传签名", "Uploading signature" },
        { "上传 avatar bundle", "Uploading avatar bundle" },
        { "读取资源信息", "Reading assets" },
        { "本地处理资源", "Building assets" },
        { "任务详情 / 实时技术日志", "Task details / live log" },
        { "实时刷新并滚动到底部", "Auto-refresh, pinned to the bottom" },
        { "显示最新日志；完整内容保存在日志文件。", "Showing the latest lines; the full log is on disk." },
        { "界面保留最新片段；完整内容请打开文件。", "Only the latest lines are kept here; open the file for everything." },
        { "等待日志文件：", "Waiting for the log file: " },
        { "没有日志", "No log yet" },
        { "日志尚未创建", "The log has not been created yet" },
        { "当前任务还没有可打开的日志。", "This task has no log yet." },

        // ── scan ────────────────────────────────────────────────────────────
        { "扫描结果", "Scan results" },
        { "选择文件夹后开始扫描", "Choose a folder to scan" },
        { "已选择文件夹，点击“开始扫描”。", "Folder selected — hit Start scan." },
        { "正在扫描…（大模型要几秒到几十秒）", "Scanning… (big avatars take a few seconds)" },
        { "正在后台扫描模型、地图、平台、封面和简介...", "Scanning avatars, worlds, platforms, thumbnails and descriptions..." },
        { "正在扫描，结果会逐项出现...", "Scanning; results appear as they finish..." },
        { "扫描完成，可单独上传或批量加入。", "Scan finished — upload one by one or all at once." },
        { "扫描完成，没有找到 VRCA / VRCW", "Scan finished: no VRCA / VRCW found" },
        { "扫描完成，没有找到文件", "Scan finished: nothing found" },
        { "扫描完成，但部分文件读取失败。", "Scan finished, but some files could not be read." },
        { "扫描结束，部分文件读取失败", "Scan ended; some files failed to load" },
        { "扫描已停止，已显示的结果仍然保留。", "Scan stopped; the results so far are kept." },
        { "文件夹扫描已停止。", "Folder scan stopped." },
        { "扫描进行中；扫描工作台已展开为全宽视图。", "Scanning; the scan workspace is expanded to full width." },
        { "已恢复上次扫描结果", "Restored the previous scan" },
        { "已恢复上次扫描结果；文件发生变化时重新扫描即可。", "Previous scan restored; rescan if the files changed." },
        { "模型文件 · 已自动匹配封面", "Avatar file · thumbnail matched" },
        { "世界文件 · 平台识别完成", "World file · platform detected" },
        { "世界文件 · 平台识别失败", "World file · platform detection failed" },
        { "世界文件 · 已复用平台识别缓存", "World file · cached platform" },
        { "识别结果会逐条显示；普通版与面捕版独立列出。", "Matches are listed one by one; plain and face-tracking builds are separate." },
        { "普通版", "Plain build" },
        { "面捕版", "Face-tracking build" },
        { "同目录普通版", "Plain build next to it" },
        { "同目录面捕版", "Face-tracking build next to it" },
        { "普通模型", "Plain avatar" },
        { "面捕模型", "Face-tracking avatar" },
        { "面捕", "Face tracking" },
        { "地图", "World" },

        // ── download ────────────────────────────────────────────────────────
        { "下载选中模型 (", "Download selected (" },
        { "正在获取模型列表...", "Fetching your avatars..." },
        { "点击刷新获取当前账号模型。", "Hit Refresh to load the avatars of this account." },
        { "搜索模型名称", "Search avatar name" },
        { "选择列表中的模型查看封面", "Pick an avatar to preview its thumbnail" },
        { "下载完成，模型与封面已保存。", "Download finished; bundle and thumbnail saved." },
        { "下载时会同时保存同名 PNG 封面", "A matching PNG thumbnail is saved next to it" },
        { "下载包含封面和简介", "Downloads include the thumbnail and description" },
        { "无原始封面，下载时生成默认封面", "No original thumbnail; a default one is generated" },
        { "封面加载失败，模型仍可下载", "Thumbnail failed to load; the avatar still downloads" },
        { "原始封面", "Original thumbnail" },
        { "默认封面", "Default thumbnail" },
        { "尚未选择模型", "No avatar selected" },
        { "准备下载 ", "Preparing " },
        { "正在下载 ", "Downloading " },

        // ── messages ────────────────────────────────────────────────────────
        { "任务仍在运行", "Tasks still running" },
        { "仍有上传、扫描、预检查或下载任务，请先停止任务或等待完成，再关闭窗口。", "Uploads, scans, pre-checks or downloads are still running. Stop them or wait before closing." },
        { "请先停止上传或等待下载完成，再切换账号。", "Stop the upload or wait for the download before switching accounts." },
        { "请先选择 VRCA 文件。", "Choose a VRCA file first." },
        { "请先选择有效的 VRCW 文件。", "Choose a valid VRCW file first." },
        { "请先选择一个或多个模型。", "Select one or more avatars first." },
        { "请先勾选需要上传的模型或世界。", "Tick the avatars or worlds you want to upload first." },
        { "请先选中需要设置封面的项目。", "Select the item you want to give a thumbnail to." },
        { "请先选中需要恢复默认封面的项目。", "Select the item whose thumbnail should be reset." },
        { "先选一个存在的 .vrca 文件。", "Pick an existing .vrca file first." },
        { "先在列表里选一行。", "Select a row in the list first." },
        { "请拖入一个 VRCA 文件；批量任务请使用文件夹扫描。", "Drop a VRCA file here; use folder scan for batches." },
        { "缺少世界平台探针。", "The world platform probe is missing." },
        { "世界平台探针没有返回结果。", "The world platform probe returned nothing." },
        { "读取世界平台超时。", "Timed out reading the world platform." },
        { "读取世界平台失败：", "Reading the world platform failed: " },
        { "缺少 PC 世界文件，无法创建任务", "No PC world file; the task cannot start" },
        { "签名文本超过 1 MB，请确认选的不是模型或世界文件。", "The signature file is over 1 MB — make sure it is not an avatar or world." },
        { "签名文本读取失败", "The signature file could not be read" },
        { "签名文本为空，请重新选择或清空路径。", "The signature file is empty; pick another or clear the path." },
        { "使用签名文本更新时，请填写完整有效的 World ID。", "When updating with a signature, fill in a complete World ID." },
        { "上传接口返回登录异常，但当前会话仍有效，请重试该任务。", "The upload endpoint reported a login error, but this session is still valid — retry the task." },
        { "上传失败，请打开详情查看完整日志。", "Upload failed; open the details for the full log." },
        { "安全检测失败，请打开详情查看完整日志。", "Security check failed; open the details for the full log." },
        { "获取列表失败，请稍后重试。", "Could not load the list; try again later." },
        { "下载失败，请稍后重试。", "Download failed; try again later." },
        { "部分模型下载失败，请查看提示。", "Some avatars failed to download; check the messages." },
        { "未知错误", "Unknown error" },
        { "出错：", "Error: " },

        // ── model lock dialog ───────────────────────────────────────────────
        { "模型密码检查", "Model lock inspector" },
        { "模型密码检查 · zerox", "Model lock inspector · zerox" },
        { "选一个 .vrca，扫出包内像密码 / 解锁开关的字符串。只读，不改文件。", "Pick a .vrca and scan it for password-like strings and unlock toggles. Read-only." },
        { "破解轮盘密码", "Crack code" },
        { "额外关键词（逗号分隔，可留空）", "Extra keywords" },
        { "只看 4-10 位数字码", "Only 4-10 digit codes" },
        { "找到的字段 / 位置", "Field / offset" },
        { "值", "Value" },
        { "字段 ", "Field " },
        { "字节串 ", "Bytes " },
        { "等待选择文件。", "Waiting for a file." },
        { "正在还原轮盘密码…（读动画状态机的跳转条件）", "Rebuilding the keypad code… (reading animator transitions)" },
        { "轮盘密码  ", "Keypad code  " },
        { "链路 ", "Chain " },
        { "没找到像密码的字段。可以勾上「只看数字码」、换关键词，或换个更接近解锁脚本的包再试。", "No password-like fields. Try the digit filter, other keywords, or another package." },
        { "条候选，双击任意一行可复制值。", "candidates; double-click a row to copy it." },
        { "复制失败，请手动选中文字。", "Copy failed; select the text manually." },
        { "已复制：", "Copied: " },
        { "找到 ", "Found " },
        { "找不到 ", "Missing " },

        // ── file filters ────────────────────────────────────────────────────
        { "VRChat avatar (*.vrca)|*.vrca|所有文件 (*.*)|*.*", "VRChat avatar (*.vrca)|*.vrca|All files (*.*)|*.*" },
        { "VRCW 文件 (*.vrcw)|*.vrcw|所有文件 (*.*)|*.*", "VRCW world (*.vrcw)|*.vrcw|All files (*.*)|*.*" },
        { "签名文本 (*.txt)|*.txt|所有文件 (*.*)|*.*", "Signature text (*.txt)|*.txt|All files (*.*)|*.*" },
        { "图片 (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|所有文件 (*.*)|*.*", "Image (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|All files (*.*)|*.*" },

        // language switch
        { "界面语言", "Language" },
        { "轮盘密码", "Keypad code" },
        { "找到 {0} 条候选，双击任意一行可复制值。", "Found {0} candidate(s); double-click a row to copy it." },
        { "名称", "Name" },
        { "版本", "Ver" },
        { "大小", "Size" },
        { "时间", "Uploaded" },
        { "状态", "Cover" },
        { "已找到 {0} 个可下载模型，其中 {1} 个可使用原始封面。", "Found {0} downloadable avatars, {1} with an original thumbnail." },
        { "正在加载封面...", "Loading thumbnail..." },
        { "AVATAR PREVIEW", "AVATAR PREVIEW" },
        { "模型 VRCA", "AVATARS · VRCA" },
        { "世界 VRCW · PC / Quest", "WORLDS · VRCW · PC / QUEST" },
        { "模型 / 世界所在文件夹", "Folder with avatars / worlds" },
        { "模型 {0} 个 · 世界 {1} 个 · 已选 {2}", "Avatars {0} · Worlds {1} · Selected {2}" },
        { " · 正在扫描...", " · scanning..." },
        { "尚未选择世界文件", "No world file selected" },
        { "尚未选择模型文件", "No avatar file selected" },
        { "世界文件已选择", "World file selected" },

        // leftovers found on the English pass
        { "私有", "Private" },
        { "公开", "Public" },
        { "LZMA 标准打包", "Standard LZMA build" },
        { "快速打包（实验）", "Fast build (experimental)" },
        { "封面、平台与版本清楚分组，扫描结果逐条显示。", "Thumbnails, platforms and variants grouped; matches listed one by one." },
        { "选择包含 VRCA / VRCW 的文件夹，工具会自动扫描子目录。", "Pick a folder with VRCA / VRCW files; subfolders are scanned automatically." },
        { "账号信息读取中...", "Loading account..." },
        { "加载中...", "Loading..." },
        { "未登录 VRChat 账号", "Not signed in" },
        { "退出并返回登录", "Log out and return" },
        { "当前会话状态未知，重新检查登录。", "Session state unknown; checking again." },
        { "点击刷新加载账号模型列表。", "Hit Refresh to load your avatars." },

        // ── Mianchuan unlock engine integration ─────────────────────────────
        { "去锁另存", "Unlock → save as" },
        { "正在用眠川引擎还原轮盘密码…（通常 1-3 秒）", "Cracking the keypad with the Mianchuan engine… (usually 1-3 s)" },
        { "眠川引擎 {0} ms", "Mianchuan engine {0} ms" },
        { "眠川引擎未返回候选", "Mianchuan engine returned no candidate" },
        { "眠川引擎未完成", "Mianchuan engine did not finish" },
        { "回退到内置求解器", "falling back to the built-in solver" },
        { "找不到去锁引擎", "Unlock engine not found: " },
        { "另存为去锁副本", "Save unlocked copy as" },
        { "不能覆盖原始文件，请另存为其它名字。", "The original file cannot be overwritten; choose another name." },
        { "正在解除密码锁并写出去锁副本…", "Removing the password lock into a new copy…" },
        { "去锁完成：写入 {0} 处等长补丁（{1} 字节），二次复解析 {2} 个对象，第 0 帧解锁校验={3}，用时 {4} ms。\r\n已另存：{5}", "Unlocked: {0} equal-length patch(es) written ({1} bytes), {2} object(s) re-parsed, frame-0 unlock check = {3}, took {4} ms.\r\nSaved as: {5}" },
        { "通过", "pass" },
        { "未通过", "fail" },
        { "去锁失败：", "Unlock failed: " }
    };
}
