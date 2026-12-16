using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;

#nullable disable

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private object CreateRoomFilledRegions(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            IdType viewId = parameters["viewId"]?.Value<IdType>() ?? 0;
            View view = doc.GetElement(viewId.ToElementId()) as View;
            if (view == null)
                throw new Exception($"View not found: {viewId}");

            JArray roomIdsArray = parameters["roomIds"] as JArray;
            List<IdType> roomIds = roomIdsArray?.Select(x => x.Value<IdType>()).Distinct().ToList() ?? new List<IdType>();
            if (roomIds.Count == 0)
                throw new Exception("roomIds is required.");

            bool clearExisting = parameters["clearExisting"]?.Value<bool>() ?? true;
            string marker = parameters["marker"]?.Value<string>() ?? "MCP_TALL_PARTITION_ROOM_FILL";
            string typeName = parameters["filledRegionTypeName"]?.Value<string>() ?? "MCP_高於6m輕隔間房間_藍底";
            int transparency = Math.Max(0, Math.Min(100, parameters["transparency"]?.Value<int>() ?? 65));
            Color color = ReadRgb(parameters["color"] as JObject, new Color(0, 92, 255));
            // applyOverride=false：不覆寫視圖圖形，保留 FilledRegionType 本身的圖樣與顏色（室裝審查用）
            bool applyOverride = parameters["applyOverride"]?.Value<bool>() ?? true;
            // fillPatternName：Type 不存在而需新建時使用的繪圖圖樣名稱（預設實心）
            string fillPatternName = parameters["fillPatternName"]?.Value<string>();

            var boundaryOptions = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Finish)
            };

            var created = new List<object>();
            var skipped = new List<object>();
            var fallbacks = new List<string>();
            int deletedCount = 0;
            FilledRegionType regionType = null;

            using (Transaction trans = TransactionHelper.Begin(doc, "Create room filled regions"))
            {
                trans.Start();

                regionType = EnsureRoomFillRegionType(doc, typeName, color, fillPatternName);

                if (clearExisting)
                {
                    var oldRegions = new FilteredElementCollector(doc, view.Id)
                        .OfClass(typeof(FilledRegion))
                        .Cast<FilledRegion>()
                        .Where(fr => HasMarker(fr, marker))
                        .Select(fr => fr.Id)
                        .ToList();

                    if (oldRegions.Count > 0)
                    {
                        doc.Delete(oldRegions);
                        deletedCount = oldRegions.Count;
                    }
                }

                foreach (IdType roomId in roomIds)
                {
                    Room room = doc.GetElement(roomId.ToElementId()) as Room;
                    if (room == null)
                    {
                        skipped.Add(new { RoomId = roomId, Reason = "Room not found" });
                        continue;
                    }

                    IList<IList<BoundarySegment>> segments = room.GetBoundarySegments(boundaryOptions);
                    if (segments == null || segments.Count == 0)
                    {
                        skipped.Add(new { RoomId = roomId, Reason = "No room boundary" });
                        continue;
                    }

                    List<CurveLoop> loops = BuildRoomCurveLoops(segments);
                    if (loops.Count == 0)
                    {
                        skipped.Add(new { RoomId = roomId, Reason = "No valid boundary loops" });
                        continue;
                    }

                    FilledRegion filledRegion = null;
                    string fallback = null;
                    string firstError = null;
                    // 依序嘗試：原邊界 → 清理極短邊 → 每圈內縮 2mm（分開互相接觸的內外圈）→ Finish 邊界
                    var attempts = new List<(string Name, Func<List<CurveLoop>> Build)>
                    {
                        ("原邊界", () => loops),
                        ("清理極短邊", () => CleanLoops(loops, 0.005)),
                        ("內縮2mm", () => ShrinkLoops(CleanLoops(loops, 0.005), 0.002)),
                        ("Finish邊界", () =>
                        {
                            var fo = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
                            var fs = room.GetBoundarySegments(fo);
                            return fs == null ? new List<CurveLoop>() : CleanLoops(BuildRoomCurveLoops(fs), 0.005);
                        })
                    };
                    foreach (var at in attempts)
                    {
                        try
                        {
                            var l = at.Build();
                            if (l == null || l.Count == 0) continue;
                            filledRegion = FilledRegion.Create(doc, regionType.Id, view.Id, l);
                            if (at.Name != "原邊界") fallback = at.Name;
                            break;
                        }
                        catch (Exception ex) { if (firstError == null) firstError = ex.Message; }
                    }
                    if (filledRegion == null)
                    {
                        skipped.Add(new { RoomId = roomId, Reason = firstError ?? "無法建立" });
                        continue;
                    }
                    if (fallback != null) fallbacks.Add($"{GetRoomNumberName(room)}：{fallback}");

                    SetMarker(filledRegion, $"{marker}; RoomId={roomId}; Room={GetRoomNumberName(room)}");

                    if (applyOverride)
                    {
                    OverrideGraphicSettings ogs = new OverrideGraphicSettings();
                    ElementId solidPatternId = GetSolidFillPatternId(doc);
                    ogs.SetSurfaceForegroundPatternColor(color);
                    if (solidPatternId != null && solidPatternId != ElementId.InvalidElementId)
                    {
                        ogs.SetSurfaceForegroundPatternId(solidPatternId);
                        ogs.SetSurfaceForegroundPatternVisible(true);
                    }
                    if (transparency > 0)
                    {
                        ogs.SetSurfaceTransparency(transparency);
                    }
                    view.SetElementOverrides(filledRegion.Id, ogs);
                    }

                    created.Add(new
                    {
                        RoomId = roomId,
                        Room = GetRoomNumberName(room),
                        FilledRegionId = filledRegion.Id.GetIdValue(),
                        LoopCount = loops.Count
                    });
                }

                trans.Commit();
            }

            return new
            {
                Success = true,
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                FilledRegionTypeId = regionType.Id.GetIdValue(),
                FilledRegionTypeName = regionType.Name,
                DeletedExisting = deletedCount,
                CreatedCount = created.Count,
                SkippedCount = skipped.Count,
                Fallbacks = fallbacks,
                Created = created,
                Skipped = skipped
            };
        }

        private FilledRegionType EnsureRoomFillRegionType(Document doc, string typeName, Color color, string fillPatternName = null)
        {
            FilledRegionType existing = new FilteredElementCollector(doc)
                .OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>()
                .FirstOrDefault(t => t.Name == typeName);
            if (existing != null)
                return existing;

            FilledRegionType template = new FilteredElementCollector(doc)
                .OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>()
                .FirstOrDefault();
            if (template == null)
                throw new Exception("No FilledRegionType exists in this document.");

            FilledRegionType created = template.Duplicate(typeName) as FilledRegionType;
            ElementId solidPatternId = GetSolidFillPatternId(doc);
            if (!string.IsNullOrWhiteSpace(fillPatternName))
            {
                var fp = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                    .FirstOrDefault(x => x.Name == fillPatternName && x.GetFillPattern().Target == FillPatternTarget.Drafting);
                if (fp != null) solidPatternId = fp.Id;
            }
            if (solidPatternId != null && solidPatternId != ElementId.InvalidElementId)
            {
                created.ForegroundPatternId = solidPatternId;
            }
            created.ForegroundPatternColor = color;
            try { created.IsMasking = false; } catch { /* IsMasking 非所有型別/版本可設，失敗維持預設 */ }
            return created;
        }

        private List<CurveLoop> BuildRoomCurveLoops(IList<IList<BoundarySegment>> segments)
        {
            var loops = new List<CurveLoop>();
            foreach (IList<BoundarySegment> segmentList in segments)
            {
                var loop = new CurveLoop();
                foreach (BoundarySegment segment in segmentList)
                {
                    Curve curve = segment.GetCurve();
                    if (curve == null || curve.ApproximateLength < 0.001)
                        continue;
                    loop.Append(curve.Clone());
                }

                if (!loop.IsOpen())
                    loops.Add(loop);
            }
            return loops;
        }

        /// <summary>將每圈轉成折線（弧線細分），移除短於 minM（公尺）的邊與共線點，重建為閉合 CurveLoop。</summary>
        private static List<CurveLoop> CleanLoops(List<CurveLoop> loops, double minM)
        {
            double tol = minM / 0.3048;
            var result = new List<CurveLoop>();
            foreach (var loop in loops)
            {
                var pts = new List<XYZ>();
                foreach (Curve c in loop)
                {
                    var t = c.Tessellate();
                    for (int i = 0; i < t.Count - 1; i++) pts.Add(new XYZ(t[i].X, t[i].Y, 0));
                }
                // 去除過近點
                var clean = new List<XYZ>();
                foreach (var p in pts)
                    if (clean.Count == 0 || clean[clean.Count - 1].DistanceTo(p) >= tol) clean.Add(p);
                while (clean.Count > 2 && clean[0].DistanceTo(clean[clean.Count - 1]) < tol) clean.RemoveAt(clean.Count - 1);
                // 去除共線點
                bool changed = true;
                while (changed && clean.Count > 3)
                {
                    changed = false;
                    for (int i = 0; i < clean.Count; i++)
                    {
                        XYZ a = clean[(i - 1 + clean.Count) % clean.Count], b = clean[i], c = clean[(i + 1) % clean.Count];
                        double cross = (b - a).CrossProduct(c - b).Z;
                        if (Math.Abs(cross) / Math.Max((c - a).GetLength(), 1e-9) < tol * 0.2) { clean.RemoveAt(i); changed = true; break; }
                    }
                }
                if (clean.Count < 3) continue;
                var cl = new CurveLoop();
                for (int i = 0; i < clean.Count; i++) cl.Append(Line.CreateBound(clean[i], clean[(i + 1) % clean.Count]));
                result.Add(cl);
            }
            return result;
        }

        /// <summary>每圈往自身內側偏移 dM（公尺），使內外圈接觸點分開。</summary>
        private static List<CurveLoop> ShrinkLoops(List<CurveLoop> loops, double dM)
        {
            double d = dM / 0.3048;
            var result = new List<CurveLoop>();
            foreach (var loop in loops)
            {
                double a0 = Math.Abs(LoopArea(loop));
                CurveLoop best = null;
                foreach (double s in new[] { d, -d })
                {
                    try
                    {
                        var off = CurveLoop.CreateViaOffset(loop, s, XYZ.BasisZ);
                        if (Math.Abs(LoopArea(off)) < a0) { best = off; break; }
                    }
                    catch { }
                }
                result.Add(best ?? loop);
            }
            return result;
        }

        private static double LoopArea(CurveLoop loop)
        {
            var pts = new List<XYZ>();
            foreach (Curve c in loop) { var t = c.Tessellate(); for (int i = 0; i < t.Count - 1; i++) pts.Add(t[i]); }
            double s = 0;
            for (int i = 0; i < pts.Count; i++) { var p = pts[i]; var q = pts[(i + 1) % pts.Count]; s += p.X * q.Y - q.X * p.Y; }
            return s / 2;
        }

        private static Color ReadRgb(JObject obj, Color fallback)
        {
            if (obj == null)
                return fallback;
            byte r = (byte)Math.Max(0, Math.Min(255, obj["r"]?.Value<int>() ?? fallback.Red));
            byte g = (byte)Math.Max(0, Math.Min(255, obj["g"]?.Value<int>() ?? fallback.Green));
            byte b = (byte)Math.Max(0, Math.Min(255, obj["b"]?.Value<int>() ?? fallback.Blue));
            return new Color(r, g, b);
        }

        private bool HasMarker(Element element, string marker)
        {
            string comments = element.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString()
                ?? element.LookupParameter("Comments")?.AsString()
                ?? element.LookupParameter("備註")?.AsString()
                ?? "";
            return comments.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void SetMarker(Element element, string value)
        {
            Parameter parameter = element.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                ?? element.LookupParameter("Comments")
                ?? element.LookupParameter("備註");
            if (parameter != null && !parameter.IsReadOnly)
            {
                parameter.Set(value);
            }
        }

        private string GetRoomNumberName(Room room)
        {
            string number = room.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.AsString() ?? "";
            string name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? room.Name ?? "";
            return string.IsNullOrWhiteSpace(number) ? name : $"{number} {name}".Trim();
        }
    }
}
