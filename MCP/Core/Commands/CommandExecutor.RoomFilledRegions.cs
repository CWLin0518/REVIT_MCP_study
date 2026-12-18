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
            var uncoveredFromIds = ReadIdList(parameters["uncoveredFromRoomIds"]);
            if (roomIds.Count == 0 && uncoveredFromIds.Count == 0)
                throw new Exception("roomIds is required.");
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            bool clearExisting = parameters["clearExisting"]?.Value<bool>() ?? true;
            string marker = parameters["marker"]?.Value<string>() ?? "MCP_TALL_PARTITION_ROOM_FILL";
            string typeName = parameters["filledRegionTypeName"]?.Value<string>() ?? "MCP_高於6m輕隔間房間_藍底";
            int transparency = Math.Max(0, Math.Min(100, parameters["transparency"]?.Value<int>() ?? 65));
            Color color = ReadRgb(parameters["color"] as JObject, new Color(0, 92, 255));
            // applyOverride=false：不覆寫視圖圖形，保留 FilledRegionType 本身的圖樣與顏色（室裝審查用）
            bool applyOverride = parameters["applyOverride"]?.Value<bool>() ?? true;
            // fillPatternName：Type 不存在而需新建時使用的繪圖圖樣名稱（預設實心）
            string fillPatternName = parameters["fillPatternName"]?.Value<string>();

            // 室裝審查：申請範圍一律取 Room Finish（牆內線），不內縮、不退回牆心；申請／非申請範圍框線皆不可見
            bool isApplicationFill = typeName.Trim().StartsWith("室裝_申請範圍", StringComparison.Ordinal);
            bool hideBorder = isApplicationFill || typeName.Trim().StartsWith("室裝_非申請範圍", StringComparison.Ordinal);
            var warnings = new List<string>();
            var boundaryLoc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Finish);
            if (isApplicationFill && boundaryLoc != SpatialElementBoundaryLocation.Finish)
            {
                warnings.Add($"「{typeName}」固定使用 Room Finish（牆內線），已忽略 boundaryLocation={boundaryLoc}。");
                boundaryLoc = SpatialElementBoundaryLocation.Finish;
            }
            ElementId invisibleStyleId = hideBorder ? IrFindInvisibleFilledRegionLineStyle(doc) : null;
            if (hideBorder && invisibleStyleId == null)
                throw new Exception($"找不到 Filled Region 可用的不可見線型，無法建立框線不可見的「{typeName}」，未變更模型。");
            var boundaryOptions = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = boundaryLoc };

            // 室裝範圍 Type 預設合併成一個區域；樓板裁切／未覆蓋部分必走實體路徑
            bool mergeRegions = parameters["mergeRegions"]?.Value<bool>() ?? hideBorder;
            string slabMode = (parameters["slabAbove"]?.Value<string>() ?? "none").Trim().ToLowerInvariant();
            bool useSolidPath = mergeRegions || slabMode != "none" || uncoveredFromIds.Count > 0;
            if (useSolidPath) parameters["mergeRegions"] = mergeRegions;
            var roomReports = new List<object>();
            var slabReports = new List<object>();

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

                List<IdType> legacyRoomIds = roomIds;
                string engine = (parameters["geometryEngine"]?.Value<string>() ?? "polygon").Trim().ToLowerInvariant();
                if (useSolidPath && engine == "polygon")
                    legacyRoomIds = RfrRunPolygonPath(doc, view, parameters, roomIds, boundaryOptions, isApplicationFill, regionType,
                        hideBorder ? invisibleStyleId : null, marker, created, skipped, warnings, roomReports, slabReports);
                else if (useSolidPath)
                    legacyRoomIds = RfrRunSolidPath(doc, view, parameters, roomIds, boundaryOptions, isApplicationFill, regionType,
                        hideBorder ? invisibleStyleId : null, marker, created, skipped, warnings, roomReports, slabReports);

                foreach (IdType roomId in legacyRoomIds)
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
                    // 申請範圍只用前兩項（皆在 Finish 牆內線上），仍失敗且為無內孔單圈時改用水平分塊
                    var attempts = new List<(string Name, Func<List<CurveLoop>> Build)>
                    {
                        ("原邊界", () => loops),
                        ("清理極短邊", () => CleanLoops(loops, 0.005))
                    };
                    if (!isApplicationFill)
                    {
                        attempts.Add(("內縮2mm", () => ShrinkLoops(CleanLoops(loops, 0.005), 0.002)));
                        attempts.Add(("Finish邊界", () =>
                        {
                            var fo = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
                            var fs = room.GetBoundarySegments(fo);
                            return fs == null ? new List<CurveLoop>() : CleanLoops(BuildRoomCurveLoops(fs), 0.005);
                        }));
                    }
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
                    // 精確備援：無內孔的單圈自交／頂點接觸／線段折返時，沿原 Finish 邊界水平分塊（全成或全退）
                    if (filledRegion == null && isApplicationFill && !applyOverride && segments.Count == 1 && loops.Count == 1)
                    {
                        List<FilledRegion> pieces = CreateBandFilledRegions(doc, view, regionType.Id, loops[0], invisibleStyleId,
                            $"{marker}; RoomId={roomId}; Room={GetRoomNumberName(room)}", out string bandError);
                        if (pieces != null)
                        {
                            fallbacks.Add($"{GetRoomNumberName(room)}：水平分塊 {pieces.Count} 塊");
                            created.Add(new
                            {
                                RoomId = roomId,
                                Room = GetRoomNumberName(room),
                                FilledRegionId = pieces[0].Id.GetIdValue(),
                                FilledRegionIds = pieces.Select(x => x.Id.GetIdValue()).ToList(),
                                LoopCount = loops.Count
                            });
                            continue;
                        }
                        firstError = $"{firstError}；水平分塊：{bandError}";
                    }
                    if (filledRegion == null)
                    {
                        skipped.Add(new { RoomId = roomId, Reason = firstError ?? "無法建立" });
                        continue;
                    }
                    // 設定失敗即拋出，整批交易回復，不留下有框線的區域
                    if (hideBorder) filledRegion.SetLineStyleId(invisibleStyleId);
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
                        FilledRegionIds = new List<IdType> { filledRegion.Id.GetIdValue() },
                        LoopCount = loops.Count
                    });
                }

                if (dryRun) trans.RollBack(); else trans.Commit();
            }

            return new
            {
                Success = true,
                DryRun = dryRun,
                Merged = useSolidPath && mergeRegions,
                SlabAbove = slabMode,
                Rooms = roomReports,
                SlabsAbove = slabReports,
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                FilledRegionTypeId = regionType.Id.GetIdValue(),
                FilledRegionTypeName = regionType.Name,
                BoundaryLocation = boundaryLoc.ToString(),
                InvisibleBorder = hideBorder,
                Warnings = warnings,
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

        /// <summary>
        /// 將單圈水平分塊建立 Filled Region。先以最長直線為水平方向，失敗再轉 90 度重試。
        /// 每次嘗試包在 SubTransaction 內，任一塊失敗或總面積不符即全部退回並回傳 null。
        /// </summary>
        private static List<FilledRegion> CreateBandFilledRegions(Document doc, View view, ElementId typeId, CurveLoop loop,
            ElementId lineStyleId, string comment, out string error)
        {
            const double areaTol = 0.005 / (0.3048 * 0.3048); // 0.005 m²
            error = null;
            Line longest = loop.OfType<Line>().OrderByDescending(l => l.Length).FirstOrDefault();
            double angle = longest == null ? 0 : Math.Atan2(longest.Direction.Y, longest.Direction.X);

            foreach (double a in new[] { angle, angle + Math.PI / 2 })
            {
                using (var sub = new SubTransaction(doc))
                {
                    sub.Start();
                    try
                    {
                        double target = Math.Abs(ExactLoopArea(loop));
                        List<CurveLoop> bands = SplitLoopIntoBands(loop, a, doc.Application.ShortCurveTolerance * 1.01);
                        if (bands.Count == 0) throw new Exception("無可用分塊");
                        var regions = new List<FilledRegion>();
                        foreach (CurveLoop band in bands)
                        {
                            FilledRegion fr = FilledRegion.Create(doc, typeId, view.Id, new List<CurveLoop> { band });
                            fr.SetLineStyleId(lineStyleId);
                            Parameter p = fr.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                            if (p == null || !p.Set(comment)) throw new Exception("無法寫入房間標記");
                            regions.Add(fr);
                        }
                        doc.Regenerate();
                        double total = regions.Sum(fr => fr.GetBoundaries().Sum(l => Math.Abs(ExactLoopArea(l))));
                        if (Math.Abs(total - target) > areaTol)
                            throw new Exception($"分塊總面積 {total * 0.09290304:F4} m² 與原邊界 {target * 0.09290304:F4} m² 不符");
                        if (sub.Commit() != TransactionStatus.Committed) throw new Exception("SubTransaction 未能提交");
                        return regions;
                    }
                    catch (Exception ex)
                    {
                        if (sub.HasStarted() && !sub.HasEnded()) sub.RollBack();
                        if (error == null) error = ex.Message;
                    }
                }
            }
            return null;
        }

        /// <summary>直線與圓弧組成之迴圈的精確有號面積（逆時針為正）。</summary>
        private static double ExactLoopArea(CurveLoop loop)
        {
            XYZ o = loop.First().GetEndPoint(0);
            double s = 0;
            foreach (Curve c in loop)
            {
                s += (c.GetEndPoint(0) - o).CrossProduct(c.GetEndPoint(1) - o).Z / 2;
                if (c is Arc arc)
                {
                    double t = arc.Length / arc.Radius;
                    s += Math.Sign(arc.Normal.Z) * arc.Radius * arc.Radius * (t - Math.Sin(t)) / 2;
                }
                else if (!(c is Line)) throw new Exception($"不支援的邊界曲線：{c.GetType().Name}");
            }
            return s;
        }

        /// <summary>對 Y 單調的邊（直線或圓弧段），保留原迴圈走向。</summary>
        private sealed class BandEdge
        {
            public double X0, Y0, X1, Y1, Cx, Cy, R; // R = 0 為直線
            public int Side;                         // 圓弧位於圓心右側 +1／左側 -1
            public bool Spans(double y) => Math.Min(Y0, Y1) < y && y < Math.Max(Y0, Y1);

            public double XAt(double y)
            {
                bool up = Y1 > Y0;
                if (up ? y <= Y0 + 1e-9 : y >= Y0 - 1e-9) return X0;
                if (up ? y >= Y1 - 1e-9 : y <= Y1 + 1e-9) return X1;
                return R > 0
                    ? Cx + Side * Math.Sqrt(Math.Max(0, R * R - (y - Cy) * (y - Cy)))
                    : X0 + (X1 - X0) * (y - Y0) / (Y1 - Y0);
            }
        }

        /// <summary>以頂點、圓弧極值與自交點高度切成水平帶，每帶依繞數取內側區段；圓弧邊仍為圓弧。</summary>
        private static List<CurveLoop> SplitLoopIntoBands(CurveLoop loop, double angle, double tol)
        {
            XYZ origin = loop.First().GetEndPoint(0);
            Transform toLocal = Transform.CreateRotationAtPoint(XYZ.BasisZ, -angle, origin);
            Transform toModel = toLocal.Inverse;
            var edges = new List<BandEdge>();
            foreach (Curve source in loop)
            {
                Curve c = source.CreateTransformed(toLocal);
                XYZ p = c.GetEndPoint(0), q = c.GetEndPoint(1);
                if (!(c is Arc arc))
                {
                    edges.Add(new BandEdge { X0 = p.X, Y0 = p.Y, X1 = q.X, Y1 = q.Y });
                    continue;
                }
                // 圓弧於上下極值（π/2 + kπ）分段，使每段對 Y 單調
                XYZ o = arc.Center;
                double r = arc.Radius, start = Math.Atan2(p.Y - o.Y, p.X - o.X);
                double end = start + Math.Sign(arc.Normal.Z) * arc.Length / r;
                var cuts = new List<double> { start, end };
                for (int k = -4; k <= 4; k++)
                {
                    double t = Math.PI / 2 + k * Math.PI;
                    if (t > Math.Min(start, end) + 1e-9 && t < Math.Max(start, end) - 1e-9) cuts.Add(t);
                }
                cuts = cuts.OrderBy(t => Math.Abs(t - start)).ToList();
                XYZ OnArc(double t) => new XYZ(o.X + r * Math.Cos(t), o.Y + r * Math.Sin(t), p.Z);
                for (int i = 0; i + 1 < cuts.Count; i++)
                {
                    XYZ u = i == 0 ? p : OnArc(cuts[i]);
                    XYZ v = i + 2 == cuts.Count ? q : OnArc(cuts[i + 1]);
                    edges.Add(new BandEdge
                    {
                        X0 = u.X, Y0 = u.Y, X1 = v.X, Y1 = v.Y, Cx = o.X, Cy = o.Y, R = r,
                        Side = Math.Cos((cuts[i] + cuts[i + 1]) / 2) >= 0 ? 1 : -1
                    });
                }
            }

            // 頂點高度之間若兩邊左右互換，以二分法求自交高度
            List<double> ys = edges.SelectMany(e => new[] { e.Y0, e.Y1 }).Distinct().OrderBy(y => y).ToList();
            var crossings = new List<double>();
            for (int i = 0; i + 1 < ys.Count; i++)
            {
                double mid = (ys[i] + ys[i + 1]) / 2;
                List<BandEdge> act = edges.Where(e => e.Spans(mid)).ToList();
                for (int m = 0; m < act.Count; m++)
                    for (int n = m + 1; n < act.Count; n++)
                        foreach (var span in new[] { (Lo: ys[i], Hi: mid), (Lo: mid, Hi: ys[i + 1]) })
                        {
                            double lo = span.Lo, hi = span.Hi;
                            double d0 = act[m].XAt(lo) - act[n].XAt(lo), d1 = act[m].XAt(hi) - act[n].XAt(hi);
                            // 中點恰為交點時 d1 = 0，二分法仍收斂至該高度
                            if (Math.Abs(d0) < 1e-6 || d0 * d1 > 0) continue;
                            for (int it = 0; it < 60; it++)
                            {
                                double y = (lo + hi) / 2;
                                if ((act[m].XAt(y) - act[n].XAt(y)) * d0 > 0) lo = y; else hi = y;
                            }
                            crossings.Add(hi);
                        }
            }

            // 間距小於 Revit 最短曲線的高度併入前一個，避免無法建立的薄片
            var levels = new List<double>();
            foreach (double y in ys.Concat(crossings).OrderBy(y => y))
                if (levels.Count == 0 || y - levels[levels.Count - 1] >= tol) levels.Add(y);

            int orientation = Math.Sign(ExactLoopArea(loop));
            var result = new List<CurveLoop>();
            for (int i = 0; i + 1 < levels.Count; i++)
            {
                double y0 = levels[i], y1 = levels[i + 1], mid = (y0 + y1) / 2;
                int winding = 0;
                BandEdge left = null;
                foreach (BandEdge e in edges.Where(x => x.Spans(mid)).OrderBy(x => x.XAt(mid)))
                {
                    winding += e.Y1 > e.Y0 ? -orientation : orientation;
                    if (winding > 0) { if (left == null) left = e; continue; }
                    if (left == null) continue;
                    CurveLoop band = BuildBand(left, e, y0, y1, origin.Z, tol, toModel);
                    if (band != null) result.Add(band);
                    left = null;
                }
            }
            return result;
        }

        /// <summary>由左右兩邊與上下水平線組成一塊；寬度小於 tol 的端收為一點，全寬皆過窄則回傳 null。</summary>
        private static CurveLoop BuildBand(BandEdge left, BandEdge right, double y0, double y1, double z, double tol, Transform toModel)
        {
            double ym = (y0 + y1) / 2;
            XYZ At(BandEdge e, double y) => new XYZ(e.XAt(y), y, z);
            XYZ l0 = At(left, y0), l1 = At(left, y1), r0 = At(right, y0), r1 = At(right, y1);
            bool point0 = r0.X - l0.X < tol, point1 = r1.X - l1.X < tol;
            if (point0 && point1 && right.XAt(ym) - left.XAt(ym) < tol) return null;
            if (point0) r0 = l0;
            if (point1) r1 = l1;

            Curve SideCurve(BandEdge e, XYZ a, XYZ b)
            {
                XYZ m = At(e, ym);
                bool flat = e.R <= 0 || Math.Abs((b - a).CrossProduct(m - a).Z) / a.DistanceTo(b) < 1e-5;
                return flat ? (Curve)Line.CreateBound(a, b) : Arc.Create(a, b, m);
            }

            var curves = new List<Curve>();
            if (!point0) curves.Add(Line.CreateBound(l0, r0));
            curves.Add(SideCurve(right, r0, r1));
            if (!point1) curves.Add(Line.CreateBound(r1, l1));
            curves.Add(SideCurve(left, l1, l0));
            return CurveLoop.Create(curves.Select(c => c.CreateTransformed(toModel)).ToList());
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
