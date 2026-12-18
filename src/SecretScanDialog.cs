using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using HotUploadPreview;

namespace VrcaUploader
{
    /// <summary>
    /// 模型密码 / 授权检查：把 .vrca 里像密码、解锁开关的字符串找出来。
    ///
    /// VRChat 模型锁是客户端校验，密码必然写在包内（UdonSharp 的 string 字段，或 Udon
    /// program 里的常量串）。这个窗口不联网、不改包，只把候选值列出来，方便自己确认。
    /// </summary>
    internal sealed class SecretScanDialog : Form
    {
        private readonly string _toolDirectory;

        private TextBox _pathBox;
        private TextBox _keywordBox;
        private CheckBox _digitsBox;
        private ActionButton _scanButton;
        private ActionButton _crackButton;
        private ActionButton _unlockButton;
        private ActionButton _copyButton;
        private ListView _list;
        private Label _status;

        private Thread _worker;
        private volatile bool _busy;

        public SecretScanDialog(string toolDirectory)
        {
            _toolDirectory = toolDirectory;
            Text = "模型密码检查 · zerox";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(980, 640);
            MinimumSize = new Size(820, 520);
            BackColor = Theme.Back;
            ForeColor = Theme.Ink;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            DoubleBuffered = true;
            BuildView();
            L10n.Localize(this);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { WindowChrome.ApplyDarkTitleBar(this); } catch { }
            try { Backdrop.Attach(this); } catch { }
        }

        private void BuildView()
        {
            var title = new Label
            {
                Text = L10n.T("模型密码检查"),
                ForeColor = Theme.Ink,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 19f, FontStyle.Bold),
                Location = new Point(26, 18),
                Size = new Size(420, 40)
            };
            Controls.Add(title);

            var hint = new Label
            {
                Text = L10n.T("选一个 .vrca，扫出包内像密码 / 解锁开关的字符串。只读，不改文件。"),
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 9f),
                Location = new Point(28, 60),
                Size = new Size(700, 24)
            };
            Controls.Add(hint);

            var card = new Surface
            {
                Location = new Point(26, 96),
                Size = new Size(ClientSize.Width - 52, 96),
                Fill = Theme.Surface,
                Border = Theme.Line,
                Glassy = false
            };
            Controls.Add(card);

