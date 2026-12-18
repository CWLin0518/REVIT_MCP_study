using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// One suppressed Revit warning (merged by transaction name + message text).
    /// Serialized into the command result as an entry of "SuppressedWarnings".
    /// </summary>
    internal sealed class SuppressedWarningEntry
    {
        public string Transaction { get; set; } = "";
        public string Message { get; set; } = "";
        public List<long> ElementIds { get; set; } = new List<long>();
        /// <summary>How many times this exact (transaction, message) pair was suppressed.</summary>
        public int Count { get; set; }
    }

    /// <summary>
    /// Per-command collector for Revit warnings that a failures preprocessor deleted
    /// (<see cref="SilentFailuresPreprocessor"/>, <see cref="WarningSwallower"/>), so that
    /// they are reported back to the MCP caller instead of being silently lost.
    ///
    /// Lifecycle: <see cref="CommandExecutor.ExecuteCommand"/> calls <see cref="Begin"/> before
    /// dispatching a command and <see cref="Drain"/> after it, then attaches the result with
    /// <see cref="AttachTo"/>.
    ///
    /// Why a single static collector is sufficient: every Revit API call (and therefore every
    /// failures-preprocessor callback) runs on the one Revit UI thread, and ExternalEventManager
    /// executes one MCP command at a time, so commands never interleave. A lock is still taken so
    /// that an accidental call from another thread cannot corrupt the list; it is uncontended in
    /// practice. Records made outside a Begin/Drain window (e.g. a transaction started from a
    /// ribbon button) are not collected; they are still written to the Logger.
    /// </summary>
    internal static class SuppressedWarningLog
    {
        /// <summary>Property name added to an object command result.</summary>
        internal const string FieldName = "SuppressedWarnings";

        private const int MaxEntries = 100;
        private const int MaxElementIdsPerEntry = 100;

        private static readonly object _lock = new object();
        private static readonly List<SuppressedWarningEntry> _entries = new List<SuppressedWarningEntry>();
        private static bool _active;
        private static int _droppedEntries;

        /// <summary>Start collecting for a new command (clears anything left over).</summary>
        internal static void Begin()
        {
            lock (_lock)
            {
                _entries.Clear();
                _droppedEntries = 0;
                _active = true;
            }
        }

        /// <summary>Stop collecting and return what was recorded since <see cref="Begin"/>.</summary>
        internal static List<SuppressedWarningEntry> Drain()
        {
            lock (_lock)
            {
                var result = new List<SuppressedWarningEntry>(_entries);
                if (_droppedEntries > 0)
                {
                    result.Add(new SuppressedWarningEntry
                    {
                        Transaction = "",
                        Message = $"(+{_droppedEntries} more distinct warnings omitted; see RevitMCP log)",
                        ElementIds = new List<long>(),
                        Count = _droppedEntries
                    });
                }
                _entries.Clear();
                _droppedEntries = 0;
                _active = false;
                return result;
            }
        }

        /// <summary>
        /// Record a warning that is about to be deleted. Always logs; collects only while a command
        /// is active. Never throws (it runs inside a failures preprocessor).
        /// </summary>
        internal static void Record(FailuresAccessor accessor, FailureMessageAccessor msg, string source)
        {
            string transaction = "";
            string message = "";
            var ids = new List<long>();
            try { transaction = accessor.GetTransactionName() ?? ""; } catch { }
            try { message = msg.GetDescriptionText() ?? ""; } catch { message = "(unreadable Revit warning)"; }
            try
            {
                foreach (ElementId id in msg.GetFailingElementIds())
                    ids.Add((long)id.GetIdValue());
            }
            catch { }

            try
            {
                Logger.Info($"[{source}] Suppressed warning in transaction \"{transaction}\": {message} elementIds=[{string.Join(",", ids)}]");
            }
            catch { }

            lock (_lock)
            {
                if (!_active) return;

                SuppressedWarningEntry? entry = _entries.FirstOrDefault(e => e.Transaction == transaction && e.Message == message);
                if (entry == null)
                {
                    if (_entries.Count >= MaxEntries)
                    {
                        _droppedEntries++;
                        return;
                    }
                    entry = new SuppressedWarningEntry
                    {
                        Transaction = transaction,
                        Message = message,
                        ElementIds = new List<long>(),
                        Count = 0
                    };
                    _entries.Add(entry);
                }
                entry.Count++;
                foreach (long id in ids)
                {
                    if (entry.ElementIds.Count >= MaxElementIdsPerEntry) break;
                    if (!entry.ElementIds.Contains(id)) entry.ElementIds.Add(id);
                }
            }
        }

        /// <summary>
        /// Attach drained warnings to a command result as an additive "SuppressedWarnings" property.
        /// Returns <paramref name="result"/> unchanged when there are no warnings, or when the result
        /// does not serialize to a JSON object (null, string, primitive, array) or already has a
        /// property of that name. Otherwise returns an equivalent JObject with the property appended.
        /// </summary>
        internal static object AttachTo(object result, List<SuppressedWarningEntry> warnings)
        {
            if (warnings == null || warnings.Count == 0) return result;
            if (result is null || result is string || result is ValueType)
            {
                Logger.Info($"[SuppressedWarningLog] {warnings.Count} suppressed warning(s) not attached: command result is not an object");
                return result!; // unchanged (may be null, exactly as the command returned it)
            }

            try
            {
                JToken token = result as JToken ?? JToken.FromObject(result);
                var obj = token as JObject;
                if (obj == null || obj.Property(FieldName) != null)
                {
                    Logger.Info($"[SuppressedWarningLog] {warnings.Count} suppressed warning(s) not attached: result is not a JSON object or already has \"{FieldName}\"");
                    return result;
                }
                obj[FieldName] = JArray.FromObject(warnings);
                return obj;
            }
            catch (Exception ex)
            {
                Logger.Error("[SuppressedWarningLog] Failed to attach suppressed warnings to the result", ex);
                return result;
            }
        }
    }
}
