using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 與 WebSocket 共用同一個 HttpListener（localhost:{port}）的「控制面」HTTP 端點，給
    /// scripts/revit-control.ps1 與 scripts/revit-dev-cycle.ps1 用。它不是 MCP 工具、不執行建模命令，
    /// 但 prepare-restart 會存檔所有文件並關閉 Revit。只提供：
    ///   GET  /control/status          服務與連線鎖狀態（不需要 Revit API）
    ///   POST /control/release         釋放目前握著獨占鎖的連線（等同 ribbon「切換/釋放連線」）
    ///   POST /control/prepare-restart 存檔所有文件、寫 restart-session.json、排程關閉 Revit
    ///
    /// 存在理由：MCP 被 409 擋住或 node 掛掉時，agent 無法透過 MCP 自救；控制面不走獨占鎖。
    ///
    /// 安全：
    ///   • 帶 Origin header 一律 403（與 issue #125 的 WebSocket 閘門同一規則，擋瀏覽器）。
    ///   • 必須帶 X-RevitMCP-Control-Token，值等於服務啟動時寫到 %APPDATA%\RevitMCP\control.token 的
    ///     隨機值。自訂 header 會讓瀏覽器先送 preflight，而這裡不回 CORS，瀏覽器頁面無法呼叫。
    /// </summary>
    public static class ControlEndpoint
    {
        public const string PathPrefix = "/control/";
        public const string TokenHeader = "X-RevitMCP-Control-Token";

        private static string _token;

        public static string TokenPath => Path.Combine(DevCycleService.Dir, "control.token");

        public static bool IsControlRequest(HttpListenerRequest request)
        {
            string path = request.Url?.AbsolutePath ?? "";
            return path.StartsWith(PathPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>服務每次啟動都換一組 token。</summary>
        public static void RotateToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(64);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            _token = sb.ToString();
            File.WriteAllText(TokenPath, _token, new UTF8Encoding(false));
        }

        public static async Task HandleAsync(HttpListenerContext context, SocketService service)
        {
            var req = context.Request;
            int status = 200;
            JObject body;

            try
            {
                if (!string.IsNullOrEmpty(req.Headers["Origin"]))
                {
                    status = 403;
                    body = Error("控制端點不接受瀏覽器來源的請求。");
                }
                else if (_token == null || !FixedTimeEquals(req.Headers[TokenHeader], _token))
                {
                    status = 401;
                    body = Error($"缺少或錯誤的 {TokenHeader}（值在 {TokenPath}）。");
                }
                else
                {
                    string action = req.Url.AbsolutePath.Substring(PathPrefix.Length).Trim('/').ToLowerInvariant();
                    switch (action)
                    {
                        case "status":
                            body = Status(service);
                            break;

                        case "release":
                            if (!IsPost(req, out status, out body)) break;
                            var (released, prev) = service.SwitchConnection();
                            body = new JObject
                            {
                                ["ok"] = true,
                                ["released"] = released,
                                ["previous"] = prev,
                                ["message"] = released ? "已釋放連線，下一個重新連線的客戶端將取得鎖。" : "目前沒有連線可釋放。"
                            };
                            Logger.Info("[Control] release 由控制端點觸發，released=" + released);
                            break;

                        case "prepare-restart":
                            if (!IsPost(req, out status, out body)) break;
                            bool exit = QueryBool(req, "exit", true);
                            bool force = QueryBool(req, "force", false);
                            int timeoutSec = QueryInt(req, "timeoutSec", 300);
                            (status, body) = await PrepareRestartAsync(exit, force, timeoutSec).ConfigureAwait(false);
                            break;

                        default:
                            status = 404;
                            body = Error("未知的控制動作：" + action + "（可用：status、release、prepare-restart）");
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("[Control] 處理控制請求失敗", ex);
                status = 500;
                body = Error(ex.Message);
            }

            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(body.ToString(Formatting.None));
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                Logger.Debug("[Control] 回應寫出失敗: " + ex.Message);
            }
        }

        private static JObject Status(SocketService service)
        {
            var (locked, clientName, remote, sinceUtc) = service.GetStatusSnapshot();
            return new JObject
            {
                ["ok"] = true,
                ["pid"] = Process.GetCurrentProcess().Id,
                ["revitVersion"] = DevCycleService.RevitVersion,
                ["serviceRunning"] = service.IsRunning,
                ["locked"] = locked,
                ["client"] = clientName,
                ["remote"] = remote,
                ["sinceUtc"] = sinceUtc,
                ["exitScheduled"] = DevCycleService.ExitRequested
            };
        }

        private static async Task<(int, JObject)> PrepareRestartAsync(bool exit, bool force, int timeoutSec)
        {
            // 0 = 排隊中、1 = 已開始執行、2 = 已逾時取消。
            // 逾時後動作仍留在 ExternalEvent 佇列裡；沒有這個旗標，對話框關掉後它會在沒人監看時存檔並關閉 Revit。
            int state = 0;
            var tcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            ExternalEventManager.Instance.ExecuteCommand(uiApp =>
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
                {
                    Logger.Info("[Control] prepare-restart 已逾時取消，排隊中的動作不執行。");
                    return;
                }
                try { tcs.TrySetResult(DevCycleService.PrepareRestart(uiApp, exit, force)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            int waitSec = Math.Min(600, Math.Max(5, timeoutSec));
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(waitSec))).ConfigureAwait(false);
            if (finished != tcs.Task)
            {
                if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                {
                    return (504, Error("Revit 未在時限內開始處理存檔請求（可能有對話框開著或正在執行指令）；請求已取消，不會稍後才執行。" +
                                       "請用 scripts/revit-dialog.ps1 -List 檢查對話框。"));
                }
                // 已經開始存檔（大檔可能很久）：等它做完，不能半途回報失敗。
                await tcs.Task.ConfigureAwait(false);
            }
            if (tcs.Task.IsFaulted)
            {
                return (500, Error(tcs.Task.Exception?.GetBaseException().Message));
            }
            var result = tcs.Task.Result;
            return (result.Value<bool>("ok") || result.Value<bool>("exitScheduled") ? 200 : 409, result);
        }

        private static bool IsPost(HttpListenerRequest req, out int status, out JObject body)
        {
            if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                status = 200;
                body = null;
                return true;
            }
            status = 405;
            body = Error("此動作只接受 POST。");
            return false;
        }

        private static bool QueryBool(HttpListenerRequest req, string name, bool fallback)
        {
            string v = req.QueryString[name];
            return bool.TryParse(v, out bool b) ? b : fallback;
        }

        private static int QueryInt(HttpListenerRequest req, string name, int fallback)
        {
            string v = req.QueryString[name];
            return int.TryParse(v, out int i) ? i : fallback;
        }

        private static JObject Error(string message) => new JObject { ["ok"] = false, ["error"] = message };

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
