using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// join_geometry: Join Geometry for explicit element pairs.
    ///
    /// - Input is an explicit list of { elementIdA, elementIdB } pairs; nothing is discovered or guessed.
    /// - dryRun defaults to true: the joins are made, committed and verified, then the whole transaction group is
    ///   rolled back and the rollback is checked.
    /// - Invalid pairs are rejected before any change (bad ids, same element, duplicate pair, missing element,
    ///   element type, linked/other document, grouped element, element owned by another user, bounding boxes that
    ///   do not touch). Any rejected pair stops the whole batch so a partial result is never applied.
    /// - Idempotent: a pair that AreElementsJoined already reports as joined is AlreadyJoined and is not touched.
    /// - A transaction group covers the joins and verification. After commit every pair is re-read with
    ///   AreElementsJoined; any miss or any Revit failure rolls the group back.
    /// </summary>
    public partial class CommandExecutor
    {
        private const int JgMaxPairs = 500;

        private sealed class JgPair
        {
            public int Index;
            public long IdA, IdB;
            public Element A, B;
            public string Status = "Pending";
            public readonly List<string> Reasons = new List<string>();
        }

        private sealed class JgFailurePreprocessor : IFailuresPreprocessor
        {
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> Warnings = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                foreach (FailureMessageAccessor f in failuresAccessor.GetFailureMessages())
                {
                    if (f.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(f.GetDescriptionText());
                        failuresAccessor.DeleteWarning(f);
                    }
                    else Errors.Add(f.GetDescriptionText());
                }
                return Errors.Count > 0 ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        private static bool JgSafeJoined(Document doc, Element a, Element b, out string error)
        {
            error = null;
            try { return JoinGeometryUtils.AreElementsJoined(doc, a, b); }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private static bool JgBoxesTouch(Element a, Element b)
        {
            BoundingBoxXYZ x = a.get_BoundingBox(null), y = b.get_BoundingBox(null);
            if (x == null || y == null) return false;
            const double tol = 1e-3; // ft, ~0.3 mm
            return x.Min.X <= y.Max.X + tol && y.Min.X <= x.Max.X + tol &&
                   x.Min.Y <= y.Max.Y + tol && y.Min.Y <= x.Max.Y + tol &&
                   x.Min.Z <= y.Max.Z + tol && y.Min.Z <= x.Max.Z + tol;
        }

        private static string JgElementReason(Document doc, Element e, string label)
        {
            if (e == null) return $"{label}: element does not exist in the active document.";
            if (e is ElementType) return $"{label}: element is a type, not a model element.";
            if (e.Category == null) return $"{label}: element has no category.";
            if (e.GroupId != ElementId.InvalidElementId) return $"{label}: element is inside a group; ungroup it first.";
            if (e.get_BoundingBox(null) == null) return $"{label}: element has no 3D geometry.";
            if (doc.IsWorkshared)
            {
                try
                {
                    if (WorksharingUtils.GetCheckoutStatus(doc, e.Id) == CheckoutStatus.OwnedByOtherUser)
                        return $"{label}: element is owned by another user.";
                }
                catch { /* ownership unavailable: let Revit decide */ }
            }
            return null;
        }

        private static JObject JgResult(bool success, bool committed, bool dryRun, string outcome, string message,
            List<JgPair> pairs, IEnumerable<string> problems, IEnumerable<string> warnings)
        {
            return new JObject
            {
                ["Success"] = success,
                ["Committed"] = committed,
                ["DryRun"] = dryRun,
                ["Outcome"] = outcome,
                ["Message"] = message,
                ["Summary"] = new JObject
                {
                    ["Requested"] = pairs.Count,
                    ["Joined"] = pairs.Count(p => p.Status == "Joined"),
                    ["WouldJoin"] = pairs.Count(p => p.Status == "WouldJoin"),
                    ["AlreadyJoined"] = pairs.Count(p => p.Status == "AlreadyJoined"),
                    ["Rejected"] = pairs.Count(p => p.Status == "Rejected"),
                    ["Failed"] = pairs.Count(p => p.Status == "Failed"),
                    ["NotApplied"] = pairs.Count(p => p.Status == "NotApplied")
                },
                ["Pairs"] = new JArray(pairs.Select(p => new JObject
                {
                    ["Index"] = p.Index,
                    ["ElementIdA"] = p.IdA,
                    ["ElementIdB"] = p.IdB,
                    ["CategoryA"] = p.A?.Category?.Name,
                    ["CategoryB"] = p.B?.Category?.Name,
                    ["Status"] = p.Status,
                    ["Reasons"] = new JArray(p.Reasons)
                })),
                ["Problems"] = new JArray(problems ?? new string[0]),
                ["Warnings"] = new JArray((warnings ?? new string[0]).Distinct())
            };
        }

        /// <summary>join_geometry. Defaults to a rolled-back dry run.</summary>
        private object JoinGeometry(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            if (doc.IsFamilyDocument)
                throw new InvalidOperationException("join_geometry requires a project document, not a family document. The Revit API (JoinGeometryUtils) refuses family documents; join family forms by hand in the family editor (Modify > Join > Join Geometry).");

            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            JArray raw = parameters["pairs"] as JArray;
            if (raw == null || raw.Count == 0)
                throw new ArgumentException("pairs is required and must be a non-empty array of { elementIdA, elementIdB }.");
            if (raw.Count > JgMaxPairs)
                throw new ArgumentException($"pairs has {raw.Count} entries; the maximum is {JgMaxPairs} per call.");

            // ---------- parse and validate (no model change) ----------
            var pairs = new List<JgPair>();
            var seen = new HashSet<(long, long)>();
            for (int i = 0; i < raw.Count; i++)
            {
                var p = new JgPair { Index = i };
                pairs.Add(p);
                JObject o = raw[i] as JObject;
                long a, b;
                if (o == null || !JgTryId(o["elementIdA"], out a) || !JgTryId(o["elementIdB"], out b))
                {
                    p.Status = "Rejected";
                    p.Reasons.Add("Entry must be an object with positive integer elementIdA and elementIdB.");
                    continue;
                }
                p.IdA = a; p.IdB = b;
                if (a == b)
                {
                    p.Status = "Rejected";
                    p.Reasons.Add("elementIdA and elementIdB are the same element.");
                    continue;
                }
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!seen.Add(key))
                {
                    p.Status = "Rejected";
                    p.Reasons.Add("Duplicate pair (same two elements already listed).");
                    continue;
                }
                p.A = doc.GetElement(((IdType)a).ToElementId());
                p.B = doc.GetElement(((IdType)b).ToElementId());
                string ra = JgElementReason(doc, p.A, "elementIdA"), rb = JgElementReason(doc, p.B, "elementIdB");
                if (ra != null) p.Reasons.Add(ra);
                if (rb != null) p.Reasons.Add(rb);
                if (p.Reasons.Count == 0)
                {
                    string err;
                    if (JgSafeJoined(doc, p.A, p.B, out err)) p.Status = "AlreadyJoined";
                    else if (err != null) p.Reasons.Add("These elements cannot be joined: " + err);
                    else if (!JgBoxesTouch(p.A, p.B)) p.Reasons.Add("Bounding boxes do not touch or overlap; there is nothing to join.");
                }
                if (p.Reasons.Count > 0) p.Status = "Rejected";
            }

            if (pairs.Any(p => p.Status == "Rejected"))
            {
                foreach (JgPair p in pairs.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                return JgResult(false, false, dryRun, "Refused",
                    "Nothing was changed: at least one pair was rejected (see Pairs[].Reasons).", pairs, null, null);
            }

            List<JgPair> toJoin = pairs.Where(p => p.Status == "Pending").ToList();
            if (toJoin.Count == 0)
                return JgResult(true, false, dryRun, "NothingToDo", "Every requested pair is already joined; nothing to do.", pairs, null, null);

            // ---------- execute: one transaction group, verify after commit ----------
            var preprocessor = new JgFailurePreprocessor();
            var problems = new List<string>();
            using var group = new TransactionGroup(doc, "Join geometry");
            if (group.Start() != TransactionStatus.Started)
                throw new InvalidOperationException("Cannot start the join geometry transaction group.");

            using (var trans = new Transaction(doc, "Join geometry"))
            {
                trans.Start();
                FailureHandlingOptions options = trans.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(preprocessor);
                options.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(options);

                foreach (JgPair p in toJoin)
                {
                    try { JoinGeometryUtils.JoinGeometry(doc, p.A, p.B); }
                    catch (Exception ex)
                    {
                        p.Status = "Failed";
                        p.Reasons.Add("JoinGeometry failed: " + ex.Message);
                        problems.Add($"Pair {p.Index} ({p.IdA}, {p.IdB}): {ex.Message}");
                    }
                }

                if (problems.Count > 0 || preprocessor.Errors.Count > 0)
                {
                    trans.RollBack();
                    group.RollBack();
                    foreach (JgPair p in toJoin.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                    return JgResult(false, false, dryRun, "RolledBack",
                        "Rolled back: a join failed; the model is unchanged.", pairs, problems.Concat(preprocessor.Errors), preprocessor.Warnings);
                }

                TransactionStatus status = trans.Commit();
                if (status != TransactionStatus.Committed)
                {
                    group.RollBack();
                    foreach (JgPair p in toJoin) p.Status = "NotApplied";
                    return JgResult(false, false, dryRun, "RolledBack",
                        $"Transaction ended as {status}; the model is unchanged.", pairs, preprocessor.Errors, preprocessor.Warnings);
                }
            }

            // ---------- post-commit verification ----------
            foreach (JgPair p in toJoin)
            {
                string err;
                if (!JgSafeJoined(doc, p.A, p.B, out err))
                {
                    p.Status = "Failed";
                    p.Reasons.Add("AreElementsJoined is false after commit." + (err != null ? " " + err : ""));
                    problems.Add($"Pair {p.Index} ({p.IdA}, {p.IdB}) is not joined after commit.");
                }
            }

            if (dryRun || problems.Count > 0)
            {
                if (group.RollBack() != TransactionStatus.RolledBack)
                    throw new InvalidOperationException("Could not confirm rollback of the join geometry trial.");
                foreach (JgPair p in toJoin)
                {
                    string err;
                    if (JgSafeJoined(doc, p.A, p.B, out err) || err != null)
                        throw new InvalidOperationException($"Could not verify rollback for pair {p.Index} ({p.IdA}, {p.IdB}): {err ?? "pair is still joined"}.");
                }
                if (problems.Count > 0)
                {
                    foreach (JgPair p in toJoin.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                    return JgResult(false, false, dryRun, "RolledBack",
                        "Post-commit verification failed and the transaction group was rolled back.", pairs, problems, preprocessor.Warnings);
                }
                foreach (JgPair p in toJoin) p.Status = "WouldJoin";
                return JgResult(true, false, true, "DryRun",
                    "Trial committed, verified and rolled back. Set dryRun=false to apply.", pairs, null, preprocessor.Warnings);
            }

            if (group.Assimilate() != TransactionStatus.Committed)
                throw new InvalidOperationException("Could not confirm the join geometry transaction group commit.");
            foreach (JgPair p in toJoin) p.Status = "Joined";
            return JgResult(true, true, false, "Committed",
                $"Joined {toJoin.Count} pair(s); {pairs.Count - toJoin.Count} already joined.", pairs, null, preprocessor.Warnings);
        }

        private static bool JgTryId(JToken t, out long id)
        {
            id = 0;
            return t?.Type == JTokenType.Integer && long.TryParse(t.ToString(), out id) && id > 0 && id <= IdType.MaxValue;
        }
    }
}
