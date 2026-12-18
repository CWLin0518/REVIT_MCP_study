using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Clipper2Lib;
using CJoin = Clipper2Lib.JoinType;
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
    /// create_room_filled_regions 的平面多邊形路徑（geometryEngine="polygon"，預設）：
    /// Room 邊界、樓板朝下面皆細分為折線，以 Clipper2 整數座標（0.01mm）做聯集／交集／差集，
    /// 判斷出最終範圍後重新產生一組聯集邊界線，建成單一 Filled Region。
    /// 不用 Revit 實體 Boolean，邊界重合或毫米級錯位也不會失敗。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double RfpUnitsPerFt = 304.8 * 100.0;          // 1 unit = 0.01mm
        private const double RfpUnitsPerMm = 100.0;
        private const double RfpUnits2ToM2 = 1e-10;                  // (0.01mm)² → m²

        private List<IdType> RfrRunPolygonPath(Document doc, View view, JObject parameters, List<IdType> roomIds,
            SpatialElementBoundaryOptions boundaryOptions, bool isApplicationFill, FilledRegionType regionType,
            ElementId invisibleStyleId, string marker, List<object> created, List<object> skipped,
            List<string> warnings, List<object> roomReports, List<object> slabReports)
        {
            bool merge = parameters["mergeRegions"]?.Value<bool>() ?? true;
            string slabMode = (parameters["slabAbove"]?.Value<string>() ?? "none").Trim().ToLowerInvariant();
            if (slabMode != "none" && slabMode != "covered")
                throw new Exception($"slabAbove 只接受 none／covered：{slabMode}");
            var uncoveredFrom = ReadIdList(parameters["uncoveredFromRoomIds"]);
            double gapMm = parameters["mergeGapMm"]?.Value<double>() ?? 5.0;
            double minPieceM2 = parameters["minPieceAreaM2"]?.Value<double>() ?? 0.01;

            Phase phase = doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;
            var slabCache = new Dictionary<string, Paths64>();
            var finishOptions = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
            var pieces = new List<(Paths64 Paths, string Label)>();
            double zDraw = double.NaN;
            var arcs = new List<Arc>();   // 來源弧線：算完後把落在弧上的折線點還原成真弧
            var appPolys = new Dictionary<string, Paths64>();     // 各樓層申請 Room 原始範圍（未裁樓板）
            var appLevels = new Dictionary<string, ElementId>();

            var jobs = roomIds.Select(id => (Id: id, Uncovered: false))
                .Concat(uncoveredFrom.Select(id => (Id: id, Uncovered: true))).ToList();
            foreach (var job in jobs)
            {
                Room room = doc.GetElement(job.Id.ToElementId()) as Room;
                if (room == null) { skipped.Add(new { RoomId = job.Id, Reason = "Room not found" }); continue; }
                string label = GetRoomNumberName(room);
                var opt = job.Uncovered ? finishOptions : boundaryOptions;
                var segs = room.GetBoundarySegments(opt);
                var loops = segs == null ? new List<CurveLoop>() : BuildRoomCurveLoops(segs);
                if (loops.Count == 0) { skipped.Add(new { RoomId = job.Id, Room = label, Reason = "No room boundary" }); continue; }
                if (double.IsNaN(zDraw)) zDraw = loops[0].First().GetEndPoint(0).Z;
                arcs.AddRange(loops.SelectMany(l => l.OfType<Arc>()));

                Paths64 roomPoly = Clipper.Union(RfpLoopsToPaths(loops), FillRule.EvenOdd);
                double roomArea = Clipper.Area(roomPoly) * RfpUnits2ToM2;
                Paths64 piece = roomPoly;
                double? coveredArea = null;
                if (job.Uncovered || slabMode == "covered")
                {
                    Level level = doc.GetElement(room.LevelId) as Level;
                    if (level == null) { skipped.Add(new { RoomId = job.Id, Room = label, Reason = "Room 沒有樓層" }); continue; }
                    string key = level.Id.GetIdValue().ToString();
                    if (!slabCache.TryGetValue(key, out Paths64 slabPoly))
                    {
                        RfrSlabInfo info = RfrSlabAbove(doc, level, phase, parameters, warnings);
                        slabPoly = new Paths64();
                        foreach (var f in info.Feet)
                            arcs.AddRange(f.Loops.SelectMany(l => l.OfType<Arc>()));
                        foreach (var f in info.Feet)
                            slabPoly = Clipper.Union(slabPoly, Clipper.Union(RfpLoopsToPaths(f.Loops), FillRule.EvenOdd), FillRule.NonZero);
                        slabCache[key] = slabPoly;
                        slabReports.Add(new { Level = level.Name, SearchBottomM = Math.Round(info.BottomM, 2), SearchTopM = Math.Round(info.TopM, 2), SlabCount = info.Elements.Count, Slabs = info.Elements });
                    }
                    Paths64 covered = Clipper.Intersect(roomPoly, slabPoly, FillRule.NonZero);
                    coveredArea = Clipper.Area(covered) * RfpUnits2ToM2;
                    piece = job.Uncovered ? Clipper.Difference(roomPoly, slabPoly, FillRule.NonZero) : covered;
                }
                double pieceArea = Clipper.Area(piece) * RfpUnits2ToM2;
                roomReports.Add(new
                {
                    RoomId = job.Id,
                    Room = label,
                    Source = job.Uncovered ? "uncoveredFromRoomIds" : "roomIds",
                    RoomAreaM2 = Math.Round(roomArea, 2),
                    SlabCoveredAreaM2 = coveredArea.HasValue ? Math.Round(coveredArea.Value, 2) : (double?)null,
                    FilledAreaM2 = Math.Round(pieceArea, 2)
                });
                if (!job.Uncovered)
                {
                    string lk = room.LevelId.GetIdValue().ToString();
                    appLevels[lk] = room.LevelId;
                    appPolys[lk] = appPolys.TryGetValue(lk, out Paths64 ap) ? Clipper.Union(ap, roomPoly, FillRule.NonZero) : roomPoly;
                }
                if (pieceArea < 0.005) continue;
                pieces.Add((piece, label));
            }

            // 申請範圍外、緊貼申請 Room 的天花片（例：牆頂樑底粉刷條）併入申請範圍，仍與上方覆蓋取交集
            bool addCeilings = parameters["includeAdjacentCeilings"]?.Value<bool>() ?? (isApplicationFill && slabMode == "covered");
            if (addCeilings && appPolys.Count > 0)
                RfpAddAdjacentCeilings(doc, phase, parameters, roomIds, appLevels, appPolys, slabCache, pieces, arcs, warnings, roomReports);

            if (pieces.Count == 0)
            {
                warnings.Add("沒有需要填充的範圍（全部被樓板裁切掉或沒有有效 Room）。");
                return new List<IdType>();
            }

            var groups = merge
                ? new List<(Paths64 Paths, List<string> Labels)> { (RfpUnionAll(pieces.Select(p => p.Paths)), pieces.Select(p => p.Label).ToList()) }
                : pieces.Select(p => (Paths: p.Paths, Labels: new List<string> { p.Label })).ToList();

            foreach (var g in groups)
            {
                double rawArea = Clipper.Area(g.Paths) * RfpUnits2ToM2;
                Paths64 clean = RfpClean(g.Paths, gapMm, minPieceM2);
                double area = Clipper.Area(clean) * RfpUnits2ToM2;
                if (Math.Abs(area - rawArea) > 0.05)
                    warnings.Add($"邊界整理（間隙 {gapMm}mm 內閉合、極小碎塊移除）面積由 {rawArea:F2}㎡ 變為 {area:F2}㎡。");
                string comment = merge ? $"{marker}; Merged; Rooms={g.Labels.Count}" : $"{marker}; Room={g.Labels.FirstOrDefault()}";

                var regions = RfpCreateRegions(doc, view, regionType.Id, clean, zDraw, arcs, warnings, out int loopCount, out string error, out int arcCount);
                if (arcCount > 0) warnings.Add($"聯集邊界有 {arcCount} 段還原為弧線。");
                if (regions.Count == 0)
                {
                    skipped.Add(new { Rooms = g.Labels, Reason = $"聯集邊界無法建立 Filled Region：{error}" });
                    continue;
                }
                foreach (var fr in regions)
                {
                    if (invisibleStyleId != null) fr.SetLineStyleId(invisibleStyleId);
                    SetMarker(fr, comment);
                }
                created.Add(new
                {
                    Merged = merge,
                    Rooms = g.Labels,
                    FilledRegionId = regions[0].Id.GetIdValue(),
                    FilledRegionIds = regions.Select(r => r.Id.GetIdValue()).ToList(),
                    LoopCount = loopCount,
                    AreaM2 = Math.Round(area, 2)
                });
            }
            return new List<IdType>();
        }

        /// <summary>
        /// 同樓層天花板（視圖階段 New/Existing）：不在申請 Room 內、距申請 Room ≤ ceilingAdjacentMm（預設 50），
        /// 且與其他 Room（非申請）重疊 ≤ max(0.02㎡, 2%) 者，取其朝下面投影（若有上方覆蓋則取交集）併入。
        /// </summary>
        private void RfpAddAdjacentCeilings(Document doc, Phase phase, JObject parameters, List<IdType> roomIds,
            Dictionary<string, ElementId> appLevels, Dictionary<string, Paths64> appPolys, Dictionary<string, Paths64> slabCache,
            List<(Paths64 Paths, string Label)> pieces, List<Arc> arcs, List<string> warnings, List<object> roomReports)
        {
            double adjMm = parameters["ceilingAdjacentMm"]?.Value<double>() ?? 50.0;
            var appIds = new HashSet<long>(roomIds.Select(i => (long)i));
            var gopt = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            int added = 0;
            foreach (var kv in appLevels)
            {
                Paths64 app = appPolys[kv.Key];
                Paths64 appGrown = Clipper.InflatePaths(app, adjMm * RfpUnitsPerMm, CJoin.Miter, EndType.Polygon, 4.0);
                // 其他 Room（同樓層、同階段、非申請清單）
                var others = new Paths64();
                foreach (Room r in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().Cast<Room>())
                {
                    if (r.LevelId != kv.Value || r.Area <= 0 || appIds.Contains(r.Id.GetIdValue())) continue;
                    if (phase != null && r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() != phase.Id) continue;
                    var segs = r.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish });
                    if (segs == null) continue;
                    var loops = BuildRoomCurveLoops(segs);
                    if (loops.Count > 0) others = Clipper.Union(others, Clipper.Union(RfpLoopsToPaths(loops), FillRule.EvenOdd), FillRule.NonZero);
                }
                slabCache.TryGetValue(kv.Key, out Paths64 slab);
                foreach (Ceiling c in new FilteredElementCollector(doc).OfClass(typeof(Ceiling)).Cast<Ceiling>())
                {
                    if (c.LevelId != kv.Value) continue;
                    if (phase != null)
                    {
                        var st = c.GetPhaseStatus(phase.Id);
                        if (st != ElementOnPhaseStatus.New && st != ElementOnPhaseStatus.Existing) continue;
                    }
                    var feet = RfrDownwardFeet(c.get_Geometry(gopt), warnings, c);
                    if (feet.Count == 0) continue;
                    var cp = new Paths64();
                    foreach (var f in feet) cp = Clipper.Union(cp, Clipper.Union(RfpLoopsToPaths(f.Loops), FillRule.EvenOdd), FillRule.NonZero);
                    double cArea = Clipper.Area(cp) * RfpUnits2ToM2;
                    if (cArea < 0.01) continue;
                    double outside = Clipper.Area(Clipper.Difference(cp, app, FillRule.NonZero)) * RfpUnits2ToM2;
                    if (outside < 0.01) continue;                                                     // 已在申請範圍內
                    if (Clipper.Area(Clipper.Intersect(cp, appGrown, FillRule.NonZero)) * RfpUnits2ToM2 < 1e-4) continue;   // 不貼申請範圍
                    double inOthers = Clipper.Area(Clipper.Intersect(cp, others, FillRule.NonZero)) * RfpUnits2ToM2;
                    if (inOthers > Math.Max(0.02, cArea * 0.02)) continue;                             // 伸入非申請 Room
                    Paths64 add = slab != null ? Clipper.Intersect(cp, slab, FillRule.NonZero) : cp;
                    double addArea = Clipper.Area(Clipper.Difference(add, app, FillRule.NonZero)) * RfpUnits2ToM2;
                    if (addArea < 0.005) continue;
                    foreach (var f in feet) arcs.AddRange(f.Loops.SelectMany(l => l.OfType<Arc>()));
                    string label = $"天花 {c.Id.GetIdValue()} {doc.GetElement(c.GetTypeId())?.Name}";
                    pieces.Add((add, label));
                    roomReports.Add(new { CeilingId = c.Id.GetIdValue(), Room = label, Source = "adjacentCeiling", CeilingAreaM2 = Math.Round(cArea, 2), FilledAreaM2 = Math.Round(addArea, 2) });
                    added++;
                }
            }
            if (added > 0) warnings.Add($"申請範圍外緊貼的天花片 {added} 片併入（includeAdjacentCeilings）。");
        }

        private static Paths64 RfpUnionAll(IEnumerable<Paths64> parts)
        {
            var c = new Clipper64();
            foreach (var p in parts) c.AddSubject(p);
            var result = new Paths64();
            c.Execute(ClipType.Union, FillRule.NonZero, result);
            return result;
        }

        /// <summary>
        /// 閉合寬度小於 gapMm 的縫隙（外擴再內縮）、去除寬度小於 1mm 的細條（內縮再外擴）、
        /// 移除面積小於 minPieceM2 的碎塊與小孔、化簡共線點並確保邊長 ≥ 1mm（Revit 短線限制）。
        /// </summary>
        private static Paths64 RfpClean(Paths64 paths, double gapMm, double minPieceM2)
        {
            Paths64 r = paths;
            if (gapMm > 0)
            {
                double d = gapMm / 2 * RfpUnitsPerMm;
                r = Clipper.InflatePaths(r, d, CJoin.Miter, EndType.Polygon, 4.0);
                r = Clipper.InflatePaths(r, -d, CJoin.Miter, EndType.Polygon, 4.0);
            }
            double s = 0.5 * RfpUnitsPerMm;
            r = Clipper.InflatePaths(r, -s, CJoin.Miter, EndType.Polygon, 4.0);
            r = Clipper.InflatePaths(r, s, CJoin.Miter, EndType.Polygon, 4.0);
            r = Clipper.SimplifyPaths(r, 0.3 * RfpUnitsPerMm);
            var keep = new Paths64();
            foreach (var p in r)
            {
                var q = RfpDropShortEdges(p, 1.0 * RfpUnitsPerMm);
                if (q.Count >= 3 && Math.Abs(Clipper.Area(q)) * RfpUnits2ToM2 >= minPieceM2) keep.Add(q);
            }
            return Clipper.Union(keep, FillRule.NonZero);
        }

        private static Path64 RfpDropShortEdges(Path64 p, double minLen)
        {
            var q = new Path64();
            foreach (var pt in p)
            {
                if (q.Count > 0 && RfpDist(q[q.Count - 1], pt) < minLen) continue;
                q.Add(pt);
            }
            while (q.Count > 3 && RfpDist(q[0], q[q.Count - 1]) < minLen) q.RemoveAt(q.Count - 1);
            return q;
        }

        private static double RfpDist(Point64 a, Point64 b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static Paths64 RfpLoopsToPaths(IEnumerable<CurveLoop> loops)
        {
            var result = new Paths64();
            foreach (CurveLoop l in loops)
            {
                var path = new Path64();
                foreach (Curve c in l)
                {
                    IList<XYZ> pts = c is Line ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate();
                    for (int i = 0; i < pts.Count - 1; i++)
                    {
                        var pt = new Point64((long)Math.Round(pts[i].X * RfpUnitsPerFt), (long)Math.Round(pts[i].Y * RfpUnitsPerFt));
                        if (path.Count == 0 || path[path.Count - 1] != pt) path.Add(pt);
                    }
                }
                if (path.Count >= 3) result.Add(path);
            }
            return result;
        }

        private const double RfpArcTolFt = 0.8 / 304.8;   // 點距來源弧 ≤0.8mm 視為在弧上

        /// <summary>
        /// 折線轉 CurveLoop：連續 ≥3 點落在同一條來源弧上的段落還原為弧線（端點用結果點、弧上中間點取段落中間頂點），
        /// 其餘為直線。弧被樓板邊或其他 Room 切斷處本來就是直線。
        /// </summary>
        private static CurveLoop RfpPathToLoop(Path64 p, double z, List<Arc> arcs, out int arcCount)
        {
            arcCount = 0;
            var pts = p.Select(pt => new XYZ(pt.X / RfpUnitsPerFt, pt.Y / RfpUnitsPerFt, z)).ToList();
            int n = pts.Count;
            CurveLoop Straight()
            {
                var l = new CurveLoop();
                for (int i = 0; i < n; i++) l.Append(Line.CreateBound(pts[i], pts[(i + 1) % n]));
                return l;
            }
            if (arcs == null || arcs.Count == 0) return Straight();

            double minX = pts.Min(q => q.X) - 0.01, maxX = pts.Max(q => q.X) + 0.01;
            double minY = pts.Min(q => q.Y) - 0.01, maxY = pts.Max(q => q.Y) + 0.01;
            var cand = arcs.Where(a =>
            {
                XYZ c = a.Center; double r = a.Radius;
                return c.X + r >= minX && c.X - r <= maxX && c.Y + r >= minY && c.Y - r <= maxY;
            }).ToList();
            if (cand.Count == 0) return Straight();

            var on = new List<HashSet<int>>();
            foreach (XYZ q in pts)
            {
                var set = new HashSet<int>();
                for (int k = 0; k < cand.Count; k++)
                {
                    Arc a = cand[k];
                    XYZ c = a.Center;
                    double d = Math.Sqrt((q.X - c.X) * (q.X - c.X) + (q.Y - c.Y) * (q.Y - c.Y));
                    if (Math.Abs(d - a.Radius) > RfpArcTolFt) continue;
                    var pr = a.Project(new XYZ(q.X, q.Y, a.GetEndPoint(0).Z));
                    if (pr != null && pr.Distance <= RfpArcTolFt) set.Add(k);
                }
                on.Add(set);
            }
            // 起點：不在任何弧段落中間的頂點
            int start = -1;
            for (int i = 0; i < n && start < 0; i++)
            {
                var s3 = new HashSet<int>(on[(i - 1 + n) % n]);
                s3.IntersectWith(on[i]);
                s3.IntersectWith(on[(i + 1) % n]);
                if (s3.Count == 0) start = i;
            }
            if (start < 0) return Straight();

            var curves = new List<Curve>();
            int done = 0, made = 0;
            while (done < n)
            {
                int i = (start + done) % n;
                int best = 1;
                foreach (int k in on[i])
                {
                    int len = 0;
                    while (done + len + 1 <= n && on[(i + len + 1) % n].Contains(k)) len++;
                    if (len > best) best = len;
                }
                Curve cv = null;
                if (best >= 2)
                {
                    try { cv = Arc.Create(pts[i], pts[(i + best) % n], pts[(i + best / 2) % n]); made++; }
                    catch { cv = null; }
                }
                if (cv == null)
                    for (int t = 0; t < best; t++)
                        curves.Add(Line.CreateBound(pts[(i + t) % n], pts[(i + t + 1) % n]));
                else curves.Add(cv);
                done += best;
            }
            try
            {
                var loop = CurveLoop.Create(curves);
                arcCount = made;
                return loop;
            }
            catch { return Straight(); }
        }

        /// <summary>
        /// 全部迴圈建一個 Filled Region；失敗（孔與外圈頂點相接等）時整體內縮 0.5mm 再試；
        /// 再失敗才依外圈（含其內孔）分開建立。
        /// </summary>
        private static List<FilledRegion> RfpCreateRegions(Document doc, View view, ElementId typeId, Paths64 paths, double z,
            List<Arc> arcs, List<string> warnings, out int loopCount, out string error, out int arcCount)
        {
            error = null; loopCount = paths.Count; arcCount = 0;
            int arcsMade = 0;
            CurveLoop ToLoop(Path64 p) { var l = RfpPathToLoop(p, z, arcs, out int n); arcsMade += n; return l; }
            var regions = new List<FilledRegion>();
            try
            {
                regions.Add(FilledRegion.Create(doc, typeId, view.Id, paths.Select(ToLoop).ToList()));
                arcCount = arcsMade;
                return regions;
            }
            catch (Exception ex) { error = ex.Message; }

            arcsMade = 0;
            Paths64 eroded = Clipper.InflatePaths(paths, -0.5 * RfpUnitsPerMm, CJoin.Miter, EndType.Polygon, 4.0);
            eroded = new Paths64(eroded.Select(p => RfpDropShortEdges(p, RfpUnitsPerMm)).Where(p => p.Count >= 3));
            try
            {
                regions.Add(FilledRegion.Create(doc, typeId, view.Id, eroded.Select(ToLoop).ToList()));
                loopCount = eroded.Count;
                warnings.Add("聯集邊界有相接頂點，整體內縮 0.5mm 後建立單一 Filled Region。");
                arcCount = arcsMade;
                return regions;
            }
            catch (Exception ex) { error = $"{error}；內縮 0.5mm：{ex.Message}"; }

            arcsMade = 0;
            var tree = new PolyTree64();
            var c = new Clipper64();
            c.AddSubject(eroded);
            c.Execute(ClipType.Union, FillRule.NonZero, tree);
            var groups = new List<Paths64>();
            void Walk(PolyPath64 node)
            {
                for (int i = 0; i < node.Count; i++)
                {
                    var outer = node[i];
                    var g = new Paths64 { outer.Polygon };
                    for (int j = 0; j < outer.Count; j++)
                    {
                        g.Add(outer[j].Polygon);
                        Walk(outer[j]);   // 孔內的島另成一組
                    }
                    groups.Add(g);
                }
            }
            Walk(tree);
            foreach (var g in groups)
            {
                try { regions.Add(FilledRegion.Create(doc, typeId, view.Id, g.Select(ToLoop).ToList())); }
                catch (Exception ex) { error = $"{error}；分組：{ex.Message}"; }
            }
            if (regions.Count > 0)
                warnings.Add($"聯集邊界無法建成單一 Filled Region，依外圈分成 {regions.Count} 個。");
            arcCount = arcsMade;
            return regions;
        }
    }
}
