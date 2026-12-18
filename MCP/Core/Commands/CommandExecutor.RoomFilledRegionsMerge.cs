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
    /// <summary>
    /// create_room_filled_regions 的合併／樓板裁切路徑：
    /// - mergeRegions：同一次呼叫的所有 Room 聯集成一個 Filled Region（多圈）
    /// - slabAbove="covered"：只保留 Room 上方有樓板（Floors／Roofs 朝下面投影）的部分（天花審查範圍）
    /// - uncoveredFromRoomIds：把這些 Room 上方「沒有」樓板的部分併入本區域（天花非申請範圍用）
    /// 幾何一律壓平到 z=0 以拉伸實體做 Boolean，最後取頂面迴圈畫回 Room 邊界高程。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double RfrFt2ToM2 = 0.09290304;

        private sealed class RfrSlabFoot
        {
            public IdType Id;
            public List<CurveLoop> Loops;   // 壓平於 z=-1 的朝下面迴圈
            public Solid Solid;             // z=-1～2ft 拉伸
            public XYZ Min, Max;
        }

        private sealed class RfrSlabInfo
        {
            public List<RfrSlabFoot> Feet = new List<RfrSlabFoot>();
            public List<object> Elements = new List<object>();
            public double BottomM, TopM;
        }

        /// <summary>回傳無法以實體處理、需改走逐房間路徑的 Room（僅 mergeRegions 且非樓板裁切時）。</summary>
        private List<IdType> RfrRunSolidPath(Document doc, View view, JObject parameters, List<IdType> roomIds,
            SpatialElementBoundaryOptions boundaryOptions, bool isApplicationFill, FilledRegionType regionType,
            ElementId invisibleStyleId, string marker, List<object> created, List<object> skipped,
            List<string> warnings, List<object> roomReports, List<object> slabReports)
        {
            bool merge = parameters["mergeRegions"]?.Value<bool>() ?? true;
            string slabMode = (parameters["slabAbove"]?.Value<string>() ?? "none").Trim().ToLowerInvariant();
            if (slabMode != "none" && slabMode != "covered")
                throw new Exception($"slabAbove 只接受 none／covered：{slabMode}");
            var uncoveredFrom = ReadIdList(parameters["uncoveredFromRoomIds"]);
            bool needSlab = slabMode == "covered" || uncoveredFrom.Count > 0;

            Phase phase = doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;
            var slabCache = new Dictionary<string, RfrSlabInfo>();
            var finishOptions = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
            var legacy = new List<IdType>();
            var pieces = new List<(Solid Solid, string Label)>();
            double zDraw = double.NaN;

            var jobs = roomIds.Select(id => (Id: id, Uncovered: false))
                .Concat(uncoveredFrom.Select(id => (Id: id, Uncovered: true))).ToList();
            foreach (var job in jobs)
            {
                Room room = doc.GetElement(job.Id.ToElementId()) as Room;
                if (room == null) { skipped.Add(new { RoomId = job.Id, Reason = "Room not found" }); continue; }
                string label = GetRoomNumberName(room);
                // 未覆蓋部分來自申請範圍 Room，一律用 Finish，與申請範圍的裁切結果剛好互補
                var opt = job.Uncovered ? finishOptions : boundaryOptions;
                Solid roomSolid = RfrRoomSolid(room, opt, !isApplicationFill && !job.Uncovered, out double z, out string err);
                if (roomSolid == null)
                {
                    if (!needSlab && merge) { legacy.Add(job.Id); warnings.Add($"{label}：無法建立聯集用實體（{err}），改為單獨一個區域。"); }
                    else skipped.Add(new { RoomId = job.Id, Room = label, Reason = err ?? "無法建立邊界實體" });
                    continue;
                }
                if (double.IsNaN(zDraw)) zDraw = z;
                double roomArea = roomSolid.Volume * RfrFt2ToM2;

                Solid piece = roomSolid;
                double? coveredArea = null;
                if (job.Uncovered || slabMode == "covered")
                {
                    Level level = doc.GetElement(room.LevelId) as Level;
                    if (level == null) { skipped.Add(new { RoomId = job.Id, Room = label, Reason = "Room 沒有樓層" }); continue; }
                    string cacheKey = level.Id.GetIdValue().ToString();
                    if (!slabCache.TryGetValue(cacheKey, out RfrSlabInfo slab))
                    {
                        slab = RfrSlabAbove(doc, level, phase, parameters, warnings);
                        slabCache[cacheKey] = slab;
                        slabReports.Add(new { Level = level.Name, SearchBottomM = Math.Round(slab.BottomM, 2), SearchTopM = Math.Round(slab.TopM, 2), SlabCount = slab.Elements.Count, Slabs = slab.Elements });
                    }
                    Solid uncovered = RfrSubtractSlabs(roomSolid, slab, label, warnings);
                    Solid covered;
                    try { covered = RfrComplement(roomSolid, uncovered); }
                    catch (Exception ex)
                    {
                        skipped.Add(new { RoomId = job.Id, Room = label, Reason = $"樓板裁切失敗：{ex.Message}" });
                        continue;
                    }
                    coveredArea = (covered?.Volume ?? 0) * RfrFt2ToM2;
                    piece = job.Uncovered ? uncovered : covered;
                }
                double pieceArea = (piece?.Volume ?? 0) * RfrFt2ToM2;
                roomReports.Add(new
                {
                    RoomId = job.Id,
                    Room = label,
                    Source = job.Uncovered ? "uncoveredFromRoomIds" : "roomIds",
                    RoomAreaM2 = Math.Round(roomArea, 2),
                    SlabCoveredAreaM2 = coveredArea.HasValue ? Math.Round(coveredArea.Value, 2) : (double?)null,
                    FilledAreaM2 = Math.Round(pieceArea, 2)
                });
                if (piece == null || pieceArea < 0.005) continue;
                pieces.Add((piece, label));
            }

            if (pieces.Count == 0)
            {
                if (legacy.Count == 0) warnings.Add("沒有需要填充的範圍（全部被樓板裁切掉或沒有有效 Room）。");
                return legacy;
            }

            // 聯集：無法併入者單獨成一組
            var groups = new List<(Solid Solid, List<string> Labels)>();
            if (merge)
            {
                Solid total = null;
                var totalLabels = new List<string>();
                foreach (var p in pieces)
                {
                    if (total == null) { total = p.Solid; totalLabels.Add(p.Label); continue; }
                    try
                    {
                        total = BooleanOperationsUtils.ExecuteBooleanOperation(total, p.Solid, BooleanOperationsType.Union);
                        totalLabels.Add(p.Label);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"{p.Label}：聯集失敗（{ex.Message}），單獨一個區域。");
                        groups.Add((p.Solid, new List<string> { p.Label }));
                    }
                }
                groups.Insert(0, (total, totalLabels));
            }
            else groups.AddRange(pieces.Select(p => (p.Solid, new List<string> { p.Label })));

            Transform toDraw = Transform.CreateTranslation(new XYZ(0, 0, zDraw - 1.0));
            int createdStart = created.Count;
            var allRegions = new List<FilledRegion>();
            bool hasBands = false;
            double allArea = 0;
            var allLabels = new List<string>();
            foreach (var g in groups)
            {
                var faceLoops = g.Solid.Faces.OfType<PlanarFace>()
                    .Where(f => f.FaceNormal.Z > 0.999999)
                    .Select(f => f.GetEdgesAsCurveLoops().Select(l => CurveLoop.CreateViaTransform(l, toDraw)).ToList())
                    .Where(l => l.Count > 0).ToList();
                double area = g.Solid.Volume * RfrFt2ToM2;
                string comment = merge
                    ? $"{marker}; Merged; Rooms={g.Labels.Count}"
                    : $"{marker}; Room={g.Labels.FirstOrDefault()}";
                var regions = new List<FilledRegion>();
                string error = null;
                // 全部迴圈一個區域 → 失敗時逐面 → 逐面清理極短邊
                try { regions.Add(FilledRegion.Create(doc, regionType.Id, view.Id, faceLoops.SelectMany(x => x).ToList())); }
                catch (Exception ex)
                {
                    error = ex.Message;
                    foreach (var loops in faceLoops)
                    {
                        FilledRegion fr = null;
                        foreach (var attempt in new Func<List<CurveLoop>>[] { () => loops, () => CleanLoops(loops, 0.005).Select(l => CurveLoop.CreateViaTransform(l, Transform.CreateTranslation(new XYZ(0, 0, zDraw)))).ToList() })
                        {
                            try { var l = attempt(); if (l.Count > 0) { fr = FilledRegion.Create(doc, regionType.Id, view.Id, l); break; } }
                            catch (Exception ex2) { error = ex2.Message; }
                        }
                        // 內孔與外圈／內孔彼此頂點接觸：內孔外擴 1mm 分開（只動內孔，外圈仍貼齊 Finish）
                        if (fr == null && loops.Count > 1)
                        {
                            try
                            {
                                var outer = loops.OrderByDescending(l => Math.Abs(LoopArea(l))).First();
                                var grown = loops.Select(l => l == outer ? l : (RfrOffsetLoop(l, 0.001 / 0.3048, true) ?? l)).ToList();
                                fr = FilledRegion.Create(doc, regionType.Id, view.Id, grown);
                                warnings.Add($"聯集外框一面（{loops.Count} 圈）內孔外擴 1mm 後建立。");
                            }
                            catch (Exception ex3) { error = ex3.Message; }
                        }
                        if (fr == null && loops.Count == 1 && invisibleStyleId != null)
                        {
                            var bands = CreateBandFilledRegions(doc, view, regionType.Id, loops[0], invisibleStyleId, comment, out string bandErr);
                            if (bands != null) { regions.AddRange(bands); hasBands = true; continue; }
                            error = $"{error}；水平分塊：{bandErr}";
                        }
                        if (fr != null) regions.Add(fr);
                        else skipped.Add(new
                        {
                            Rooms = g.Labels,
                            Reason = $"聯集外框其中一面無法建立：{error}",
                            LoopAreasM2 = loops.Select(l => Math.Round(Math.Abs(LoopArea(l)) * RfrFt2ToM2, 3)).ToList(),
                            FirstPointMm = loops[0].First().GetEndPoint(0).Multiply(304.8).ToString()
                        });
                    }
                    if (regions.Count > 0)
                        warnings.Add($"聯集區域無法建成單一 Filled Region（{ex.Message}），改為 {regions.Count} 個。");
                }
                foreach (var fr in regions)
                {
                    if (invisibleStyleId != null) fr.SetLineStyleId(invisibleStyleId);
                    SetMarker(fr, comment);
                }
                if (regions.Count == 0) continue;
                allRegions.AddRange(regions);
                allArea += area;
                allLabels.AddRange(g.Labels);
                created.Add(new
                {
                    Merged = merge,
                    Rooms = g.Labels,
                    FilledRegionId = regions[0].Id.GetIdValue(),
                    FilledRegionIds = regions.Select(r => r.Id.GetIdValue()).ToList(),
                    LoopCount = faceLoops.Sum(x => x.Count),
                    AreaM2 = Math.Round(area, 2)
                });
            }
            // 分成多個時：以各區域實際邊界（含內孔外擴後的迴圈）再合成一個；失敗維持多個
            if (merge && allRegions.Count > 1 && !hasBands)
            {
                try
                {
                    doc.Regenerate();
                    var loops = allRegions.SelectMany(r => r.GetBoundaries()).ToList();
                    FilledRegion one = FilledRegion.Create(doc, regionType.Id, view.Id, loops);
                    if (invisibleStyleId != null) one.SetLineStyleId(invisibleStyleId);
                    SetMarker(one, $"{marker}; Merged; Rooms={allLabels.Count}");
                    doc.Delete(allRegions.Select(r => r.Id).ToList());
                    created.RemoveRange(createdStart, created.Count - createdStart);
                    created.Add(new
                    {
                        Merged = true,
                        Rooms = allLabels,
                        FilledRegionId = one.Id.GetIdValue(),
                        FilledRegionIds = new List<IdType> { one.Id.GetIdValue() },
                        LoopCount = loops.Count,
                        AreaM2 = Math.Round(allArea, 2)
                    });
                    warnings.Add($"{allRegions.Count} 個區域已再合成 1 個 Filled Region。");
                }
                catch (Exception ex) { warnings.Add($"再合成單一 Filled Region 失敗，維持 {allRegions.Count} 個：{ex.Message}"); }
            }
            return legacy;
        }

        /// <summary>Room 邊界壓平到 z=0、拉伸 1ft 的實體（體積＝面積 ft²）；依序試原邊界、清理極短邊、內縮 2mm。</summary>
        private Solid RfrRoomSolid(Room room, SpatialElementBoundaryOptions opt, bool allowShrink, out double z, out string error)
        {
            z = 0; error = null;
            var segs = room.GetBoundarySegments(opt);
            if (segs == null || segs.Count == 0) { error = "No room boundary"; return null; }
            var loops = BuildRoomCurveLoops(segs);
            if (loops.Count == 0) { error = "No valid boundary loops"; return null; }
            double z0 = loops[0].First().GetEndPoint(0).Z;
            z = z0;
            var flat = loops.Select(l => CurveLoop.CreateViaTransform(l, Transform.CreateTranslation(new XYZ(0, 0, -z0)))).ToList();
            var attempts = new List<Func<List<CurveLoop>>> { () => flat, () => CleanLoops(flat, 0.005) };
            if (allowShrink) attempts.Add(() => ShrinkLoops(CleanLoops(flat, 0.005), 0.002));
            foreach (var a in attempts)
            {
                try
                {
                    var l = a();
                    if (l.Count == 0) continue;
                    var s = GeometryCreationUtilities.CreateExtrusionGeometry(l, XYZ.BasisZ, 1.0);
                    if (s != null && s.Volume > 1e-9) return s;
                }
                catch (Exception ex) { if (error == null) error = ex.Message; }
            }
            // 備援：每圈各自拉伸（失敗則沿邊界水平分塊後聯集），最大圈減去其他圈（內孔）；面積須與精確邊界相符
            try
            {
                double tol = room.Document.Application.ShortCurveTolerance * 1.01;
                var ordered = flat.OrderByDescending(l => Math.Abs(ExactLoopArea(l))).ToList();
                Solid LoopSolid(CurveLoop l)
                {
                    try { return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { l }, XYZ.BasisZ, 1.0); }
                    catch { }
                    Solid u = null;
                    foreach (CurveLoop band in SplitLoopIntoBands(l, 0, tol))
                    {
                        var b = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { band }, XYZ.BasisZ, 1.0);
                        u = u == null ? b : BooleanOperationsUtils.ExecuteBooleanOperation(u, b, BooleanOperationsType.Union);
                    }
                    return u;
                }
                Solid result = LoopSolid(ordered[0]);
                for (int i = 1; i < ordered.Count && result != null; i++)
                {
                    Solid hole = LoopSolid(ordered[i]);
                    if (hole != null) result = BooleanOperationsUtils.ExecuteBooleanOperation(result, hole, BooleanOperationsType.Difference);
                }
                double exact = Math.Abs(ExactLoopArea(ordered[0])) - ordered.Skip(1).Sum(l => Math.Abs(ExactLoopArea(l)));
                if (result != null && Math.Abs(result.Volume - exact) * RfrFt2ToM2 <= 0.005) return result;
                error = $"{error}；分塊聯集面積 {(result?.Volume ?? 0) * RfrFt2ToM2:F3}㎡ 與邊界 {exact * RfrFt2ToM2:F3}㎡ 不符";
            }
            catch (Exception ex) { error = $"{error}；分塊聯集：{ex.Message}"; }
            return null;
        }

        /// <summary>
        /// 樓層上方樓板：Floors（預設含 Roofs、Structural Framing 樑）實例，視圖階段為 New/Existing，厚度 ≥ slabMinThicknessMm，
        /// 底部高程在 (樓層 + slabMinHeightM, 上一個建築樓層 + slabSearchExtraM]；上一個建築樓層須高於本層 slabMinStoryGapM（略過多棟交錯的近距樓層）。
        /// 每個朝下平面面（含開口內圈）各自一塊投影，不做聯集（相鄰樓板共邊聯集易失敗）。
        /// </summary>
        private RfrSlabInfo RfrSlabAbove(Document doc, Level level, Phase phase, JObject parameters, List<string> warnings)
        {
            const double m = 1 / 0.3048;
            double minH = (parameters["slabMinHeightM"]?.Value<double>() ?? 1.0) * m;
            double extra = (parameters["slabSearchExtraM"]?.Value<double>() ?? 1.5) * m;
            double gap = (parameters["slabMinStoryGapM"]?.Value<double>() ?? 2.1) * m;
            double minThickFt = (parameters["slabMinThicknessMm"]?.Value<double>() ?? 100) / 304.8;
            bool includeRoofs = parameters["slabIncludeRoofs"]?.Value<bool>() ?? true;
            bool includeBeams = parameters["slabIncludeBeams"]?.Value<bool>() ?? true;
            double elev = level.Elevation;
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            var stories = levels.Where(l => l.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)?.AsInteger() == 1).ToList();
            if (stories.Count == 0) stories = levels;
            Level next = stories.Where(l => l.Elevation >= elev + gap).OrderBy(l => l.Elevation).FirstOrDefault();
            double top = parameters["slabSearchTopM"] != null
                ? elev + parameters["slabSearchTopM"].Value<double>() * m
                : (next != null ? next.Elevation + extra : elev + 10 * m);
            if (next == null && parameters["slabSearchTopM"] == null)
                warnings.Add($"{level.Name} 上方沒有建築樓層，樓板搜尋上限用樓層 +10m。");

            var info = new RfrSlabInfo { BottomM = minH / m, TopM = (top - elev) / m };
            var cats = new List<BuiltInCategory> { BuiltInCategory.OST_Floors };
            if (includeRoofs) cats.Add(BuiltInCategory.OST_Roofs);
            if (includeBeams) cats.Add(BuiltInCategory.OST_StructuralFraming);   // 樑底：樓板被樑切開或畫到樑邊時補上
            var elems = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats))
                .WhereElementIsNotElementType().ToElements();
            var gopt = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            foreach (Element e in elems)
            {
                if (phase != null)
                {
                    var st = e.GetPhaseStatus(phase.Id);
                    if (st != ElementOnPhaseStatus.New && st != ElementOnPhaseStatus.Existing) continue;
                }
                BoundingBoxXYZ bb = e.get_BoundingBox(null);
                if (bb == null || bb.Min.Z <= elev + minH || bb.Min.Z > top) continue;
                // 薄板（飾板等）不算樓板：Type 預設厚度，取不到用 bbox 高（樑不檢查厚度）
                Element et = doc.GetElement(e.GetTypeId());
                bool isBeam = e.Category?.Id.GetIdValue() == (long)BuiltInCategory.OST_StructuralFraming;
                Parameter tp = et?.get_Parameter(BuiltInParameter.FLOOR_ATTR_DEFAULT_THICKNESS_PARAM)
                               ?? et?.get_Parameter(BuiltInParameter.ROOF_ATTR_DEFAULT_THICKNESS_PARAM);
                double thick = tp != null && tp.HasValue && tp.AsDouble() > 1e-6 ? tp.AsDouble() : bb.Max.Z - bb.Min.Z;
                if (!isBeam && thick < minThickFt) continue;
                var feet = RfrDownwardFeet(e.get_Geometry(gopt), warnings, e);
                if (feet.Count == 0) continue;
                info.Feet.AddRange(feet);
                info.Elements.Add(new
                {
                    Id = e.Id.GetIdValue(),
                    Category = e.Category?.Name,
                    Type = et?.Name,
                    BottomAboveLevelM = Math.Round((bb.Min.Z - elev) / m, 2)
                });
            }
            if (info.Feet.Count == 0) warnings.Add($"{level.Name} 上方找不到樓板（搜尋 {info.BottomM:F2}～{info.TopM:F2}m）。");
            return info;
        }

        /// <summary>Room 實體逐塊扣除樓板投影（失敗時投影外擴 1mm 再試）；回傳上方無樓板的部分，全被覆蓋時回傳 null。</summary>
        private static Solid RfrSubtractSlabs(Solid roomSolid, RfrSlabInfo slab, string label, List<string> warnings)
        {
            BoundingBoxXYZ rb = roomSolid.GetBoundingBox();
            XYZ a = rb.Transform.OfPoint(rb.Min), b = rb.Transform.OfPoint(rb.Max);
            double x0 = Math.Min(a.X, b.X), x1 = Math.Max(a.X, b.X), y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y);
            Solid unc = roomSolid;
            foreach (var f in slab.Feet)
            {
                if (f.Max.X < x0 || f.Min.X > x1 || f.Max.Y < y0 || f.Min.Y > y1) continue;
                try
                {
                    if (f.Solid == null) throw new Exception("no solid");
                    unc = BooleanOperationsUtils.ExecuteBooleanOperation(unc, f.Solid, BooleanOperationsType.Difference);
                }
                catch
                {
                    try
                    {
                        var grown = f.Loops.Select(l => RfrOffsetLoop(l, 0.001 / 0.3048, RfrIsOuterLoop(l, f.Loops)) ?? l).ToList();
                        Solid g = GeometryCreationUtilities.CreateExtrusionGeometry(grown, XYZ.BasisZ, 3.0);
                        unc = BooleanOperationsUtils.ExecuteBooleanOperation(unc, g, BooleanOperationsType.Difference);
                    }
                    catch (Exception ex) { warnings.Add($"{label}：扣除樓板 {f.Id} 投影失敗，視為未覆蓋：{ex.Message}"); }
                }
                if (unc == null || unc.Volume * RfrFt2ToM2 < 1e-4) return null;
            }
            return unc;
        }

        private static bool RfrIsOuterLoop(CurveLoop l, List<CurveLoop> all)
            => Math.Abs(LoopArea(l)) >= all.Max(x => Math.Abs(LoopArea(x))) - 1e-9;

        /// <summary>room − uncovered：uncovered 頂面迴圈拉成較高實體（z=-0.5～1.5ft）再扣，避免水平面重合。</summary>
        private static Solid RfrComplement(Solid roomSolid, Solid uncovered)
        {
            if (uncovered == null) return roomSolid;
            if (Math.Abs(uncovered.Volume - roomSolid.Volume) * RfrFt2ToM2 < 1e-4) return null;
            Solid tall = null;
            foreach (var face in uncovered.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z > 0.999999))
            {
                var fl = face.GetEdgesAsCurveLoops().Select(l => CurveLoop.CreateViaTransform(l, Transform.CreateTranslation(new XYZ(0, 0, -1.5)))).ToList();
                var t = GeometryCreationUtilities.CreateExtrusionGeometry(fl, XYZ.BasisZ, 2.0);
                tall = tall == null ? t : BooleanOperationsUtils.ExecuteBooleanOperation(tall, t, BooleanOperationsType.Union);
            }
            return tall == null ? roomSolid : BooleanOperationsUtils.ExecuteBooleanOperation(roomSolid, tall, BooleanOperationsType.Difference);
        }

        /// <summary>偏移單圈；larger=true 取絕對面積變大的方向。</summary>
        private static CurveLoop RfrOffsetLoop(CurveLoop l, double d, bool larger)
        {
            double a0 = Math.Abs(LoopArea(l));
            foreach (double sgn in new[] { d, -d })
            {
                try
                {
                    var o = CurveLoop.CreateViaOffset(l, sgn, XYZ.BasisZ);
                    double a = Math.Abs(LoopArea(o));
                    if (larger ? a > a0 : a < a0) return o;
                }
                catch { }
            }
            return null;
        }

        /// <summary>元素所有實體朝下平面面（含開口內圈）各自壓平、拉伸 z=-1～2ft。</summary>
        private static List<RfrSlabFoot> RfrDownwardFeet(GeometryElement geom, List<string> warnings, Element owner)
        {
            var result = new List<RfrSlabFoot>();
            if (geom == null) return result;
            foreach (Solid s in RfrSolids(geom))
                foreach (PlanarFace f in s.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z < -0.2))
                {
                    try
                    {
                        var loops = new List<CurveLoop>();
                        bool horizontal = f.FaceNormal.Z < -0.999999;
                        foreach (CurveLoop l in f.GetEdgesAsCurveLoops())
                        {
                            if (horizontal)
                            {
                                double fz = l.First().GetEndPoint(0).Z;
                                loops.Add(CurveLoop.CreateViaTransform(l, Transform.CreateTranslation(new XYZ(0, 0, -1 - fz))));
                                continue;
                            }
                            var pts = new List<XYZ>();
                            foreach (Curve c in l)
                            {
                                var t = c.Tessellate();
                                for (int i = 0; i < t.Count - 1; i++)
                                {
                                    var p = new XYZ(t[i].X, t[i].Y, -1);
                                    if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(p) > 0.003) pts.Add(p);
                                }
                            }
                            while (pts.Count > 2 && pts[0].DistanceTo(pts[pts.Count - 1]) <= 0.003) pts.RemoveAt(pts.Count - 1);
                            if (pts.Count < 3) continue;
                            loops.Add(CurveLoop.Create(Enumerable.Range(0, pts.Count).Select(i => (Curve)Line.CreateBound(pts[i], pts[(i + 1) % pts.Count])).ToList()));
                        }
                        if (loops.Count == 0) continue;
                        Solid ext = null;
                        try { ext = GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, 3.0); }
                        catch { /* 平面多邊形路徑只用 Loops；實體路徑遇 null 走外擴重試 */ }
                        var pts2 = loops.SelectMany(l => l.SelectMany(c => c.Tessellate())).ToList();
                        result.Add(new RfrSlabFoot
                        {
                            Id = owner.Id.GetIdValue(), Loops = loops, Solid = ext,
                            Min = new XYZ(pts2.Min(p => p.X), pts2.Min(p => p.Y), -1),
                            Max = new XYZ(pts2.Max(p => p.X), pts2.Max(p => p.Y), 2)
                        });
                    }
                    catch (Exception ex) { warnings.Add($"樓板 {owner.Id.GetIdValue()} 有一個朝下面無法投影，已略過：{ex.Message}"); }
                }
            return result;
        }

        private static IEnumerable<Solid> RfrSolids(GeometryElement geom)
        {
            foreach (GeometryObject o in geom)
            {
                if (o is Solid s && s.Volume > 1e-9) yield return s;
                else if (o is GeometryInstance gi)
                    foreach (Solid x in RfrSolids(gi.GetInstanceGeometry())) yield return x;
            }
        }
    }
}
