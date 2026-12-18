using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace VrcaUploader
{
    /// <summary>
    /// 眠川（pig1797）的 VRCA-ReverseUnlocker（Rust，AGPL-3.0）作为外部引擎的适配层。
    ///
    /// 破解：那个程序只提供 WebView2 图形界面（没有扫描命令行）。我们在启动它时给 WebView2 加一个
    /// 本机回环的调试端口，连上页面后调用它自己的 JS 桥（window.chrome.webview.postMessage）
    /// 发 "scan_vrca"，再读回 window.__fromRust 收到的结果。全程只走 127.0.0.1，不联网。
    /// 去锁：它自带命令行 --self-test <src> --unlock-test <src> <dst> --out report.json，
    /// 直接调用即可拿到另存的无损去锁副本和回执。
    /// </summary>
    internal static class RustLockEngine
    {
        public const string FileName = "VRCA-ReverseUnlocker.exe";

        public sealed class Candidate
        {
            public string Code = "";
            public string Digits = "";
            public string Route = "";
            public string MenuName = "";
            public string Method = "";
            public string Confidence = "";
            public string Layer = "";
            public string Parameter = "";
            public string RequiresContact = "";
            public List<string> StepLabels = new List<string>();
        }

        public sealed class ScanOutcome
        {
            public bool Ok;
            public string Error = "";
            public int ElapsedMs;
            public string Summary = "";
            public string Engine = "";
            public List<Candidate> Candidates = new List<Candidate>();
        }

        public sealed class UnlockOutcome
        {
            public bool Ok;
            public string Error = "";
            public int PatchCount;
            public long PatchedBytes;
            public bool Frame0Verified;
            public int ReparsedObjects;
            public long ElapsedMs;
            public string OutputSha256 = "";
            public string OutputPath = "";
            public List<string> Actions = new List<string>();
        }

        // ── 扫描 ────────────────────────────────────────────────────────────

        public static ScanOutcome Scan(string exePath, string vrcaPath)
        {
            var outcome = new ScanOutcome();
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                outcome.Error = "找不到 " + FileName;
                return outcome;
            }
            if (string.IsNullOrEmpty(vrcaPath) || !File.Exists(vrcaPath))
            {
                outcome.Error = "找不到 VRCA 文件";
                return outcome;
            }

            int port = PickFreePort();
            Process process = null;
            ClientWebSocket ws = null;
            StringBuilder log = new StringBuilder();
            try
            {
                var info = new ProcessStartInfo();
                info.FileName = exePath;
                info.Arguments = "";
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.WindowStyle = ProcessWindowStyle.Hidden;
                info.WorkingDirectory = Path.GetDirectoryName(exePath);
                info.EnvironmentVariables["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] =
                    "--remote-debugging-port=" + port + " --remote-allow-origins=*";
                process = Process.Start(info);
                if (process == null) throw new Exception("无法启动 " + FileName);

                string wsUrl = WaitForDevToolsTarget(port, process, 25000, log);
                if (string.IsNullOrEmpty(wsUrl)) throw new Exception("引擎界面未就绪（" + log.ToString().Trim() + "）");

                ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Origin", "http://127.0.0.1:" + port);
                var connect = ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);
                if (!connect.Wait(10000)) throw new TimeoutException("连接引擎调试端口超时");

                int nextId = 1;
                Eval(ws, ref nextId, "window.__cap=null;window.__fromRust=function(m){window.__cap=m;};'hooked'", 10000);

                string expression = "window.chrome.webview.postMessage(JSON.stringify({cmd:'scan_vrca',path:" + JsonQuote(vrcaPath) + "}));'sent'";
                Eval(ws, ref nextId, expression, 10000);

                string state = "";
                var deadline = DateTime.UtcNow.AddSeconds(120);
                while (DateTime.UtcNow < deadline)
                {
                    state = Eval(ws, ref nextId, "String(window.__cap && window.__cap.event)", 10000);
                    if (state == "scan_done" || state == "op_error") break;
                    Thread.Sleep(200);
                }
                if (state == "op_error")
                {
                    throw new Exception(Eval(ws, ref nextId, "String((window.__cap && window.__cap.error) || 'engine error')", 10000));
                }
                if (state != "scan_done") throw new TimeoutException("引擎分析超时");

                // 只取需要的字段；带 HTML 的 trace 不回传，避免无谓的大字符串。
                const string mapper =
                    "JSON.stringify({elapsed:window.__cap.elapsed_ms,summary:window.__cap.summary,engine:window.__cap.unity_engine," +
                    "candidates:(window.__cap.candidates||[]).map(function(c){return {code:c.display_code,route:c.menu_route,menu:c.menu_name," +
                    "method:c.method,confidence:c.confidence,pre:c.requires_contact_prepulse||'',layer:c.layer_name,param:(c.steps&&c.steps[0]?c.steps[0].parameter:'')," +
                    "steps:(c.steps||[]).map(function(s){return {label:s.label,param:s.parameter,value:s.value,type:s.control_type};})};})})";
                string json = Eval(ws, ref nextId, mapper, 30000);
                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 16 * 1024 * 1024;
                var root = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) throw new Exception("引擎返回了无法解析的结果");

                outcome.ElapsedMs = ToInt(root, "elapsed");
                outcome.Summary = ToStr(root, "summary");
                outcome.Engine = ToStr(root, "engine");
                var list = root.ContainsKey("candidates") ? root["candidates"] as object[] : null;
                if (list != null)
                {
                    foreach (var raw in list)
                    {
                        var c = raw as Dictionary<string, object>;
                        if (c == null) continue;
                        var cand = new Candidate();
                        cand.Code = ToStr(c, "code");
                        cand.Route = ToStr(c, "route");
                        cand.MenuName = ToStr(c, "menu");
                        cand.Method = ToStr(c, "method");
                        cand.Confidence = ToStr(c, "confidence");
                        cand.RequiresContact = ToStr(c, "pre");
                        cand.Layer = ToStr(c, "layer");
                        cand.Parameter = ToStr(c, "param");
                        var steps = c.ContainsKey("steps") ? c["steps"] as object[] : null;
                        var digits = new StringBuilder();
                        bool keypad = steps != null && steps.Length > 0;
                        if (steps != null)
                        {
                            foreach (var rawStep in steps)
                            {
                                var step = rawStep as Dictionary<string, object>;
                                if (step == null) { keypad = false; continue; }
                                var label = ToStr(step, "label");
                                cand.StepLabels.Add(label);
                                if (string.IsNullOrEmpty(cand.Parameter)) cand.Parameter = ToStr(step, "param");
                                int type = ToInt(step, "type");
                                double value;
                                if (type == 101 && TryToDouble(step.ContainsKey("value") ? step["value"] : null, out value) &&
                                    value == Math.Floor(value) && value >= 0 && value <= 9)
                                {
                                    digits.Append(((int)value).ToString());
                                }
                                else
                                {
                                    keypad = false;
                                }
                            }
                        }
                        // 纯数字轮盘：每一位的按钮值就是数字（例如「第3项」的 Passcode=3）。
                        cand.Digits = keypad ? digits.ToString() : "";
                        outcome.Candidates.Add(cand);
                    }
                }
                outcome.Ok = true;
            }
            catch (Exception ex)
            {
                outcome.Ok = false;
                outcome.Error = Describe(ex);
            }
            finally
            {
                try { if (ws != null && ws.State == WebSocketState.Open) ws.Abort(); } catch { }
                try { if (ws != null) ws.Dispose(); } catch { }
                try
                {
                    if (process != null)
                    {
                        if (!process.HasExited) { process.Kill(); process.WaitForExit(4000); }
                        process.Dispose();
                    }
                }
                catch { }
            }
            return outcome;
        }

        private static int PickFreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static string WaitForDevToolsTarget(int port, Process process, int timeoutMs, StringBuilder log)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (process != null && process.HasExited) { log.Append("exit=" + process.ExitCode); break; }
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/json/list");
                    request.Proxy = null;
                    request.Timeout = 1000;
                    request.ReadWriteTimeout = 1000;
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        var text = reader.ReadToEnd();
                        var serializer = new JavaScriptSerializer();
                        var items = serializer.DeserializeObject(text) as object[];
                        if (items != null)
                        {
                            foreach (var item in items)
                            {
                                var map = item as Dictionary<string, object>;
                                if (map == null || !map.ContainsKey("webSocketDebuggerUrl")) continue;
                                var url = Convert.ToString(map["webSocketDebuggerUrl"]);
                                var type = map.ContainsKey("type") ? Convert.ToString(map["type"]) : "";
                                if (!string.IsNullOrEmpty(url) && (type == "page" || type.Length == 0)) return url;
                            }
                        }
                    }
                }
                catch
                {
                    // WebView2 还在启动
                }
                Thread.Sleep(250);
            }
            return null;
        }

        private static string Eval(ClientWebSocket ws, ref int nextId, string expression, int timeoutMs)
        {
            int id = nextId++;
            var sb = new StringBuilder();
            sb.Append("{\"id\":").Append(id).Append(",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":")
              .Append(JsonQuote(expression)).Append(",\"awaitPromise\":true,\"returnByValue\":true}}");
            byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
            var send = ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None);
            if (!send.Wait(10000)) throw new TimeoutException("向引擎发送指令超时");

            string idA = "\"id\":" + id + ",";
            string idB = "\"id\":" + id + "}";
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                string message = ReceiveText(ws, Math.Max(2000, (int)(deadline - DateTime.UtcNow).TotalMilliseconds));
                if (message == null) throw new Exception("引擎连接已断开");
                if (message.IndexOf(idA, StringComparison.Ordinal) < 0 && message.IndexOf(idB, StringComparison.Ordinal) < 0) continue;

                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 16 * 1024 * 1024;
                var root = serializer.DeserializeObject(message) as Dictionary<string, object>;
                if (root == null) throw new Exception("引擎调试响应无法解析");
                if (root.ContainsKey("error"))
                {
                    var err = root["error"] as Dictionary<string, object>;
                    throw new Exception("引擎调试错误：" + (err != null && err.ContainsKey("message") ? Convert.ToString(err["message"]) : "unknown"));
                }
                var result = root["result"] as Dictionary<string, object>;
                var inner = result != null && result.ContainsKey("result") ? result["result"] as Dictionary<string, object> : null;
                if (inner == null) return "";
                if (inner.ContainsKey("exceptionDetails")) throw new Exception("引擎页面脚本异常");
                object value;
                return inner.TryGetValue("value", out value) && value != null ? Convert.ToString(value) : "";
            }
            throw new TimeoutException("等待引擎响应超时");
        }

        private static string ReceiveText(ClientWebSocket ws, int timeoutMs)
        {
            var buffer = new byte[256 * 1024];
            var sb = new StringBuilder();
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                int remain = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remain <= 0) return null;
                var cts = new CancellationTokenSource(remain);
                WebSocketReceiveResult r;
                try
                {
                    r = ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).Result;
                }
                catch
                {
                    return null;
                }
                if (r.MessageType == WebSocketMessageType.Close) return null;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                if (r.EndOfMessage) return sb.ToString();
            }
        }

        // ── 去锁（官方命令行）───────────────────────────────────────────────

        public static UnlockOutcome Unlock(string exePath, string vrcaPath, string outputPath)
        {
            var outcome = new UnlockOutcome();
            outcome.OutputPath = outputPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                outcome.Error = "找不到 " + FileName;
                return outcome;
            }
            string receiptDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(receiptDir)) receiptDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            receiptDir = Path.Combine(receiptDir, "Mianchuan.VrcHotUpload", "unlock-receipts");
            try { Directory.CreateDirectory(receiptDir); } catch { }
            string receiptPath = Path.Combine(receiptDir, "unlock-" + Guid.NewGuid().ToString("N") + ".json");
            Process process = null;
            try
            {
                var info = new ProcessStartInfo();
                info.FileName = exePath;
                info.Arguments = "--self-test " + Quote(vrcaPath) + " --unlock-test " + Quote(vrcaPath) + " " + Quote(outputPath) + " --out " + Quote(receiptPath);
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.WindowStyle = ProcessWindowStyle.Hidden;
                info.WorkingDirectory = Path.GetDirectoryName(exePath);
                process = Process.Start(info);
                if (process == null) throw new Exception("无法启动 " + FileName);
                if (!process.WaitForExit(180000))
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException("引擎去锁超时（超过 180 秒）");
                }
                if (!File.Exists(receiptPath)) throw new Exception("引擎没有写出去锁回执（exit=" + process.ExitCode + "）");

                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 16 * 1024 * 1024;
                var root = serializer.DeserializeObject(File.ReadAllText(receiptPath, Encoding.UTF8)) as Dictionary<string, object>;
                var verification = root != null && root.ContainsKey("unlock_verification") ? root["unlock_verification"] as Dictionary<string, object> : null;
                if (verification == null) throw new Exception("引擎回执格式无法识别");
                string status = ToStr(verification, "status");
                if (status != "ok")
                {
                    outcome.Error = ToStr(verification, "error");
                    if (outcome.Error.Length == 0) outcome.Error = "引擎未能解除该文件的锁";
                    return outcome;
                }
                outcome.Ok = true;
                outcome.ElapsedMs = ToLong(verification, "elapsed_ms");
                outcome.PatchCount = ToInt(verification, "patch_count");
                outcome.PatchedBytes = ToLong(verification, "total_patched_bytes");
                outcome.ReparsedObjects = ToInt(verification, "reparsed_object_count");
                outcome.Frame0Verified = verification.ContainsKey("frame0_verified_unlocked") && verification["frame0_verified_unlocked"] is bool && (bool)verification["frame0_verified_unlocked"];
                outcome.OutputSha256 = ToStr(verification, "output_sha256");
                var actions = verification.ContainsKey("actions") ? verification["actions"] as object[] : null;
                if (actions != null)
                {
                    foreach (var raw in actions)
                    {
                        var a = raw as Dictionary<string, object>;
                        if (a == null) continue;
                        outcome.Actions.Add(ToStr(a, "target_kind") + " · " + ToStr(a, "target_name") + " — " + ToStr(a, "detail"));
                    }
                }
            }
            catch (Exception ex)
            {
                outcome.Ok = false;
                outcome.Error = Describe(ex);
            }
            finally
            {
                try { if (process != null) process.Dispose(); } catch { }
                try { if (File.Exists(receiptPath)) File.Delete(receiptPath); } catch { }
            }
            return outcome;
        }

        // ── 小工具 ──────────────────────────────────────────────────────────

        private static string Describe(Exception ex)
        {
            if (ex is AggregateException && ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }

        private static string Quote(string value)
        {
            return "\"" + (value ?? "").Replace("\"", "\\\"") + "\"";
        }

        private static string JsonQuote(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in value ?? "")
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append("\"");
            return sb.ToString();
        }

        private static string ToStr(Dictionary<string, object> map, string key)
        {
            object value;
            if (map == null || !map.TryGetValue(key, out value) || value == null) return "";
            return Convert.ToString(value);
        }

        private static int ToInt(Dictionary<string, object> map, string key)
        {
            object value;
            if (map == null || !map.TryGetValue(key, out value) || value == null) return 0;
            try
            {
                if (value is bool) return (bool)value ? 1 : 0;
                return Convert.ToInt32(value);
            }
            catch { return 0; }
        }

        private static long ToLong(Dictionary<string, object> map, string key)
        {
            object value;
            if (map == null || !map.TryGetValue(key, out value) || value == null) return 0;
            try { return Convert.ToInt64(value); }
            catch { return 0; }
        }

        private static bool TryToDouble(object value, out double result)
        {
            result = 0;
            if (value == null) return false;
            try { result = Convert.ToDouble(value); return true; }
            catch { return false; }
        }
    }
}
