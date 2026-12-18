using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 開發循環（save → close → deploy → reopen → reconnect）的 Revit 端。
    ///
    /// 三件事：
    ///   1. <see cref="PrepareRestart"/>：存下所有開啟中的文件（協作 local 檔只存本機、不與中央同步），
    ///      寫出 restart-session.json，然後在下一次 Idling 發出 ExitRevit。
    ///   2. 下一次啟動時，若 restart-session.json 新鮮且未消費，第一次 Idling 先靜默啟動 MCP 服務，
    ///      再依序重新開啟那些文件（原本作用中的最後開，維持作用中），並寫 restart-result.json。
    ///   3. DialogBoxShowing 一律記到 dialog-log.jsonl；dialog-rules.json 可替特定 DialogId 自動作答。
    ///
    /// 由 <see cref="ControlEndpoint"/>（腳本 scripts/revit-control.ps1）驅動，不經 MCP 工具，
    /// 所以 MCP 連不上（409、node 掛掉）時也能用。
    /// </summary>
    public static class DevCycleService
    {
        /// <summary>manifest 超過這個時間就不自動還原，避免很久以後一般開啟 Revit 時被意外開檔。</summary>
        private static readonly TimeSpan ManifestMaxAge = TimeSpan.FromHours(2);

        /// <summary>收到 exit 要求後再等這麼久才 PostCommand(ExitRevit)，讓 HTTP 回應先送出去。</summary>
        private static readonly TimeSpan ExitDelay = TimeSpan.FromMilliseconds(1500);

        private static readonly object _fileLock = new object();

        private static string _revitVersion;
        private static RestartManifest _pendingManifest;
        private static bool _restorePending;
        private static DateTime? _exitAtUtc;
        private static DateTime? _exitPostedUtc;
        private static bool _devCycleActive;

        /// <summary>
        /// ExitRevit 發出後 Revit 仍閒置、且期間沒有跳出任何對話框：PostCommand 沒被執行（2026-12-19 實機
        /// Revit 2024 遇過），隔這麼久重新發出，最多 <see cref="ExitMaxPosts"/> 次。
        /// 注意：對話框開著時 Revit 不會觸發 Idling（實機確認），所以「閒置」代表沒有對話框擋著。
        /// </summary>
        private static readonly TimeSpan ExitRepostAfter = TimeSpan.FromSeconds(8);
        private const int ExitMaxPosts = 3;

        /// <summary>發出 ExitRevit 後有對話框出現過、之後 Revit 又閒置這麼久：使用者在對話框按了取消。</summary>
        private static readonly TimeSpan ExitCancelAfterDialog = TimeSpan.FromSeconds(5);

        private static int _exitPosts;
        private static bool _exitStalled;
        private static DateTime? _lastDialogUtc;

        private const long DialogLogMaxBytes = 1024 * 1024;

        public static string Dir
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RevitMCP");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string ManifestPath => Path.Combine(Dir, "restart-session.json");
        public static string ResultPath => Path.Combine(Dir, "restart-result.json");
        public static string DialogLogPath => Path.Combine(Dir, "dialog-log.jsonl");
        public static string DialogRulesPath => Path.Combine(Dir, "dialog-rules.json");

        public static string RevitVersion => _revitVersion;

        /// <summary>本次啟動是否正在還原上一輪 dev-cycle 的文件（啟動對話框要跳過）。</summary>
        public static bool IsRestoringSession => _pendingManifest != null;

        public static bool ExitRequested => _exitAtUtc.HasValue;

        public static void Initialize(UIControlledApplication app)
        {
            _revitVersion = app.ControlledApplication.VersionNumber;
            app.DialogBoxShowing += OnDialogBoxShowing;
            app.Idling += OnIdling;
            app.ControlledApplication.DocumentChanged += OnDocumentChanged;

            try
            {
                _pendingManifest = TryLoadPendingManifest();
                _restorePending = _pendingManifest != null;
                if (_restorePending)
                {
                    _devCycleActive = true;
                    Logger.Info($"[DevCycle] 偵測到待還原的 restart-session.json（{_pendingManifest.Documents.Count} 份文件），將於第一次 Idling 還原。");
                    WriteResult(new JObject { ["phase"] = "starting", ["pid"] = Process.GetCurrentProcess().Id });
                }
            }
            catch (Exception ex)
            {
                Logger.Error("[DevCycle] 讀取 restart-session.json 失敗，封存為 corrupt", ex);
                _pendingManifest = null;
                _restorePending = false;
                ArchiveManifest("corrupt");
            }
        }

        public static void Shutdown(UIControlledApplication app)
        {
            try
            {
                app.DialogBoxShowing -= OnDialogBoxShowing;
                app.Idling -= OnIdling;
                app.ControlledApplication.DocumentChanged -= OnDocumentChanged;
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // 1. 存檔與關閉
        // ------------------------------------------------------------------

        /// <summary>
        /// 必須在 Revit API context 執行（ExternalEvent）。
        /// 任何一份文件無法安全存檔時，預設整批不關閉 Revit（force=true 才略過問題文件照樣關閉）。
        /// </summary>
        public static JObject PrepareRestart(UIApplication uiApp, bool exit, bool force)
        {
            var app = uiApp.Application;
            Document active = uiApp.ActiveUIDocument?.Document;
            string activeViewUid = null;
            try { activeViewUid = uiApp.ActiveUIDocument?.ActiveView?.UniqueId; } catch { }

            var manifest = new RestartManifest
            {
                CreatedUtc = DateTime.UtcNow,
                RevitVersion = app.VersionNumber,
                RevitExePath = Process.GetCurrentProcess().MainModule?.FileName,
                RevitPid = Process.GetCurrentProcess().Id
            };

            var problems = new List<string>();
            var blocking = new List<string>();
            var saved = new List<string>();
            var backgroundDocs = new List<string>();

            foreach (Document doc in app.Documents)
            {
                if (doc.IsLinked) continue;

                // 其他工具在背景開的文件（沒有任何 UI 視窗）：不存、不列入重開。
                // 有修改的話 Revit 關閉時會丟掉，所以視為阻擋。
                if (!HasOpenUiViews(doc))
                {
                    backgroundDocs.Add(doc.Title);
                    if (doc.IsModified)
                        blocking.Add($"「{doc.Title}」是背景開啟的文件且有未存修改，dev-cycle 不代為處理。");
                    continue;
                }

                var entry = new RestartDocument
                {
                    Title = doc.Title,
                    PathName = doc.PathName,
                    IsFamily = doc.IsFamilyDocument,
                    IsWorkshared = doc.IsWorkshared,
                    // Document 是原生物件的 managed wrapper，不保證同一實例，用 Equals 比較。
                    IsActive = active != null && doc.Equals(active),
                    WasModified = doc.IsModified
                };
                if (entry.IsActive) entry.ActiveViewUniqueId = activeViewUid;

                bool isCloud = false;
                try { isCloud = doc.IsModelInCloud; } catch { }

                if (doc.IsWorkshared && !isCloud)
                {
                    try
                    {
                        ModelPath central = doc.GetWorksharingCentralModelPath();
                        entry.CentralPath = central == null ? null : ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
                    }
                    catch { }
                    entry.IsLocal = !string.IsNullOrEmpty(entry.CentralPath)
                        && !string.Equals(SafeFullPath(entry.CentralPath), SafeFullPath(doc.PathName), StringComparison.OrdinalIgnoreCase);
                }

                string problem = null;
                if (string.IsNullOrEmpty(doc.PathName))
                    problem = $"「{doc.Title}」從未存檔（沒有檔案路徑），無法自動存檔與重新開啟。";
                else if (isCloud)
                    problem = $"「{doc.Title}」是雲端模型，dev-cycle 不支援自動存檔與重新開啟。";
                else if (doc.IsWorkshared && !entry.IsLocal && doc.IsModified)
                    problem = $"「{doc.Title}」是直接開啟的中央檔且有修改；存檔等同寫回中央檔，dev-cycle 不代為儲存。請改用 local 檔作業。";
                else if (doc.IsReadOnly && doc.IsModified)
                    problem = $"「{doc.Title}」為唯讀且有修改，無法存檔。";
                else if (doc.IsModifiable)
                    problem = $"「{doc.Title}」有尚未結束的交易（可能正在編輯模式中），無法存檔。";

                if (problem != null)
                {
                    entry.Problem = problem;
                    problems.Add(problem);
                    // 有未存修改的問題文件一律阻擋，force 也不能讓它被丟掉。
                    if (doc.IsModified) blocking.Add(problem);
                }

                manifest.Documents.Add(entry);
            }

            if (blocking.Count > 0 || (problems.Count > 0 && !force))
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["exitScheduled"] = false,
                    ["error"] = blocking.Count > 0
                        ? "有文件含未存修改但無法安全存檔，已中止（未存檔、未關閉 Revit）。force 不會放棄未存修改，請先手動處理這些文件。"
                        : "有文件無法自動重新開啟，已中止（未存檔、未關閉 Revit）。這些文件沒有未存修改；確認重開後不需要它們時可加 force。",
                    ["problems"] = new JArray(problems.Union(blocking))
                };
            }

            bool saveFailed = false;
            foreach (Document doc in app.Documents)
            {
                if (doc.IsLinked) continue;
                var entry = manifest.Documents.FirstOrDefault(d => d.Title == doc.Title && d.PathName == doc.PathName);
                if (entry == null || entry.Problem != null) continue;
                if (!doc.IsModified) continue;

                try
                {
                    // 協作 local 檔：Document.Save() 只存本機，不會與中央檔同步（SWC 是另一支 API）。
                    doc.Save();
                    entry.Saved = true;
                    saved.Add(doc.Title);
                }
                catch (Exception ex)
                {
                    entry.Problem = $"「{doc.Title}」存檔失敗：{ex.Message}";
                    problems.Add(entry.Problem);
                    saveFailed = true;
                }
            }

            // 有問題的文件（force 模式下，且都沒有未存修改）不列入重新開啟。
            manifest.Documents = manifest.Documents.Where(d => d.Problem == null).ToList();
            manifest.AllSaved = !saveFailed;
            manifest.Skipped = problems;

            // manifest 只在真的要關閉 Revit 時才寫，否則之後一般啟動 Revit 會被意外開檔、啟動服務。
            bool scheduleExit = exit && !saveFailed;
            TryDelete(ResultPath);
            if (scheduleExit)
            {
                WriteJson(ManifestPath, JObject.FromObject(manifest));
                _devCycleActive = true;
                _exitAtUtc = DateTime.UtcNow + ExitDelay;
                Logger.Info($"[DevCycle] 已存檔 {saved.Count} 份文件並寫入 restart-session.json，{ExitDelay.TotalSeconds:0.#} 秒後關閉 Revit。");
            }

            return new JObject
            {
                ["ok"] = !saveFailed,
                ["error"] = saveFailed ? "有文件存檔失敗，未關閉 Revit。" : null,
                ["backgroundDocuments"] = new JArray(backgroundDocs),
                ["exitScheduled"] = scheduleExit,
                ["saved"] = new JArray(saved),
                ["problems"] = new JArray(problems),
                ["manifestPath"] = ManifestPath,
                ["manifest"] = JObject.FromObject(manifest)
            };
        }

        // ------------------------------------------------------------------
        // 2. 啟動後還原
        // ------------------------------------------------------------------

        private static RestartManifest TryLoadPendingManifest()
        {
            string path = ManifestPath;
            if (!File.Exists(path)) return null;

            var manifest = JsonConvert.DeserializeObject<RestartManifest>(File.ReadAllText(path, Encoding.UTF8));
            if (manifest == null) return null;

            if (DateTime.UtcNow - manifest.CreatedUtc > ManifestMaxAge)
            {
                Logger.Info("[DevCycle] restart-session.json 已過期，略過還原並封存。");
                ArchiveManifest("expired");
                return null;
            }
            if (!string.IsNullOrEmpty(manifest.RevitVersion) && manifest.RevitVersion != _revitVersion)
            {
                // 別的 Revit 版本的 manifest：留給那個版本，不消費。
                Logger.Info($"[DevCycle] restart-session.json 屬於 Revit {manifest.RevitVersion}，本次為 {_revitVersion}，略過。");
                return null;
            }
            return manifest;
        }

        private static void RestoreSession(UIApplication uiApp)
        {
            var manifest = _pendingManifest;
            _pendingManifest = null;
            if (manifest == null) return;
            try
            {
                RestoreSessionCore(uiApp, manifest);
            }
            finally
            {
                _devCycleActive = false;
            }
        }

        private static void RestoreSessionCore(UIApplication uiApp, RestartManifest manifest)
        {

            ArchiveManifest("consumed");
            WriteResult(new JObject { ["phase"] = "starting-service", ["pid"] = Process.GetCurrentProcess().Id });

            Application.SetUiApp(uiApp);
            bool serviceStarted = Application.EnsureMcpServiceStartedSilent();

            var opened = new JArray();
            var failed = new JArray();

            // 原本作用中的最後開，開完它就是作用中文件。
            var ordered = manifest.Documents.Where(d => !d.IsActive).Concat(manifest.Documents.Where(d => d.IsActive)).ToList();
            foreach (var entry in ordered)
            {
                WriteResult(new JObject
                {
                    ["phase"] = "opening",
                    ["current"] = entry.PathName,
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["serviceStarted"] = serviceStarted
                });

                try
                {
                    if (!File.Exists(entry.PathName))
                        throw new FileNotFoundException("找不到檔案", entry.PathName);

                    // 協作 local 檔直接開 local 路徑（不分離、不另建 local），就是接著上次的 local 繼續作業。
                    ModelPath mp = ModelPathUtils.ConvertUserVisiblePathToModelPath(entry.PathName);
                    var opts = new OpenOptions();
                    UIDocument uidoc = uiApp.OpenAndActivateDocument(mp, opts, false);

                    bool viewRestored = false;
                    if (uidoc != null && entry.IsActive && !string.IsNullOrEmpty(entry.ActiveViewUniqueId))
                    {
                        try
                        {
                            if (uidoc.Document.GetElement(entry.ActiveViewUniqueId) is View v && !v.IsTemplate)
                            {
                                uidoc.ActiveView = v;
                                viewRestored = true;
                            }
                        }
                        catch (Exception vex)
                        {
                            Logger.Info($"[DevCycle] 還原作用視圖失敗（不影響開檔）：{vex.Message}");
                        }
                    }

                    opened.Add(new JObject
                    {
                        ["title"] = uidoc?.Document?.Title,
                        ["path"] = entry.PathName,
                        ["isLocal"] = entry.IsLocal,
                        ["activeViewRestored"] = viewRestored
                    });
                }
                catch (Exception ex)
                {
                    Logger.Error($"[DevCycle] 重新開啟失敗：{entry.PathName}", ex);
                    failed.Add(new JObject { ["path"] = entry.PathName, ["error"] = ex.Message });
                }
            }

            _devCycleActive = false;
            WriteResult(new JObject
            {
                ["phase"] = "done",
                ["pid"] = Process.GetCurrentProcess().Id,
                ["serviceStarted"] = serviceStarted,
                ["port"] = RevitMCP.Configuration.ConfigManager.Instance.Settings.Port,
                ["opened"] = opened,
                ["failed"] = failed,
                ["finishedUtc"] = DateTime.UtcNow
            });
            Logger.Info($"[DevCycle] 還原完成：開啟 {opened.Count} 份、失敗 {failed.Count} 份，MCP 服務 {(serviceStarted ? "已啟動" : "啟動失敗")}。");
        }

        private static void OnIdling(object sender, IdlingEventArgs e)
        {
            try
            {
                var uiApp = sender as UIApplication;
                if (uiApp == null) return;

                if (_restorePending)
                {
                    _restorePending = false;
                    // 開檔走 ExternalEvent，不在 Idling 裡直接 OpenAndActivateDocument。
                    ExternalEventManager.Instance.ExecuteCommand(RestoreSession);
                }

                if (_exitAtUtc.HasValue)
                {
                    if (DateTime.UtcNow >= _exitAtUtc.Value)
                    {
                        _exitAtUtc = null;

                        // 存檔到現在之間（ExitDelay 空窗）可能又有人改了模型：任何一份文件有未存修改就取消關閉，
                        // 絕不讓 Revit 在關閉時跳出「是否儲存」而被自動化按掉。
                        var dirty = uiApp.Application.Documents.Cast<Document>()
                            .Where(d => !d.IsLinked && d.IsModified)
                            .Select(d => d.Title)
                            .ToList();
                        if (dirty.Count > 0)
                        {
                            CancelExit("存檔後又有修改，已取消關閉 Revit：" + string.Join("、", dirty));
                            return;
                        }

                        WriteResult(new JObject
                        {
                            ["phase"] = "exiting",
                            ["allClean"] = true,
                            ["pid"] = Process.GetCurrentProcess().Id,
                            ["utc"] = DateTime.UtcNow
                        });
                        _exitPosts = 0;
                        _exitStalled = false;
                        _lastDialogUtc = null;
                        Logger.Info("[DevCycle] 所有文件皆無未存修改，發出 ExitRevit。");
                        PostExit(uiApp);
                    }
                    else
                    {
                        e.SetRaiseWithoutDelay();
                    }
                }
                else if (_exitPostedUtc.HasValue && !_exitStalled)
                {
                    var now = DateTime.UtcNow;
                    if (_lastDialogUtc.HasValue && _lastDialogUtc.Value >= _exitPostedUtc.Value)
                    {
                        // 關閉流程跳過對話框，之後 Revit 又回到閒置：有人在對話框按了取消。
                        if (now - _lastDialogUtc.Value > ExitCancelAfterDialog)
                            CancelExit("關閉流程中的對話框被取消，Revit 未關閉。");
                    }
                    else if (now - _exitPostedUtc.Value > ExitRepostAfter)
                    {
                        if (_exitPosts < ExitMaxPosts)
                        {
                            Logger.Info($"[DevCycle] ExitRevit 未被執行（Revit 仍閒置、沒有對話框），重新發出（第 {_exitPosts + 1} 次）。");
                            PostExit(uiApp);
                        }
                        else
                        {
                            // 文件仍是乾淨的（有修改會觸發 DocumentChanged 取消），交給腳本關閉主視窗。
                            _exitStalled = true;   // _exitPostedUtc 保留：DocumentChanged 守衛持續有效
                            WriteResult(new JObject
                            {
                                ["phase"] = "exit-stalled",
                                ["allClean"] = true,
                                ["pid"] = Process.GetCurrentProcess().Id,
                                ["utc"] = now
                            });
                            Logger.Info("[DevCycle] ExitRevit 發出多次仍未執行，回報 exit-stalled。");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("[DevCycle] Idling 處理失敗", ex);
            }
        }

        // ------------------------------------------------------------------
        // 3. 對話框記錄與規則
        // ------------------------------------------------------------------

        private static void OnDialogBoxShowing(object sender, DialogBoxShowingEventArgs e)
        {
            try
            {
                _lastDialogUtc = DateTime.UtcNow;
                string message = null;
                string kind = "dialog";
                if (e is TaskDialogShowingEventArgs td) { message = td.Message; kind = "taskdialog"; }
                else if (e is MessageBoxShowingEventArgs mb) { message = mb.Message; kind = "messagebox"; }

                int? applied = null;
                var rule = FindRule(e.DialogId);
                if (rule != null && (rule.When == "always" || _devCycleActive))
                {
                    e.OverrideResult(rule.Result);
                    applied = rule.Result;
                }

                var line = new JObject
                {
                    ["utc"] = DateTime.UtcNow,
                    ["kind"] = kind,
                    ["dialogId"] = e.DialogId,
                    ["message"] = message,
                    ["devCycle"] = _devCycleActive,
                    ["overrideResult"] = applied
                };
                lock (_fileLock)
                {
                    var info = new FileInfo(DialogLogPath);
                    if (info.Exists && info.Length > DialogLogMaxBytes)
                    {
                        string old = DialogLogPath + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(DialogLogPath, old);
                    }
                    File.AppendAllText(DialogLogPath, line.ToString(Formatting.None) + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("[DevCycle] DialogBoxShowing 記錄失敗: " + ex.Message);
            }
        }

        private class DialogRule
        {
            public string DialogId { get; set; }
            public int Result { get; set; }
            /// <summary>"devcycle"（預設，只在存檔關閉／還原期間套用）或 "always"。</summary>
            public string When { get; set; } = "devcycle";
        }

        private static DialogRule FindRule(string dialogId)
        {
            if (string.IsNullOrEmpty(dialogId)) return null;
            string path = DialogRulesPath;
            if (!File.Exists(path)) return null;
            var rules = JsonConvert.DeserializeObject<List<DialogRule>>(File.ReadAllText(path, Encoding.UTF8));
            return rules?.FirstOrDefault(r => string.Equals(r.DialogId, dialogId, StringComparison.Ordinal));
        }

        // ------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------

        private static void PostExit(UIApplication uiApp)
        {
            var id = RevitCommandId.LookupPostableCommandId(PostableCommand.ExitRevit);
            bool can = true;
            try { can = uiApp.CanPostCommand(id); } catch { }
            if (!can) Logger.Info("[DevCycle] CanPostCommand(ExitRevit) = false，仍嘗試發出。");
            _exitPosts++;
            _exitPostedUtc = DateTime.UtcNow;
            uiApp.PostCommand(id);
        }

        private static void OnDocumentChanged(object sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs e)
        {
            // 已確認乾淨、等待關閉的期間有人改了模型：取消關閉，腳本也就不會強制結束程序。
            if (_exitPostedUtc.HasValue)
            {
                try { CancelExit("關閉期間模型被修改（" + e.GetDocument()?.Title + "），已取消關閉。"); }
                catch { }
            }
        }

        private static void CancelExit(string reason)
        {
            _exitAtUtc = null;
            _exitPostedUtc = null;
            _exitStalled = false;
            _devCycleActive = false;
            ArchiveManifest("cancelled");
            WriteResult(new JObject
            {
                ["phase"] = "exit-cancelled",
                ["reason"] = reason,
                ["pid"] = Process.GetCurrentProcess().Id,
                ["utc"] = DateTime.UtcNow
            });
            Logger.Info("[DevCycle] " + reason);
        }

        private static bool HasOpenUiViews(Document doc)
        {
            try
            {
                return new UIDocument(doc).GetOpenUIViews().Count > 0;
            }
            catch
            {
                // 判斷不了就當作一般有 UI 的文件處理（照常存檔、列入重開）。
                return true;
            }
        }

        private static string SafeFullPath(string p)
        {
            try { return Path.GetFullPath(p); } catch { return p; }
        }

        private static void WriteResult(JObject result) => WriteJson(ResultPath, result);

        private static void WriteJson(string path, JToken token)
        {
            lock (_fileLock)
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, token.ToString(Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
        }

        private static void ArchiveManifest(string suffix)
        {
            try
            {
                string path = ManifestPath;
                if (!File.Exists(path)) return;
                string archived = Path.Combine(Dir, $"restart-session.{suffix}.json");
                lock (_fileLock)
                {
                    if (File.Exists(archived)) File.Delete(archived);
                    File.Move(path, archived);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("[DevCycle] 封存 restart-session.json 失敗", ex);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    public class RestartManifest
    {
        public DateTime CreatedUtc { get; set; }
        public string RevitVersion { get; set; }
        public string RevitExePath { get; set; }
        public int RevitPid { get; set; }
        public bool AllSaved { get; set; }
        public List<string> Skipped { get; set; } = new List<string>();
        public List<RestartDocument> Documents { get; set; } = new List<RestartDocument>();
    }

    public class RestartDocument
    {
        public string Title { get; set; }
        public string PathName { get; set; }
        public bool IsFamily { get; set; }
        public bool IsWorkshared { get; set; }
        public bool IsLocal { get; set; }
        public string CentralPath { get; set; }
        public bool IsActive { get; set; }
        public string ActiveViewUniqueId { get; set; }
        public bool WasModified { get; set; }
        public bool Saved { get; set; }
        public string Problem { get; set; }
    }
}