            var pathLabel = new Label
            {
                Text = L10n.T("VRCA 文件"),
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 9f),
                Location = new Point(20, 16),
                Size = new Size(120, 22)
            };
            card.Controls.Add(pathLabel);

            _pathBox = new TextBox
            {
                Location = new Point(20, 42),
                Size = new Size(card.Width - 436, 28),
                BackColor = Theme.Input,
                ForeColor = Theme.Ink,
                BorderStyle = BorderStyle.FixedSingle
            };
            card.Controls.Add(_pathBox);

            var pick = new ActionButton("选择文件", false)
            {
                Location = new Point(card.Width - 128, 41),
                Size = new Size(108, 30),
                Tint = Theme.Line
            };
            pick.Click += delegate { PickFile(); };
            card.Controls.Add(pick);

            _crackButton = new ActionButton(L10n.T("破解轮盘密码"), true)
            {
                Location = new Point(card.Width - 286, 41),
                Size = new Size(148, 30)
            };
            _crackButton.Click += delegate { StartCrack(); };
            card.Controls.Add(_crackButton);

            _unlockButton = new ActionButton("去锁另存", false)
            {
                Location = new Point(card.Width - 416, 41),
                Size = new Size(120, 30),
                Tint = Theme.Line
            };
            _unlockButton.Click += delegate { StartUnlock(); };
            card.Controls.Add(_unlockButton);

            card.Resize += delegate
            {
                _pathBox.Width = Math.Max(120, card.Width - 436);
                _unlockButton.Left = card.Width - 416;
                _crackButton.Left = card.Width - 286;
                pick.Left = card.Width - 128;
            };

            var options = new Surface
            {
                Location = new Point(26, 204),
                Size = new Size(ClientSize.Width - 52, 66),
                Fill = Theme.Surface,
                Border = Theme.Line,
                Glassy = false
            };
            Controls.Add(options);

            var keyLabel = new Label
            {
                Text = L10n.T("额外关键词（逗号分隔，可留空）"),
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 9f),
                Location = new Point(20, 8),
                Size = new Size(300, 20)
            };
            options.Controls.Add(keyLabel);

            _keywordBox = new TextBox
            {
                Location = new Point(20, 30),
                Size = new Size(420, 26),
                BackColor = Theme.Input,
                ForeColor = Theme.Ink,
                BorderStyle = BorderStyle.FixedSingle
            };
            options.Controls.Add(_keywordBox);

            _digitsBox = new CheckBox
            {
                Text = L10n.T("只看 4-10 位数字码"),
                ForeColor = Theme.Ink,
                BackColor = Color.Transparent,
                Location = new Point(452, 31),
                Size = new Size(168, 24)
            };
            options.Controls.Add(_digitsBox);

            _scanButton = new ActionButton("开始扫描", true)
            {
                Location = new Point(options.Width - 286, 28),
                Size = new Size(136, 32)
            };
            _scanButton.Click += delegate { StartScan(); };
            options.Controls.Add(_scanButton);

            _copyButton = new ActionButton("复制选中", false)
            {
                Location = new Point(options.Width - 142, 28),
                Size = new Size(124, 32),
                Tint = Theme.Line
            };
            _copyButton.Click += delegate { CopySelected(); };
            options.Controls.Add(_copyButton);

            options.Resize += delegate
            {
                _scanButton.Left = options.Width - 286;
                _copyButton.Left = options.Width - 142;
            };

            _list = new ListView
            {
                Location = new Point(26, 298),
                Size = new Size(ClientSize.Width - 52, ClientSize.Height - 360),
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Input,
                ForeColor = Theme.Ink,
                OwnerDraw = false,
                HeaderStyle = ColumnHeaderStyle.None,
                HideSelection = false
            };
            _list.Columns.Add("找到的字段 / 位置", 420);
            _list.Columns.Add("值", 420);
            Controls.Add(new Label
            {
                Text = L10n.T("找到的字段 / 位置"),
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 9f),
                Location = new Point(28, 276),
                Size = new Size(280, 20)
            });
            Controls.Add(new Label
            {
                Text = L10n.T("值"),
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 9f),
                Location = new Point(452, 276),
                Size = new Size(80, 20)
            });
            _list.DoubleClick += delegate { CopySelected(); };
            Controls.Add(_list);

            _status = new Label
            {
                Text = L10n.T("等待选择文件。"),
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 9f),
                Location = new Point(28, ClientSize.Height - 52),
                Size = new Size(ClientSize.Width - 56, 24)
            };
            Controls.Add(_status);

            Resize += delegate
            {
                card.Width = ClientSize.Width - 52;
                options.Width = ClientSize.Width - 52;
                _list.Size = new Size(ClientSize.Width - 52, Math.Max(120, ClientSize.Height - 360));
                _status.Location = new Point(28, ClientSize.Height - 52);
                _status.Width = ClientSize.Width - 56;
            };
        }

        private void PickFile()
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "选择要检查的 VRCA";
                dialog.Filter = "VRChat avatar (*.vrca)|*.vrca|所有文件 (*.*)|*.*";
                if (dialog.ShowDialog(this) == DialogResult.OK) _pathBox.Text = dialog.FileName;
            }
        }

        private string ResolveHotswapTool()
        {
            var direct = Path.Combine(_toolDirectory, "HotswapTool.exe");
            if (File.Exists(direct)) return direct;
            var nested = Path.Combine(_toolDirectory, "tools", "HotswapTool.exe");
            if (File.Exists(nested)) return nested;
            return direct;
        }

        private string ResolveUpstreamUnlocker()
        {
            var direct = Path.Combine(_toolDirectory, RustLockEngine.FileName);
            if (File.Exists(direct)) return direct;
            var nested = Path.Combine(_toolDirectory, "tools", RustLockEngine.FileName);
            if (File.Exists(nested)) return nested;
            return direct;
        }

        private void StartCrack()
        {
            if (_busy) return;
            var input = _pathBox.Text == null ? "" : _pathBox.Text.Trim();
            if (input.Length == 0 || !File.Exists(input))
            {
                _status.Text = L10n.T("先选一个存在的 .vrca 文件。");
                return;
            }

            var tool = ResolveHotswapTool();
            if (!File.Exists(tool))
            {
                _status.Text = "找不到 " + tool + "，请先运行 build.ps1。";
                return;
            }

            var upstream = ResolveUpstreamUnlocker();
            var useUpstream = File.Exists(upstream);

            _busy = true;
            _scanButton.Enabled = false;
            _crackButton.Enabled = false;
            _unlockButton.Enabled = false;
            _list.Items.Clear();
            _status.Text = useUpstream
                ? L10n.T("正在用眠川引擎还原轮盘密码…（通常 1-3 秒）")
                : L10n.T("正在还原轮盘密码…（读动画状态机的跳转条件）");

            _worker = new Thread(delegate ()
            {
                var lines = new List<string>();
                var summary = new StringBuilder();
                bool upstreamDone = false;
                try
                {
                    if (useUpstream)
                    {
                        // 眠川的 Rust 引擎（符号求解 + VM 错码验证）更快也更准，优先使用。
                        var scan = RustLockEngine.Scan(upstream, input);
                        if (scan.Ok && scan.Candidates.Count > 0)
                        {
                            foreach (var cand in scan.Candidates)
                            {
                                var value = cand.Digits.Length > 0 ? cand.Digits : cand.Code;
                                if (value.Length == 0) continue;
                                var place = L10n.T("轮盘密码") + "  " +
                                            (cand.Layer.Length > 0 ? cand.Layer + " / " : "") + cand.Parameter;
                                lines.Add(place + "\t" + value);
                            }
                            upstreamDone = lines.Count > 0;
                            if (upstreamDone)
                            {
                                var first = scan.Candidates[0];
                                summary.Append(L10n.T("眠川引擎 {0} ms", scan.ElapsedMs));
                                if (first.Route.Length > 0) summary.Append("  ·  ").Append(first.Route);
                            }
                        }
                        else if (scan.Ok)
                        {
                            summary.Append(L10n.T("眠川引擎未返回候选"));
                        }
                        else
                        {
                            summary.Append(L10n.T("眠川引擎未完成")).Append("（").Append(scan.Error).Append("）");
                        }
                    }
                }
                catch (Exception ex)
                {
                    summary.Append(ex.Message);
                }

                if (!upstreamDone)
                {
                    // 回退：我们自己的 C# 状态机求解器（单参数逐位 Passcode != N）。
                    if (useUpstream)
                    {
                        lines.Clear();
                        summary.Append("  ·  ").Append(L10n.T("回退到内置求解器"));
                    }
                    try
                    {
                        RunTool(tool, input, "--crack-lock", "", false, lines, summary);
                    }
                    catch (Exception ex)
                    {
                        lines.Add("ERROR\t" + ex.Message);
                    }
                }

                try
                {
                    BeginInvoke((MethodInvoker)delegate { FinishScan(lines, summary.ToString()); });
                }
                catch
                {
                }
            });
            _worker.IsBackground = true;
            _worker.Start();
        }

        private void StartUnlock()
        {
            if (_busy) return;
            var input = _pathBox.Text == null ? "" : _pathBox.Text.Trim();
            if (input.Length == 0 || !File.Exists(input))
            {
                _status.Text = L10n.T("先选一个存在的 .vrca 文件。");
                return;
            }
            var engine = ResolveUpstreamUnlocker();
            if (!File.Exists(engine))
            {
                _status.Text = L10n.T("找不到去锁引擎") + " " + engine;
                return;
            }

            string chosen;
            try
            {
                var folder = Path.GetDirectoryName(input);
                using (var dialog = new SaveFileDialog())
                {
                    dialog.Title = L10n.T("另存为去锁副本");
                    dialog.Filter = L10n.T("VRChat avatar (*.vrca)|*.vrca|所有文件 (*.*)|*.*");
                    dialog.InitialDirectory = folder;
                    dialog.FileName = Path.GetFileNameWithoutExtension(input) + "_已去锁.vrca";
                    dialog.OverwritePrompt = true;
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    chosen = dialog.FileName;
                }
                if (string.Equals(Path.GetFullPath(chosen), Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase))
                {
                    _status.Text = L10n.T("不能覆盖原始文件，请另存为其它名字。");
                    return;
                }
            }
            catch (Exception ex)
            {
                _status.Text = L10n.T("去锁失败：") + ex.Message;
                return;
            }

            _busy = true;
            _scanButton.Enabled = false;
            _crackButton.Enabled = false;
            _unlockButton.Enabled = false;
            _status.Text = L10n.T("正在解除密码锁并写出去锁副本…");

            var target = chosen;
            _worker = new Thread(delegate ()
            {
                bool ok = false;
                string message;
                try
                {
                    var outcome = RustLockEngine.Unlock(engine, input, target);
                    if (outcome.Ok)
                    {
                        ok = true;
                        message = L10n.T("去锁完成：写入 {0} 处等长补丁（{1} 字节），二次复解析 {2} 个对象，第 0 帧解锁校验={3}，用时 {4} ms。\r\n已另存：{5}",
                                         outcome.PatchCount, outcome.PatchedBytes, outcome.ReparsedObjects,
                                         outcome.Frame0Verified ? L10n.T("通过") : L10n.T("未通过"),
                                         outcome.ElapsedMs, target);
                    }
                    else
                    {
                        message = L10n.T("去锁失败：") + outcome.Error;
                    }
                }
                catch (Exception ex)
                {
                    message = L10n.T("去锁失败：") + ex.Message;
                }

                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        _busy = false;
                        _scanButton.Enabled = true;
                        _crackButton.Enabled = true;
                        _unlockButton.Enabled = true;
                        _status.Text = message.Replace("\r\n", "  ");
                        MessageBox.Show(this, message, "zerox · VRCA Unlocker", MessageBoxButtons.OK,
                                        ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    });
                }
                catch
                {
                }
            });
            _worker.IsBackground = true;
            _worker.Start();
        }

        private void StartScan()
        {
            if (_busy) return;
            var input = _pathBox.Text == null ? "" : _pathBox.Text.Trim();
            if (input.Length == 0 || !File.Exists(input))
            {
                _status.Text = L10n.T("先选一个存在的 .vrca 文件。");
                return;
            }

            var tool = ResolveHotswapTool();
            if (!File.Exists(tool))
            {
                _status.Text = "找不到 " + tool + "，请先运行 build.ps1。";
                return;
            }

            _busy = true;
            _scanButton.Enabled = false;
            _crackButton.Enabled = false;
            _unlockButton.Enabled = false;
            _list.Items.Clear();
            _status.Text = L10n.T("正在扫描…（大模型要几秒到几十秒）");

            var keywords = _keywordBox.Text == null ? "" : _keywordBox.Text.Trim();
            var digits = _digitsBox.Checked;

            _worker = new Thread(delegate ()
            {
                var lines = new List<string>();
                var summary = new StringBuilder();
                try
                {
                    RunTool(tool, input, "--scan-fields", keywords, digits, lines, summary);
                    RunTool(tool, input, "--scan-strings", keywords, digits, lines, summary);
                }
                catch (Exception ex)
                {
                    lines.Add("ERROR\t" + ex.Message);
                }

                try
                {
                    BeginInvoke((MethodInvoker)delegate { FinishScan(lines, summary.ToString()); });
                }
                catch
                {
                    // 窗口已关闭
                }
            });
            _worker.IsBackground = true;
            _worker.Start();
        }

        private void RunTool(string tool, string input, string mode, string keywords, bool digits,
                             List<string> lines, StringBuilder summary)
        {
            var info = new ProcessStartInfo();
            info.FileName = tool;
            var arguments = new StringBuilder();
            arguments.Append(mode).Append(" \"").Append(input).Append("\" --limit 500");
            if (!string.IsNullOrEmpty(keywords)) arguments.Append(" --keyword \"").Append(keywords).Append("\"");
            if (digits) arguments.Append(" --digits");
            info.Arguments = arguments.ToString();
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.WorkingDirectory = Path.GetDirectoryName(tool);

            using (var process = Process.Start(info))
            {
                if (process == null) return;
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                var text = output == null ? "" : output;
                foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (raw.StartsWith("FIELD|", StringComparison.Ordinal))
                    {
                        var field = ExtractTag(raw, "field=");
                        var value = ExtractTag(raw, "value=");
                        var asset = ExtractTag(raw, "asset=");
                        if (value.Length == 0) continue;
                        lines.Add("字段 " + field + "  @ " + asset + "\t" + value);
                    }
                    else if (raw.StartsWith("STR|", StringComparison.Ordinal))
                    {
                        var textValue = ExtractTag(raw, "text=");
                        var kind = raw.StartsWith("STR|utf16", StringComparison.Ordinal) ? "utf16" : "ascii";
                        var at = ExtractTag(raw, "offset=");
                        if (textValue.Length == 0) continue;
                        lines.Add("字节串 " + kind + "  @ " + at + "\t" + textValue);
                    }
                    else if (raw.StartsWith("LOCK|", StringComparison.Ordinal))
                    {
                        var code = ExtractTag(raw, "code=");
                        var layer = ExtractTag(raw, "layer=");
                        var param = ExtractTag(raw, "param=");
                        if (code.Length == 0) continue;
                        lines.Add(L10n.T("轮盘密码") + "  " + layer + " / " + param + "\t" + code);
                    }
                    else if (raw.StartsWith("CHAIN|", StringComparison.Ordinal))
                    {
                        summary.Append(L10n.T("链路 ")).Append(raw.Substring(6).Trim()).Append("  ");
                    }
                    else if (raw.StartsWith("SUMMARY|", StringComparison.Ordinal))
                    {
                        summary.Append(raw.Substring(8)).Append("  ");
                    }
                }
            }
        }

        private static string ExtractTag(string line, string tag)
        {
            int index = line.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return "";
            var rest = line.Substring(index + tag.Length);
            int cut = rest.IndexOf('|');
            return cut >= 0 ? rest.Substring(0, cut) : rest;
        }

        private void FinishScan(List<string> lines, string summary)
        {
            _busy = false;
            _scanButton.Enabled = true;
            _crackButton.Enabled = true;
            _unlockButton.Enabled = true;
            _list.BeginUpdate();
            foreach (var line in lines)
            {
                if (line.StartsWith("ERROR\t", StringComparison.Ordinal))
                {
                    _status.Text = "出错：" + line.Substring(6);
                    continue;
                }
                var parts = line.Split('\t');
                var item = new ListViewItem(parts[0]);
                if (parts.Length > 1) item.SubItems.Add(parts[1]);
                _list.Items.Add(item);
            }
            _list.EndUpdate();

            if (_list.Items.Count == 0)
                _status.Text = "没找到像密码的字段。可以勾上「只看数字码」、换关键词，或换个更接近解锁脚本的包再试。" +
                               (summary.Length > 0 ? "  (" + summary.Trim() + ")" : "");
            else
                _status.Text = L10n.T("找到 {0} 条候选，双击任意一行可复制值。", _list.Items.Count) +
                               (summary.Length > 0 ? "  (" + summary.Trim() + ")" : "");
        }

        private void CopySelected()
        {
            if (_list.SelectedItems.Count == 0)
            {
                _status.Text = L10n.T("先在列表里选一行。");
                return;
            }
            var item = _list.SelectedItems[0];
            var value = item.SubItems.Count > 1 ? item.SubItems[1].Text : item.Text;
            try
            {
                Clipboard.SetText(value);
                _status.Text = "已复制：" + value;
            }
            catch
            {
                _status.Text = L10n.T("复制失败，请手动选中文字。");
            }
        }
    }
}
