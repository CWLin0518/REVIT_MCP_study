using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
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
    /// 室內裝修審查圖說工具（domain/interior-review-drawings.md）
    ///   get_room_area_decomposition          — Room 牆心邊界 → 矩形/三角形/梯形/扇形分割
    ///   get_ceiling_boundaries               — Ceiling Sketch 邊界（可分割、依 Type 分組）
    ///   create_area_calculation_drafting_view — Drafting View 面積計算圖（單線圖＋編號＋邊長＋計算式）
    ///   create_walking_distance_review        — 步行距離 / 重複步距檢討文字
    ///   create_fire_compartment_review        — 防火區劃面積檢討文字
    ///   set_project_information               — 寫入 Project Information（缺參數可建立）
    /// 單位：輸入/輸出座標 mm；計算式 m、2 位小數；邊長標註 cm。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double IR_M_TO_FT = 1.0 / 0.3048;

        #region 共用

        private static SpatialElementBoundaryLocation ParseBoundaryLocation(string s, SpatialElementBoundaryLocation fallback)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "center": return SpatialElementBoundaryLocation.Center;
                case "finish": return SpatialElementBoundaryLocation.Finish;
                case "corecenter": return SpatialElementBoundaryLocation.CoreCenter;
                case "coreboundary": return SpatialElementBoundaryLocation.CoreBoundary;
                default: return fallback;
            }
        }

        private static List<List<Curve>> GetRoomLoops(Room room, SpatialElementBoundaryLocation loc)
        {
            var opt = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = loc };
            var segs = room.GetBoundarySegments(opt);
            var loops = new List<List<Curve>>();
            if (segs == null) return loops;
            foreach (var loop in segs)
                loops.Add(loop.Select(s => s.GetCurve()).Where(c => c != null).ToList());
            return loops;
        }

        private static List<List<Curve>> GetCeilingLoops(Document doc, Ceiling ceiling, out string source)
        {
            var loops = new List<List<Curve>>();
            source = "sketch";
            try
            {
                if (ceiling.SketchId != null && ceiling.SketchId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(ceiling.SketchId) is Sketch sk && sk.Profile != null)
                    {
                        foreach (CurveArray arr in sk.Profile)
                        {
                            var l = new List<Curve>();
                            foreach (Curve c in arr) l.Add(c);
                            if (l.Count > 0) loops.Add(l);
                        }
                    }
                }
            }
            catch { loops.Clear(); }

            if (loops.Count > 0) return loops;

            // 後備：取底面邊緣
            source = "bottom_face";
            try
            {
                foreach (Reference r in HostObjectUtils.GetBottomFaces(ceiling))
                {
                    if (ceiling.GetGeometryObjectFromReference(r) is Face f)
                        foreach (CurveLoop cl in f.GetEdgesAsCurveLoops())
                            loops.Add(cl.ToList());
                }
            }
            catch { }
            return loops;
        }

        private static List<List<Curve>> GetFilledRegionLoops(FilledRegion fr)
        {
            return fr.GetBoundaries().Select(cl => cl.ToList()).ToList();
        }

        private static object SerializePiece(InteriorAreaDecomposer.AreaPiece p, int index)
        {
            return new
            {
                Index = index,
                Label = InteriorAreaDecomposer.CircledNumber(index),
                Shape = p.Shape,
                Sign = p.Sign,
                Dimensions = p.Dimensions,
                AreaM2 = InteriorAreaDecomposer.R2(p.Sign * p.RoundedArea),
                ExactAreaM2 = Math.Round(p.Sign * p.ExactArea, 4),
                Expression = p.Expression,
                Formula = $"{index}. {p.Formula}",
                CenterMm = new[] { Math.Round(p.Cx * 1000, 1), Math.Round(p.Cy * 1000, 1) },
                VerticesMm = p.Vertices.Select(v => new[] { Math.Round(v[0] * 1000, 1), Math.Round(v[1] * 1000, 1) }).ToList()
            };
        }

        private static object SerializeLoops(List<List<InteriorAreaDecomposer.BEdge>> loops)
        {
            return loops.Select(l => l.Select(e => e.IsArc
                ? (object)new
                {
                    Type = "arc",
                    StartMm = new[] { Math.Round(e.X0 * 1000, 1), Math.Round(e.Y0 * 1000, 1) },
                    EndMm = new[] { Math.Round(e.X1 * 1000, 1), Math.Round(e.Y1 * 1000, 1) },
                    CenterMm = new[] { Math.Round(e.Cx * 1000, 1), Math.Round(e.Cy * 1000, 1) },
                    RadiusM = InteriorAreaDecomposer.R2(e.R),
                    AngleDeg = Math.Round(e.Theta * 180 / Math.PI, 2)
                }
                : new
                {
                    Type = "line",
                    StartMm = new[] { Math.Round(e.X0 * 1000, 1), Math.Round(e.Y0 * 1000, 1) },
                    EndMm = new[] { Math.Round(e.X1 * 1000, 1), Math.Round(e.Y1 * 1000, 1) },
                    LengthM = InteriorAreaDecomposer.R2(Math.Sqrt((e.X1 - e.X0) * (e.X1 - e.X0) + (e.Y1 - e.Y0) * (e.Y1 - e.Y0)))
                }).ToList()).ToList();
        }

        private static double? ReadNullableDouble(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            return t.Value<double>();
        }

        // ReadIdList(JToken) 重用 CommandExecutor.ViewDuplicate.cs 的既有 helper。

        private View ResolveViewOrActive(Document doc, JObject parameters)
        {
            IdType viewId = parameters["viewId"]?.Value<IdType>() ?? 0;
            View view = viewId != 0 ? doc.GetElement(viewId.ToElementId()) as View : _uiApp.ActiveUIDocument.ActiveView;
            if (view == null) throw new Exception(viewId != 0 ? $"找不到視圖 ID: {viewId}" : "沒有作用中視圖");
            return view;
        }

        /// <summary>依 id / 名稱（完全相符優先，其次包含）取得 TextNoteType；找不到時退回第一個並記錄警告。</summary>
        private static TextNoteType ResolveTextNoteType(Document doc, IdType? typeId, string typeName, List<string> warnings)
        {
            if (typeId.HasValue && typeId.Value != 0)
            {
                if (doc.GetElement(typeId.Value.ToElementId()) is TextNoteType byId) return byId;
                warnings?.Add($"找不到 TextNoteType ID {typeId.Value}，改用預設類型。");
            }
            var all = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().ToList();
            if (all.Count == 0) throw new Exception("專案中找不到任何 TextNoteType");
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                var t = all.FirstOrDefault(x => x.Name == typeName)
                        ?? all.FirstOrDefault(x => x.Name.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (t != null) return t;
                warnings?.Add($"找不到 TextNoteType「{typeName}」，改用預設類型「{all[0].Name}」。");
            }
            ElementId defId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            return (defId != null && defId != ElementId.InvalidElementId ? doc.GetElement(defId) as TextNoteType : null) ?? all[0];
        }

        private static HorizontalTextAlignment ParseHAlign(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "center": return HorizontalTextAlignment.Center;
                case "right": return HorizontalTextAlignment.Right;
                default: return HorizontalTextAlignment.Left;
            }
        }

        private static TextNote IrCreateText(Document doc, View view, XYZ pt, string text, ElementId typeId,
            double rotationRad = 0, HorizontalTextAlignment h = HorizontalTextAlignment.Left,
            VerticalTextAlignment v = VerticalTextAlignment.Top)
        {
            var opt = new TextNoteOptions
            {
                TypeId = typeId,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Rotation = rotationRad,
                KeepRotatedTextReadable = true
            };
            return TextNote.Create(doc, view.Id, pt, text, opt);
        }

        private static void IrApplyLineStyle(Document doc, CurveElement ce, string styleName, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(styleName)) return;
            foreach (ElementId sid in ce.GetLineStyleIds())
            {
                Element st = doc.GetElement(sid);
                if (st != null && st.Name == styleName) { ce.LineStyle = st; return; }
            }
            foreach (ElementId sid in ce.GetLineStyleIds())
            {
                Element st = doc.GetElement(sid);
                if (st != null && st.Name.IndexOf(styleName, StringComparison.OrdinalIgnoreCase) >= 0) { ce.LineStyle = st; return; }
            }
            if (warnings != null && !warnings.Any(w => w.Contains(styleName)))
                warnings.Add($"找不到線型「{styleName}」，使用預設線型。");
        }

        private static XYZ M2Ft(double x, double y) => new XYZ(x * IR_M_TO_FT, y * IR_M_TO_FT, 0);

        private static DetailCurve IrDrawLine(Document doc, View view, double x0, double y0, double x1, double y1)
        {
            XYZ a = M2Ft(x0, y0), b = M2Ft(x1, y1);
            if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance) return null;
            return doc.Create.NewDetailCurve(view, Line.CreateBound(a, b));
        }

        private static DetailCurve IrDrawArc(Document doc, View view, InteriorAreaDecomposer.BEdge e)
        {
            var pts = InteriorAreaDecomposer.ArcPoints(e, 2);
            Arc arc = Arc.Create(M2Ft(pts[0][0], pts[0][1]), M2Ft(pts[2][0], pts[2][1]), M2Ft(pts[1][0], pts[1][1]));
            return doc.Create.NewDetailCurve(view, arc);
        }

        #endregion

        #region 1. get_room_area_decomposition

        private object GetRoomAreaDecomposition(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var rooms = CollectInteriorRooms(doc, parameters);
            var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Center);
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int index = parameters["startNumber"]?.Value<int>() ?? 1;

            var items = new List<object>();
            var formulaLines = new List<string>();
            double total = 0;
            foreach (var room in rooms)
            {
                var warnings = new List<string>();
                var loops = InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(room, loc), warnings);
                if (loops.Count == 0)
                {
                    items.Add(new { ElementId = room.Id.GetIdValue(), Name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), Error = "無法取得邊界（未封閉或未放置）" });
                    continue;
                }
                var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                warnings.AddRange(dec.Warnings);
                var pieces = new List<object>();
                foreach (var p in dec.Pieces)
                {
                    pieces.Add(SerializePiece(p, index));
                    formulaLines.Add($"{index}. {p.Formula}");
                    index++;
                }
                total += dec.RoundedTotal;
                items.Add(new
                {
                    ElementId = room.Id.GetIdValue(),
                    Name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                    Number = room.Number,
                    Level = doc.GetElement(room.LevelId)?.Name,
                    BoundaryLocation = loc.ToString(),
                    RevitRoomAreaM2 = Math.Round(room.Area * 0.09290304, 2),
                    BoundaryAreaM2 = Math.Round(dec.ExactArea, 4),
                    DecomposedTotalM2 = dec.RoundedTotal,
                    DifferenceM2 = Math.Round(dec.RoundedTotal - dec.ExactArea, 4),
                    SweepAngleDeg = dec.SweepAngleDeg,
                    PieceCount = dec.Pieces.Count,
                    Pieces = pieces,
                    BoundaryLoops = SerializeLoops(dec.Loops),
                    Warnings = warnings
                });
            }

            return new
            {
                RoomCount = rooms.Count,
                TotalM2 = InteriorAreaDecomposer.R2(total),
                TotalText = InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(total)),
                FormulaLines = formulaLines,
                Rooms = items,
                Note = "計算式以已取 2 位小數的尺寸計算（可用計算機驗算）；BoundaryAreaM2 為牆心邊界精確面積，RevitRoomAreaM2 依專案面積計算設定（通常為牆面），兩者不同屬正常。"
            };
        }

        private List<Room> CollectInteriorRooms(Document doc, JObject parameters)
        {
            var ids = ReadIdList(parameters["roomIds"]);
            if (ids.Count > 0)
            {
                var list = new List<Room>();
                foreach (var id in ids)
                {
                    if (doc.GetElement(id.ToElementId()) is Room r) list.Add(r);
                    else throw new Exception($"找不到房間 ID: {id}");
                }
                return list;
            }
            string levelName = parameters["levelName"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(levelName))
                throw new Exception("請提供 roomIds 或 levelName");
            Level level = FindLevel(doc, levelName, false);
            return new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.LevelId == level.Id && r.Area > 0)
                .OrderBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
        }

        #endregion

        #region 3. get_ceiling_boundaries

        private List<Ceiling> CollectCeilings(Document doc, JObject parameters, string idKey = "ceilingIds")
        {
            var ids = ReadIdList(parameters[idKey]);
            if (ids.Count > 0)
            {
                var list = new List<Ceiling>();
                foreach (var id in ids)
                {
                    if (doc.GetElement(id.ToElementId()) is Ceiling c) list.Add(c);
                    else throw new Exception($"找不到天花板 ID: {id}");
                }
                return list;
            }
            IdType viewId = parameters["viewId"]?.Value<IdType>() ?? 0;
            string levelName = parameters["levelName"]?.Value<string>();
            FilteredElementCollector col;
            if (viewId != 0) col = new FilteredElementCollector(doc, viewId.ToElementId());
            else col = new FilteredElementCollector(doc);
            var all = col.OfClass(typeof(Ceiling)).Cast<Ceiling>().ToList();
            if (!string.IsNullOrWhiteSpace(levelName))
            {
                Level level = FindLevel(doc, levelName, false);
                all = all.Where(c => c.LevelId == level.Id).ToList();
            }
            else if (viewId == 0)
                throw new Exception("請提供 ceilingIds、levelName 或 viewId");
            return all;
        }

        private object GetCeilingBoundaries(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var ceilings = CollectCeilings(doc, parameters);
            bool decompose = parameters["includeDecomposition"]?.Value<bool>() ?? true;
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int index = parameters["startNumber"]?.Value<int>() ?? 1;

            var items = new List<object>();
            var groups = new Dictionary<string, List<double>>();
            var groupLines = new Dictionary<string, List<string>>();

            foreach (var c in ceilings)
            {
                var warnings = new List<string>();
                string typeName = doc.GetElement(c.GetTypeId())?.Name ?? "(未知類型)";
                var raw = GetCeilingLoops(doc, c, out string src);
                var loops = InteriorAreaDecomposer.FromCurveLoops(raw, warnings);
                double revitArea = (c.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0) * 0.09290304;
                if (!groups.ContainsKey(typeName)) { groups[typeName] = new List<double>(); groupLines[typeName] = new List<string>(); }

                if (loops.Count == 0)
                {
                    items.Add(new { ElementId = c.Id.GetIdValue(), TypeName = typeName, Error = "無法取得天花板邊界" });
                    continue;
                }

                var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                warnings.AddRange(dec.Warnings);
                List<object> pieces = null;
                if (decompose)
                {
                    pieces = new List<object>();
                    foreach (var p in dec.Pieces)
                    {
                        pieces.Add(SerializePiece(p, index));
                        groupLines[typeName].Add($"{index}. {p.Formula}");
                        index++;
                    }
                    groups[typeName].Add(dec.RoundedTotal);
                }
                else groups[typeName].Add(InteriorAreaDecomposer.R2(dec.ExactArea));

                items.Add(new
                {
                    ElementId = c.Id.GetIdValue(),
                    TypeName = typeName,
                    Level = doc.GetElement(c.LevelId)?.Name,
                    HeightOffsetMm = Math.Round((c.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM)?.AsDouble() ?? 0) * 304.8, 1),
                    BoundarySource = src,
                    RevitAreaM2 = Math.Round(revitArea, 2),
                    BoundaryAreaM2 = Math.Round(dec.ExactArea, 4),
                    DecomposedTotalM2 = dec.RoundedTotal,
                    SweepAngleDeg = dec.SweepAngleDeg,
                    BoundaryLoops = SerializeLoops(dec.Loops),
                    Pieces = pieces,
                    Warnings = warnings
                });
            }

            var byType = groups.Select(g => new
            {
                TypeName = g.Key,
                CeilingCount = g.Value.Count,
                TotalM2 = InteriorAreaDecomposer.R2(g.Value.Sum()),
                FormulaLines = groupLines[g.Key],
                TotalLine = $"合計：{InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(g.Value.Sum()))}㎡"
            }).OrderBy(g => g.TypeName).ToList();

            return new { CeilingCount = ceilings.Count, ByType = byType, Ceilings = items };
        }

        #endregion

        #region 2. create_area_calculation_drafting_view

        private class IrSourceItem
        {
            public string GroupKey;
            public string Name;
            public IdType Id;
            public InteriorAreaDecomposer.DecompositionResult Dec;
        }

        private object CreateAreaCalculationDraftingView(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            string source = (parameters["source"]?.Value<string>() ?? "room").Trim().ToLowerInvariant();
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int startNumber = parameters["startNumber"]?.Value<int>() ?? 1;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            int scale = parameters["scale"]?.Value<int>() ?? 100;
            bool drawEdgeLabels = parameters["drawEdgeLabels"]?.Value<bool>() ?? true;
            bool drawNumbers = parameters["drawNumbers"]?.Value<bool>() ?? true;
            bool drawSplitLines = parameters["drawSplitLines"]?.Value<bool>() ?? true;
            string levelName = parameters["levelName"]?.Value<string>();

            // --- 取得來源與分割 ---
            var srcItems = new List<IrSourceItem>();
            var contextRooms = new List<Room>();
            var ctxLoc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Center);
            string nonAppTypeName = parameters["nonApplicationFilledRegionTypeName"]?.Value<string>() ?? "室裝_非申請範圍";
            string defaultLevel = levelName;
            if (source == "ceiling")
            {
                var ceilings = CollectCeilings(doc, parameters, "elementIds");
                foreach (var c in ceilings)
                {
                    var loops = InteriorAreaDecomposer.FromCurveLoops(GetCeilingLoops(doc, c, out _), warnings);
                    if (loops.Count == 0) { warnings.Add($"天花板 {c.Id.GetIdValue()} 無法取得邊界，已略過。"); continue; }
                    string typeName = doc.GetElement(c.GetTypeId())?.Name ?? "(未知類型)";
                    if (defaultLevel == null) defaultLevel = doc.GetElement(c.LevelId)?.Name;
                    srcItems.Add(new IrSourceItem { GroupKey = typeName, Name = typeName, Id = c.Id.GetIdValue(), Dec = InteriorAreaDecomposer.Decompose(loops, sweep) });
                }
            }
            else
            {
                var p2 = new JObject(parameters);
                if (p2["roomIds"] == null && p2["elementIds"] != null) p2["roomIds"] = p2["elementIds"];
                var rooms = CollectInteriorRooms(doc, p2);
                var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Center);
                if (ReadIdList(p2["roomIds"]).Count == 0)
                {
                    // levelName：只取 室裝申請範圍=Yes，且限單一階段（phaseName，預設最後階段）
                    rooms = rooms.Where(r => IrIsApplicationRoom(r)).ToList();
                    var phases = doc.Phases.Cast<Phase>().ToList();
                    string phaseName = parameters["phaseName"]?.Value<string>();
                    Phase ph = !string.IsNullOrWhiteSpace(phaseName)
                        ? phases.FirstOrDefault(x => x.Name == phaseName) ?? throw new Exception($"找不到階段「{phaseName}」")
                        : phases.LastOrDefault(x => rooms.Any(r => r.CreatedPhaseId == x.Id));
                    if (ph != null) rooms = rooms.Where(r => r.CreatedPhaseId == ph.Id).ToList();
                    if (rooms.Count == 0) throw new Exception("該樓層沒有勾選 室裝申請範圍 的 Room");
                }
                contextRooms = IrCollectContextRooms(doc, parameters, rooms, warnings);
                bool merge = parameters["mergeRoomBoundaries"]?.Value<bool>() ?? false;
                Solid merged = null;
                if (merge && (rooms.Count == 0 || rooms.Any(r => r.LevelId != rooms[0].LevelId ||
                    r.CreatedPhaseId != rooms[0].CreatedPhaseId || r.LookupParameter("室裝申請範圍")?.AsInteger() != 1)))
                    throw new Exception("合併來源須為同樓層、同階段且已勾選室裝申請範圍的 Room。");
                foreach (var r in rooms)
                {
                    var boundary = GetRoomLoops(r, loc);
                    if (defaultLevel == null) defaultLevel = doc.GetElement(r.LevelId)?.Name;
                    if (merge)
                    {
                        if (boundary.Count == 0) throw new Exception($"房間 {r.Number} 缺少閉合邊界。");
                        var shift = Transform.CreateTranslation(-XYZ.BasisZ * boundary[0][0].GetEndPoint(0).Z);
                        var profiles = boundary.Select(edges => CurveLoop.Create(edges.Select(e => e.CreateTransformed(shift)).ToList())).ToList();
                        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(profiles, XYZ.BasisZ, 1.0);
                        merged = merged == null ? solid : BooleanOperationsUtils.ExecuteBooleanOperation(merged, solid, BooleanOperationsType.Union);
                        continue;
                    }
                    var loops = InteriorAreaDecomposer.FromCurveLoops(boundary, warnings);
                    if (loops.Count == 0) { warnings.Add($"房間 {r.Id.GetIdValue()} 無法取得邊界，已略過。"); continue; }
                    if (defaultLevel == null) defaultLevel = doc.GetElement(r.LevelId)?.Name;
                    srcItems.Add(new IrSourceItem { GroupKey = "", Name = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), Id = r.Id.GetIdValue(), Dec = InteriorAreaDecomposer.Decompose(loops, sweep) });
                }
                if (merged != null)
                {
                    foreach (var face in merged.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z > 0.999999))
                    {
                        var loops = InteriorAreaDecomposer.FromCurveLoops(face.GetEdgesAsCurveLoops(), warnings);
                        var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                        if (dec.Pieces.Count == 0 || Math.Abs(dec.ExactArea - face.Area * 0.3048 * 0.3048) >= 0.01)
                            throw new Exception("合併後外框與幾何面積不符，請檢查 Room 邊界。");
                        srcItems.Add(new IrSourceItem { GroupKey = "", Name = defaultLevel, Id = rooms[0].Id.GetIdValue(), Dec = dec });
                    }
                }
            }
            if (srcItems.Count == 0) throw new Exception("沒有可分割的來源元素");
            foreach (var s in srcItems) warnings.AddRange(s.Dec.Warnings.Select(w => $"[{s.Id}] {w}"));

            // --- 編號與計算式 ---
            string title = parameters["title"]?.Value<string>();
            if (title == null)
                title = source == "ceiling" ? "" : $"{defaultLevel} 室裝 申請面積計算：";
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(title)) lines.Add(title);
            int n = startNumber;
            var numbered = new List<KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>>();
            var groupTotals = new List<object>();
            double grand = 0;
            foreach (var g in srcItems.GroupBy(s => s.GroupKey))
            {
                if (source == "ceiling") lines.Add($"{g.Key} 面積計算：");
                double sub = 0;
                foreach (var s in g)
                    foreach (var p in s.Dec.Pieces)
                    {
                        lines.Add($"{n}. {p.Formula}");
                        numbered.Add(new KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>(n, p));
                        sub += p.Sign * p.RoundedArea;
                        n++;
                    }
                sub = InteriorAreaDecomposer.R2(sub);
                grand += sub;
                if (source == "ceiling")
                {
                    lines.Add($"合計：{InteriorAreaDecomposer.Fmt(sub)}㎡");
                    lines.Add("");
                    groupTotals.Add(new { TypeName = g.Key, TotalM2 = sub });
                }
            }
            grand = InteriorAreaDecomposer.R2(grand);
            if (source != "ceiling")
                lines.Add($"{parameters["totalLabel"]?.Value<string>() ?? "申請面積合計："}{InteriorAreaDecomposer.Fmt(grand)} ㎡");
            while (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            string calcText = string.Join("\r", lines);

            var piecesOut = numbered.Select(kv => SerializePiece(kv.Value, kv.Key)).ToList();
            if (dryRun)
            {
                return new
                {
                    DryRun = true,
                    Source = source,
                    ElementCount = srcItems.Count,
                    PieceCount = numbered.Count,
                    TotalM2 = grand,
                    GroupTotals = groupTotals,
                    CalculationText = string.Join("\n", lines),
                    Pieces = piecesOut,
                    ContextRoomCount = contextRooms.Count,
                    NonApplicationRooms = contextRooms.Where(r => !IrIsApplicationRoom(r)).Select(r => GetRoomNumberName(r)).ToList(),
                    NonApplicationFilledRegionType = contextRooms.Count > 0 ? nonAppTypeName : null,
                    Warnings = warnings
                };
            }

            // --- 繪製 ---
            string viewName = parameters["viewName"]?.Value<string>()
                              ?? (source == "ceiling" ? $"{defaultLevel}_天花材料數量計算" : $"{defaultLevel}_面積計算");
            string policy = (parameters["existingViewPolicy"]?.Value<string>() ?? "suffix").ToLowerInvariant();
            string boundaryStyle = parameters["lineStyleName"]?.Value<string>();
            string splitStyle = parameters["splitLineStyleName"]?.Value<string>() ?? boundaryStyle;
            string symbolFamily = parameters["numberSymbolFamilyName"]?.Value<string>();
            string symbolType = parameters["numberSymbolTypeName"]?.Value<string>();
            string symbolParam = parameters["numberParameterName"]?.Value<string>() ?? "編號";

            int linesDrawn = 0, labelsDrawn = 0, numbersDrawn = 0;
            var nonAppRegions = new List<object>();
            var nonAppSkipped = new List<object>();
            ViewDrafting view;
            using (var trans = TransactionHelper.Begin(doc, "建立面積計算圖"))
            {
                trans.Start();
                var existing = new FilteredElementCollector(doc).OfClass(typeof(ViewDrafting)).Cast<ViewDrafting>()
                    .Where(v => !v.IsTemplate).ToList();
                view = existing.FirstOrDefault(v => v.Name == viewName);
                if (view != null && policy == "error")
                    throw new Exception($"Drafting View「{viewName}」已存在（existingViewPolicy=error）");
                if (view == null || policy == "suffix")
                {
                    string finalName = viewName;
                    int k = 2;
                    while (existing.Any(v => v.Name == finalName)) finalName = $"{viewName}_{k++}";
                    view = ViewDrafting.Create(doc, FindViewFamilyTypeId(doc, ViewFamily.Drafting));
                    view.Name = finalName;
                    view.Scale = scale;
                }
                scale = view.Scale;
                double paper = scale / 1000.0; // 1 mm 圖面 = paper m 模型

                var calcType = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                var labelType = ResolveTextNoteType(doc, parameters["labelTextNoteTypeId"]?.Value<IdType>(),
                    parameters["labelTextNoteTypeName"]?.Value<string>() ?? parameters["textNoteTypeName"]?.Value<string>(), warnings);

                FamilySymbol numberSymbol = null;
                if (drawNumbers && !string.IsNullOrWhiteSpace(symbolFamily))
                {
                    numberSymbol = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                        .Where(fs => fs.Family?.Name == symbolFamily)
                        .FirstOrDefault(fs => string.IsNullOrWhiteSpace(symbolType) || fs.Name == symbolType);
                    if (numberSymbol == null) warnings.Add($"找不到 Generic Annotation 族群「{symbolFamily}」，改用文字圓圈編號。");
                    else if (!numberSymbol.IsActive) numberSymbol.Activate();
                }

                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                var drawnSegs = new List<double[]>();
                var drawnArcs = new List<double[]>();
                void DrawEdge(InteriorAreaDecomposer.BEdge e)
                {
                    foreach (var pt in new[] { new[] { e.X0, e.Y0 }, new[] { e.X1, e.Y1 } })
                    {
                        minX = Math.Min(minX, pt[0]); minY = Math.Min(minY, pt[1]);
                        maxX = Math.Max(maxX, pt[0]); maxY = Math.Max(maxY, pt[1]);
                    }
                    if (e.IsArc)
                    {
                        if (IrArcDrawn(drawnArcs, e)) return;
                        drawnArcs.Add(new[] { e.Cx, e.Cy, e.R, e.X0, e.Y0, e.X1, e.Y1 });
                        DetailCurve ac = IrDrawArc(doc, view, e);
                        if (ac != null) { IrApplyLineStyle(doc, ac, boundaryStyle, warnings); linesDrawn++; }
                        return;
                    }
                    foreach (var part in IrUncoveredParts(drawnSegs, e.X0, e.Y0, e.X1, e.Y1))
                    {
                        DetailCurve dc = IrDrawLine(doc, view, part[0], part[1], part[2], part[3]);
                        if (dc != null) { IrApplyLineStyle(doc, dc, boundaryStyle, warnings); linesDrawn++; }
                    }
                    drawnSegs.Add(new[] { e.X0, e.Y0, e.X1, e.Y1 });
                }

                // 非申請範圍斜線 Filled Region（先建，線在其上）
                if (contextRooms.Count > 0)
                {
                    var frType = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>()
                        .FirstOrDefault(t => t.Name == nonAppTypeName);
                    if (frType == null) warnings.Add($"找不到 Filled Region Type「{nonAppTypeName}」，非申請範圍未加斜線（不自動建立，請確認專案設定）。");
                    ElementId invisibleId = frType == null ? null : IrFindInvisibleFilledRegionLineStyle(doc);
                    foreach (var r in contextRooms.Where(x => !IrIsApplicationRoom(x)))
                    {
                        if (frType == null) break;
                        var fr = IrCreateRoomRegionFlat(doc, view, frType.Id, r, ctxLoc, out string err);
                        if (fr == null) { nonAppSkipped.Add(new { Room = GetRoomNumberName(r), Reason = err }); continue; }
                        if (invisibleId != null) { try { fr.SetLineStyleId(invisibleId); } catch { } }
                        nonAppRegions.Add(new { Room = GetRoomNumberName(r), FilledRegionId = fr.Id.GetIdValue() });
                    }
                    if (frType != null && invisibleId == null) warnings.Add("找不到 Filled Region 可用的不可見線型，斜線區邊線保留 Type 預設線型。");
                }

                foreach (var s in srcItems)
                {
                    foreach (var loop in s.Dec.Loops)
                        foreach (var e in loop) DrawEdge(e);
                    if (drawSplitLines)
                        foreach (var sl in s.Dec.SplitLines)
                        {
                            var dc = IrDrawLine(doc, view, sl[0], sl[1], sl[2], sl[3]);
                            if (dc != null) { IrApplyLineStyle(doc, dc, splitStyle, warnings); linesDrawn++; }
                        }
                }

                // 整層單線底圖：其他 Room 牆心邊界（與已畫線重疊部分略過）
                foreach (var r in contextRooms)
                {
                    var cl = InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(r, ctxLoc), null);
                    if (cl.Count == 0) { warnings.Add($"Room {GetRoomNumberName(r)} 無法取得邊界，底圖未畫。"); continue; }
                    foreach (var loop in cl) foreach (var e in loop) DrawEdge(e);
                }

                foreach (var kv in numbered)
                {
                    var p = kv.Value;
                    if (drawNumbers)
                    {
                        XYZ c = M2Ft(p.Cx, p.Cy);
                        if (numberSymbol != null)
                        {
                            var fi = doc.Create.NewFamilyInstance(c, numberSymbol, view);
                            var prm = fi.LookupParameter(symbolParam);
                            if (prm != null && !prm.IsReadOnly)
                            {
                                if (prm.StorageType == StorageType.String) prm.Set(kv.Key.ToString(CultureInfo.InvariantCulture));
                                else if (prm.StorageType == StorageType.Integer) prm.Set(kv.Key);
                            }
                            else if (numbersDrawn == 0) warnings.Add($"Generic Annotation 找不到可寫入的參數「{symbolParam}」。");
                        }
                        else
                        {
                            IrCreateText(doc, view, c, InteriorAreaDecomposer.CircledNumber(kv.Key), labelType.Id, 0,
                                HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                        }
                        numbersDrawn++;
                    }
                    if (drawEdgeLabels)
                    {
                        foreach (var le in p.LabelEdges)
                        {
                            double mx = (le[0] + le[2]) / 2, my = (le[1] + le[3]) / 2;
                            double dx = le[2] - le[0], dy = le[3] - le[1];
                            double len = Math.Sqrt(dx * dx + dy * dy);
                            if (len < 1e-6) continue;
                            double ang = Math.Atan2(dy, dx);
                            while (ang > Math.PI / 2 + 1e-9) ang -= Math.PI;
                            while (ang <= -Math.PI / 2 + 1e-9) ang += Math.PI;
                            // 朝塊中心內縮 2.5 mm（圖面）
                            double nx = -dy / len, ny = dx / len;
                            if ((p.Cx - mx) * nx + (p.Cy - my) * ny < 0) { nx = -nx; ny = -ny; }
                            double off = 2.5 * paper;
                            string cm = (InteriorAreaDecomposer.R2(le[4]) * 100).ToString("F0", CultureInfo.InvariantCulture);
                            IrCreateText(doc, view, M2Ft(mx + nx * off, my + ny * off), cm, labelType.Id, ang,
                                HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                            labelsDrawn++;
                        }
                    }
                }

                // 計算式：預設置於圖形右上
                double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (maxX + 15 * paper);
                double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? maxY;
                var calcNote = IrCreateText(doc, view, M2Ft(tx, ty), calcText, calcType.Id);

                trans.Commit();

                return new
                {
                    ViewId = view.Id.GetIdValue(),
                    ViewName = view.Name,
                    Scale = scale,
                    Source = source,
                    ElementCount = srcItems.Count,
                    PieceCount = numbered.Count,
                    TotalM2 = grand,
                    GroupTotals = groupTotals,
                    DetailLinesCreated = linesDrawn,
                    NumberLabelsCreated = numbersDrawn,
                    EdgeLabelsCreated = labelsDrawn,
                    CalculationTextNoteId = calcNote.Id.GetIdValue(),
                    CalculationText = string.Join("\n", lines),
                    Pieces = piecesOut,
                    ContextRoomCount = contextRooms.Count,
                    NonApplicationFilledRegions = nonAppRegions,
                    NonApplicationSkipped = nonAppSkipped,
                    Warnings = warnings
                };
            }
        }

        private static bool IrIsApplicationRoom(Room r)
        {
            var p = r.LookupParameter("室裝申請範圍");
            return p != null && p.StorageType == StorageType.Integer && p.AsInteger() == 1;
        }

        /// <summary>整層單線底圖用的其他 Room：contextViewId 視圖可見者，否則同樓層同建立階段者（不含來源 Room）。</summary>
        private List<Room> IrCollectContextRooms(Document doc, JObject parameters, List<Room> rooms, List<string> warnings)
        {
            bool include = parameters["includeContextRooms"]?.Value<bool>() ?? true;
            if (!include || rooms.Count == 0) return new List<Room>();
            var srcIds = new HashSet<ElementId>(rooms.Select(r => r.Id));
            IdType ctxViewId = parameters["contextViewId"]?.Value<IdType>() ?? 0;
            IEnumerable<Room> cand;
            if (ctxViewId != 0)
            {
                if (!(doc.GetElement(ctxViewId.ToElementId()) is View)) throw new Exception($"找不到 contextViewId 視圖: {ctxViewId}");
                cand = new FilteredElementCollector(doc, ctxViewId.ToElementId()).OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType().Cast<Room>();
            }
            else
            {
                ElementId lvl = rooms[0].LevelId, ph = rooms[0].CreatedPhaseId;
                cand = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .Cast<Room>().Where(r => r.LevelId == lvl && r.CreatedPhaseId == ph);
            }
            var list = cand.Where(r => r.Area > 0 && !srcIds.Contains(r.Id))
                .OrderBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
            var yesNotSource = list.Where(IrIsApplicationRoom).ToList();
            if (yesNotSource.Count > 0)
                warnings.Add($"以下 Room 勾選 室裝申請範圍 但未列入計算（只畫單線、不加斜線）：{string.Join("、", yesNotSource.Select(r => GetRoomNumberName(r)))}");
            return list;
        }

        /// <summary>直線段扣除與已畫共線線段重疊的部分，回傳未覆蓋的子段（m）。</summary>
        private static List<double[]> IrUncoveredParts(List<double[]> drawn, double x0, double y0, double x1, double y1)
        {
            const double tol = 0.001;
            double dx = x1 - x0, dy = y1 - y0, len = Math.Sqrt(dx * dx + dy * dy);
            var result = new List<double[]>();
            if (len < tol) return result;
            double ux = dx / len, uy = dy / len;
            var covered = new List<double[]>();
            foreach (var d in drawn)
            {
                double d0 = Math.Abs((d[0] - x0) * uy - (d[1] - y0) * ux);
                double d1 = Math.Abs((d[2] - x0) * uy - (d[3] - y0) * ux);
                if (d0 > tol || d1 > tol) continue;
                double t0 = (d[0] - x0) * ux + (d[1] - y0) * uy, t1 = (d[2] - x0) * ux + (d[3] - y0) * uy;
                double a = Math.Max(0, Math.Min(t0, t1)), b = Math.Min(len, Math.Max(t0, t1));
                if (b - a > tol) covered.Add(new[] { a, b });
            }
            double cur = 0;
            foreach (var c in covered.OrderBy(c => c[0]))
            {
                if (c[0] - cur > tol) result.Add(new[] { x0 + ux * cur, y0 + uy * cur, x0 + ux * c[0], y0 + uy * c[0] });
                cur = Math.Max(cur, c[1]);
            }
            if (len - cur > tol) result.Add(new[] { x0 + ux * cur, y0 + uy * cur, x1, y1 });
            return result;
        }

        private static bool IrArcDrawn(List<double[]> arcs, InteriorAreaDecomposer.BEdge e)
        {
            const double tol = 0.001;
            bool Near(double ax, double ay, double bx, double by) => Math.Abs(ax - bx) < tol && Math.Abs(ay - by) < tol;
            return arcs.Any(a => Near(a[0], a[1], e.Cx, e.Cy) && Math.Abs(a[2] - e.R) < tol &&
                ((Near(a[3], a[4], e.X0, e.Y0) && Near(a[5], a[6], e.X1, e.Y1)) || (Near(a[3], a[4], e.X1, e.Y1) && Near(a[5], a[6], e.X0, e.Y0))));
        }

        private static ElementId IrFindInvisibleFilledRegionLineStyle(Document doc)
        {
            try
            {
                foreach (ElementId id in FilledRegion.GetValidLineStyleIdsForFilledRegion(doc))
                {
                    string n = doc.GetElement(id)?.Name ?? "";
                    if (n.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 || n.Contains("不可見")) return id;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Room 邊界壓平至 Z=0 建 Filled Region（Drafting View）；依序嘗試原邊界、清理極短邊、內縮 2mm。</summary>
        private FilledRegion IrCreateRoomRegionFlat(Document doc, View view, ElementId typeId, Room room, SpatialElementBoundaryLocation loc, out string error)
        {
            error = null;
            var segs = room.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = loc });
            if (segs == null || segs.Count == 0) { error = "No room boundary"; return null; }
            var loops = BuildRoomCurveLoops(segs);
            if (loops.Count == 0) { error = "No valid boundary loops"; return null; }
            double z = loops[0].First().GetEndPoint(0).Z;
            var shift = Transform.CreateTranslation(new XYZ(0, 0, -z));
            loops = loops.Select(l => CurveLoop.CreateViaTransform(l, shift)).ToList();
            var attempts = new List<Func<List<CurveLoop>>>
            {
                () => loops,
                () => CleanLoops(loops, 0.005),
                () => ShrinkLoops(CleanLoops(loops, 0.005), 0.002)
            };
            foreach (var at in attempts)
            {
                try
                {
                    var l = at();
                    if (l == null || l.Count == 0) continue;
                    return FilledRegion.Create(doc, typeId, view.Id, l);
                }
                catch (Exception ex) { if (error == null) error = ex.Message; }
            }
            return null;
        }

        #endregion

        #region 4. create_walking_distance_review

        private class IrPathSeg { public double X0, Y0, X1, Y1; public double Len => Math.Sqrt((X1 - X0) * (X1 - X0) + (Y1 - Y0) * (Y1 - Y0)); }

        private object CreateWalkingDistanceReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            string prefix = parameters["groupNamePrefix"]?.Value<string>() ?? "步行距離L";
            string mainStyle = parameters["mainPathLineStyle"]?.Value<string>() ?? "步行距離_主路徑";
            string arrowStyle = parameters["arrowLineStyle"]?.Value<string>() ?? "步行距離_方向箭頭";
            double walkLimit = parameters["walkingLimitM"]?.Value<double>() ?? 50;
            double repeatLimit = parameters["repeatLimitM"]?.Value<double>() ?? 25;
            bool mergeCollinear = parameters["mergeCollinear"]?.Value<bool>() ?? true;
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            string repeatMeasure = (parameters["repeatMeasure"]?.Value<string>() ?? "segment").ToLowerInvariant();
            var exitKeywords = (parameters["exitRoomKeywords"] as JArray)?.Select(x => x.Value<string>()).ToList()
                               ?? new List<string> { "梯", "Stair", "STAIR" };
            var labels = parameters["labels"] as JObject;
            var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Finish);

            var rx = new Regex("^" + Regex.Escape(prefix) + @"(\d+)(.*)$");
            var groups = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Group)).Cast<Autodesk.Revit.DB.Group>()
                .Where(g => g.OwnerViewId == view.Id)
                .Select(g => new { G = g, M = rx.Match(g.Name ?? "") })
                .Where(x => x.M.Success)
                .OrderBy(x => int.Parse(x.M.Groups[1].Value, CultureInfo.InvariantCulture))
                .ToList();
            if (groups.Count == 0)
                throw new Exception($"視圖「{view.Name}」中找不到名稱為「{prefix}<n>」的 Detail Group");

            // 房間（視圖樓層）
            var roomIds = ReadIdList(parameters["roomIds"]);
            List<Room> rooms;
            if (roomIds.Count > 0) rooms = roomIds.Select(id => doc.GetElement(id.ToElementId()) as Room).Where(r => r != null).ToList();
            else
            {
                Level lvl = (view as ViewPlan)?.GenLevel;
                if (lvl == null) throw new Exception("視圖不是平面圖，請以 roomIds 指定房間");
                rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .Cast<Room>().Where(r => r.LevelId == lvl.Id && r.Area > 0).ToList();
            }
            var roomPolys = rooms.Select(r => new
            {
                Room = r,
                Name = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "",
                Polys = InteriorAreaDecomposer.ToPolylines(InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(r, loc), null))
            }).Where(x => x.Polys.Count > 0).ToList();

            var walkLines = new List<string>();
            var repeatLines = new List<string>();
            var results = new List<object>();
            double maxX = double.MinValue, maxY = double.MinValue;

            foreach (var gx in groups)
            {
                string lname = "L" + gx.M.Groups[1].Value;
                string suffix = gx.M.Groups[2].Value.Trim();
                string label = labels?[lname]?.Value<string>() ?? labels?[gx.G.Name]?.Value<string>();
                if (label == null && suffix.Length > 0)
                    label = suffix.Trim('_', '-', ' ', '(', ')', '（', '）');
                string head = string.IsNullOrEmpty(label) ? lname : $"{lname}({label})";

                var curves = gx.G.GetMemberIds().Select(id => doc.GetElement(id)).OfType<CurveElement>()
                    .Where(ce => ce.GeometryCurve is Line).ToList();
                var main = curves.Where(ce => ce.LineStyle?.Name == mainStyle).ToList();
                if (main.Count == 0)
                {
                    main = curves.Where(ce => ce.LineStyle?.Name != arrowStyle).ToList();
                    if (main.Count > 0) warnings.Add($"{gx.G.Name}: 找不到線型「{mainStyle}」，改用群組內所有非箭頭線段。");
                }
                if (main.Count == 0) { warnings.Add($"{gx.G.Name}: 群組內沒有直線線段，已略過。"); continue; }

                var segs = main.Select(ce =>
                {
                    XYZ a = ce.GeometryCurve.GetEndPoint(0), b = ce.GeometryCurve.GetEndPoint(1);
                    return new IrPathSeg { X0 = a.X * 0.3048, Y0 = a.Y * 0.3048, X1 = b.X * 0.3048, Y1 = b.Y * 0.3048 };
                }).ToList();
                foreach (var s in segs) { maxX = Math.Max(maxX, Math.Max(s.X0, s.X1)); maxY = Math.Max(maxY, Math.Max(s.Y0, s.Y1)); }

                var chain = OrderChain(segs, out bool isChain);
                if (!isChain) warnings.Add($"{gx.G.Name}: 線段不是單一連續路徑（有分岔或斷開），依原順序加總。");

                // 起點判斷：終點應在出口（梯）房間內或在所有房間之外
                Func<double, double, string> roomAt = (x, y) =>
                    roomPolys.FirstOrDefault(rp => InteriorAreaDecomposer.PointInPolygons(x, y, rp.Polys))?.Name;
                Func<string, bool> isExit = nm => nm == null || exitKeywords.Any(k => nm.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                if (isChain && chain.Count > 0)
                {
                    var first = chain[0]; var last = chain[chain.Count - 1];
                    bool startExit = isExit(roomAt(first.X0, first.Y0));
                    bool endExit = isExit(roomAt(last.X1, last.Y1));
                    if (startExit && !endExit) chain = ReverseChain(chain);
                    else if (startExit == endExit) warnings.Add($"{gx.G.Name}: 無法判斷路徑起點（居室端），以群組線段順序為準。");
                }

                if (mergeCollinear) chain = MergeChainCollinear(chain);
                var terms = chain.Select(s => InteriorAreaDecomposer.R2(s.Len)).ToList();
                double total = InteriorAreaDecomposer.R2(terms.Sum());
                walkLines.Add(FormatCheckLine(head, terms, total, walkLimit));

                // 重複步距：起點所在房間，線段在房間內或與邊界相交
                var startRoom = chain.Count > 0 ? roomPolys.FirstOrDefault(rp => InteriorAreaDecomposer.PointInPolygons(chain[0].X0, chain[0].Y0, rp.Polys)) : null;
                var perRoom = new List<object>();
                List<double> repeatTerms = null;
                foreach (var rp in roomPolys)
                {
                    var rterms = new List<double>();
                    foreach (var s in chain)
                    {
                        double v = RepeatLength(s, rp.Polys, repeatMeasure);
                        if (v > 1e-6) rterms.Add(InteriorAreaDecomposer.R2(v));
                    }
                    if (rterms.Count == 0) continue;
                    perRoom.Add(new { RoomId = rp.Room.Id.GetIdValue(), RoomName = rp.Name, RoomNumber = rp.Room.Number, TermsM = rterms, TotalM = InteriorAreaDecomposer.R2(rterms.Sum()) });
                    if (startRoom != null && rp.Room.Id == startRoom.Room.Id) repeatTerms = rterms;
                }
                if (startRoom == null) warnings.Add($"{gx.G.Name}: 路徑起點不在任何房間內，無法計算重複步距。");
                else if (repeatTerms != null)
                    repeatLines.Add(FormatCheckLine(lname, repeatTerms, InteriorAreaDecomposer.R2(repeatTerms.Sum()), repeatLimit));

                results.Add(new
                {
                    GroupId = gx.G.Id.GetIdValue(),
                    GroupName = gx.G.Name,
                    Path = lname,
                    Label = label,
                    TermsM = terms,
                    TotalM = total,
                    WalkingOk = total < walkLimit,
                    StartRoom = startRoom?.Name,
                    RepeatTermsM = repeatTerms,
                    RepeatTotalM = repeatTerms != null ? InteriorAreaDecomposer.R2(repeatTerms.Sum()) : (double?)null,
                    RepeatOk = repeatTerms == null || repeatTerms.Sum() < repeatLimit,
                    RoomOverlaps = perRoom
                });
            }

            string titlePrefix = parameters["titlePrefix"]?.Value<string>() ?? (view as ViewPlan)?.GenLevel?.Name ?? "";
            var all = new List<string> { $"{titlePrefix} 步行距離檢討：".Trim() };
            all.AddRange(walkLines);
            if (repeatLines.Count > 0) { all.Add("重複步行距離檢討："); all.AddRange(repeatLines); }

            IdType? noteId = null;
            if (place)
            {
                using (var trans = TransactionHelper.Begin(doc, "建立步行距離檢討文字"))
                {
                    trans.Start();
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    double paper = view.Scale / 1000.0;
                    double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (maxX + 10 * paper);
                    double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? maxY;
                    noteId = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", all), type.Id).Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                PathCount = results.Count,
                WalkingLimitM = walkLimit,
                RepeatLimitM = repeatLimit,
                ReviewText = string.Join("\n", all),
                TextNoteId = noteId,
                Paths = results,
                Warnings = warnings
            };
        }

        private static string FormatCheckLine(string head, List<double> terms, double total, double limit)
        {
            string lim = limit.ToString("0.##", CultureInfo.InvariantCulture);
            string expr = terms.Count > 1
                ? string.Join("+", terms.Select(InteriorAreaDecomposer.Fmt)) + "=" + InteriorAreaDecomposer.Fmt(total)
                : InteriorAreaDecomposer.Fmt(total);
            bool ok = total < limit;
            return $"{head}: {expr}{(ok ? "<" : "≧")}{lim}M.....{(ok ? "OK" : "NG")}";
        }

        private static double RepeatLength(IrPathSeg s, List<List<double[]>> polys, string measure)
        {
            var ts = InteriorAreaDecomposer.SegmentBoundaryIntersections(s.X0, s.Y0, s.X1, s.Y1, polys);
            bool midIn = InteriorAreaDecomposer.PointInPolygons((s.X0 + s.X1) / 2, (s.Y0 + s.Y1) / 2, polys);
            if (measure != "clipped")
                return (midIn || ts.Count > 0) ? s.Len : 0; // 依繪製原則：在房間內或與邊界相交 → 整段計入
            var cuts = new List<double> { 0 };
            cuts.AddRange(ts);
            cuts.Add(1);
            double sum = 0;
            for (int i = 0; i + 1 < cuts.Count; i++)
            {
                double ta = cuts[i], tb = cuts[i + 1];
                if (tb - ta < 1e-9) continue;
                double tm = (ta + tb) / 2;
                if (InteriorAreaDecomposer.PointInPolygons(s.X0 + (s.X1 - s.X0) * tm, s.Y0 + (s.Y1 - s.Y0) * tm, polys))
                    sum += (tb - ta) * s.Len;
            }
            return sum;
        }

        private static List<IrPathSeg> OrderChain(List<IrPathSeg> segs, out bool isChain)
        {
            const double tol = 0.005; // 5 mm
            Func<double, double, double, double, bool> near = (ax, ay, bx, by) => Math.Abs(ax - bx) < tol && Math.Abs(ay - by) < tol;
            int Degree(double x, double y) => segs.Count(s => near(s.X0, s.Y0, x, y) || near(s.X1, s.Y1, x, y));

            isChain = false;
            if (segs.Count <= 1) { isChain = segs.Count == 1; return new List<IrPathSeg>(segs); }

            // 找端點（度數 1）
            IrPathSeg start = null; bool startAtP0 = true;
            foreach (var s in segs)
            {
                if (Degree(s.X0, s.Y0) == 1) { start = s; startAtP0 = true; break; }
                if (Degree(s.X1, s.Y1) == 1) { start = s; startAtP0 = false; break; }
            }
            if (start == null) return new List<IrPathSeg>(segs);

            var remaining = new List<IrPathSeg>(segs);
            var chain = new List<IrPathSeg>();
            var cur = startAtP0 ? start : new IrPathSeg { X0 = start.X1, Y0 = start.Y1, X1 = start.X0, Y1 = start.Y0 };
            remaining.Remove(start);
            chain.Add(cur);
            while (remaining.Count > 0)
            {
                var nxt = remaining.FirstOrDefault(s => near(s.X0, s.Y0, cur.X1, cur.Y1) || near(s.X1, s.Y1, cur.X1, cur.Y1));
                if (nxt == null) break;
                remaining.Remove(nxt);
                cur = near(nxt.X0, nxt.Y0, cur.X1, cur.Y1) ? nxt : new IrPathSeg { X0 = nxt.X1, Y0 = nxt.Y1, X1 = nxt.X0, Y1 = nxt.Y0 };
                chain.Add(cur);
            }
            if (remaining.Count > 0) { chain.AddRange(remaining); return chain; }
            isChain = true;
            return chain;
        }

        private static List<IrPathSeg> ReverseChain(List<IrPathSeg> chain)
        {
            var r = new List<IrPathSeg>();
            for (int i = chain.Count - 1; i >= 0; i--)
                r.Add(new IrPathSeg { X0 = chain[i].X1, Y0 = chain[i].Y1, X1 = chain[i].X0, Y1 = chain[i].Y0 });
            return r;
        }

        private static List<IrPathSeg> MergeChainCollinear(List<IrPathSeg> chain)
        {
            var r = new List<IrPathSeg>();
            foreach (var s in chain)
            {
                if (r.Count > 0)
                {
                    var p = r[r.Count - 1];
                    double ax = p.X1 - p.X0, ay = p.Y1 - p.Y0, bx = s.X1 - s.X0, by = s.Y1 - s.Y0;
                    double la = p.Len, lb = s.Len;
                    bool joined = Math.Abs(p.X1 - s.X0) < 0.005 && Math.Abs(p.Y1 - s.Y0) < 0.005;
                    if (joined && la > 1e-9 && lb > 1e-9 && Math.Abs((ax * by - ay * bx) / (la * lb)) < 1e-6 && (ax * bx + ay * by) > 0)
                    {
                        r[r.Count - 1] = new IrPathSeg { X0 = p.X0, Y0 = p.Y0, X1 = s.X1, Y1 = s.Y1 };
                        continue;
                    }
                }
                r.Add(s);
            }
            return r;
        }

        #endregion

        #region 5. create_fire_compartment_review

        private object CreateFireCompartmentReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            var comps = parameters["compartments"] as JArray;
            if (comps == null || comps.Count == 0) throw new Exception("請提供 compartments");
            double limit = parameters["limitM2"]?.Value<double>() ?? 1500;
            string limText = limit.ToString("0.##", CultureInfo.InvariantCulture);
            string appComp = parameters["applicationCompartment"]?.Value<string>();
            string header = parameters["header"]?.Value<string>() ?? "■本層依建築技術規則第79條防火區劃檢討：";
            string article = parameters["articleText"]?.Value<string>();
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            bool annotate = parameters["annotatePieces"]?.Value<bool>() ?? true;
            bool drawSplit = parameters["drawSplitLines"]?.Value<bool>() ?? true;
            bool drawEdges = parameters["drawEdgeLabels"]?.Value<bool>() ?? true;
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int n = parameters["startNumber"]?.Value<int>() ?? 1;
            string splitStyle = parameters["splitLineStyleName"]?.Value<string>();

            View view = place ? ResolveViewOrActive(doc, parameters) : null;

            var compResults = new List<object>();
            var checkLines = new List<string>();
            var sumBlocks = new List<KeyValuePair<double[], string>>(); // 位置(m, 可為 null) → 文字
            var drawJobs = new List<KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>>();
            var splitJobs = new List<double[]>();
            int letter = parameters["startLetterIndex"]?.Value<int>() ?? 0;

            foreach (JObject c in comps)
            {
                string name = c["name"]?.Value<string>() ?? $"區劃{letter + 1}";
                string code = InteriorAreaDecomposer.CircledLetter(letter++);
                var numbers = new List<int>();
                var areas = new List<double>();
                var pieceOut = new List<object>();
                double cxSum = 0, cySum = 0; int cCount = 0;

                foreach (var frId in ReadIdList(c["filledRegionIds"]))
                {
                    if (!(doc.GetElement(frId.ToElementId()) is FilledRegion fr)) { warnings.Add($"{name}: 找不到 Filled Region {frId}"); continue; }
                    var loops = InteriorAreaDecomposer.FromCurveLoops(GetFilledRegionLoops(fr), warnings);
                    var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                    warnings.AddRange(dec.Warnings.Select(w => $"{name}/{frId}: {w}"));
                    foreach (var p in dec.Pieces)
                    {
                        numbers.Add(n); areas.Add(p.Sign * p.RoundedArea);
                        pieceOut.Add(SerializePiece(p, n));
                        drawJobs.Add(new KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>(n, p));
                        cxSum += p.Cx; cySum += p.Cy; cCount++;
                        n++;
                    }
                    if (drawSplit) splitJobs.AddRange(dec.SplitLines);
                }
                if (c["pieces"] is JArray manual)
                {
                    foreach (JObject mp in manual)
                    {
                        double a = InteriorAreaDecomposer.R2(mp["areaM2"]?.Value<double>() ?? 0);
                        numbers.Add(n); areas.Add(a);
                        string expr = mp["expression"]?.Value<string>();
                        pieceOut.Add(new { Index = n, Label = InteriorAreaDecomposer.CircledNumber(n), AreaM2 = a, Formula = expr != null ? $"{expr}={InteriorAreaDecomposer.Fmt(a)}" : null });
                        n++;
                    }
                }
                if (c["areaM2"] != null && numbers.Count == 0)
                {
                    areas.Add(InteriorAreaDecomposer.R2(c["areaM2"].Value<double>()));
                }
                if (areas.Count == 0) { warnings.Add($"{name}: 沒有分割塊或面積，已略過。"); continue; }

                double total = InteriorAreaDecomposer.R2(areas.Sum());
                string sumText;
                if (numbers.Count > 1)
                    sumText = $"{code}={string.Join("+", numbers.Select(InteriorAreaDecomposer.CircledNumber))}\r" +
                              $"={string.Join("+", areas.Select(InteriorAreaDecomposer.Fmt))}\r" +
                              $"={InteriorAreaDecomposer.Fmt(total)}㎡";
                else if (numbers.Count == 1)
                    sumText = $"{code}={InteriorAreaDecomposer.CircledNumber(numbers[0])}={InteriorAreaDecomposer.Fmt(total)}㎡";
                else
                    sumText = $"{code}={InteriorAreaDecomposer.Fmt(total)}㎡";

                double[] pos = null;
                if (c["sumX"] != null && c["sumY"] != null) pos = new[] { c["sumX"].Value<double>() / 1000.0, c["sumY"].Value<double>() / 1000.0 };
                else if (cCount > 0) pos = new[] { cxSum / cCount, cySum / cCount };
                sumBlocks.Add(new KeyValuePair<double[], string>(pos, sumText));

                bool ok = total <= limit;
                checkLines.Add($"{name}{code}={InteriorAreaDecomposer.Fmt(total)}㎡{(ok ? "≦" : ">")}{limText}㎡.....{(ok ? "OK" : "NG")}");
                compResults.Add(new { Name = name, Code = code, PieceNumbers = numbers, AreasM2 = areas, TotalM2 = total, Ok = ok, SumText = sumText.Replace("\r", "\n"), Pieces = pieceOut });
            }

            var review = new List<string> { header };
            if (!string.IsNullOrWhiteSpace(article)) review.Add(article);
            review.AddRange(checkLines);
            if (!string.IsNullOrWhiteSpace(appComp)) review.Add($"本層申請區劃為{appComp}.....OK");
            // 沒有位置的總和式放進檢討文字中
            var unplaced = sumBlocks.Where(b => b.Key == null).Select(b => b.Value).ToList();
            var reviewFull = new List<string>(unplaced.SelectMany(u => u.Split('\r')));
            reviewFull.AddRange(review);

            IdType? reviewId = null;
            int pieceNotes = 0, sumNotes = 0, linesDrawn = 0;
            if (place)
            {
                using (var trans = TransactionHelper.Begin(doc, "建立防火區劃檢討文字"))
                {
                    trans.Start();
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    var labelType = ResolveTextNoteType(doc, parameters["labelTextNoteTypeId"]?.Value<IdType>(),
                        parameters["labelTextNoteTypeName"]?.Value<string>() ?? parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    double paper = view.Scale / 1000.0;

                    foreach (var sl in splitJobs)
                    {
                        var dc = IrDrawLine(doc, view, sl[0], sl[1], sl[2], sl[3]);
                        if (dc != null) { IrApplyLineStyle(doc, dc, splitStyle, warnings); linesDrawn++; }
                    }
                    double maxX = double.MinValue, maxY = double.MinValue;
                    foreach (var kv in drawJobs)
                    {
                        var p = kv.Value;
                        foreach (var v in p.Vertices) { maxX = Math.Max(maxX, v[0]); maxY = Math.Max(maxY, v[1]); }
                        if (annotate)
                        {
                            string t = $"{InteriorAreaDecomposer.CircledNumber(kv.Key)}\r{p.Formula}㎡";
                            IrCreateText(doc, view, M2Ft(p.Cx, p.Cy), t, labelType.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                            pieceNotes++;
                        }
                        if (drawEdges)
                        {
                            foreach (var le in p.LabelEdges)
                            {
                                double mx = (le[0] + le[2]) / 2, my = (le[1] + le[3]) / 2;
                                double dx = le[2] - le[0], dy = le[3] - le[1];
                                double len = Math.Sqrt(dx * dx + dy * dy);
                                if (len < 1e-6) continue;
                                double ang = Math.Atan2(dy, dx);
                                while (ang > Math.PI / 2 + 1e-9) ang -= Math.PI;
                                while (ang <= -Math.PI / 2 + 1e-9) ang += Math.PI;
                                double nx = -dy / len, ny = dx / len;
                                if ((p.Cx - mx) * nx + (p.Cy - my) * ny < 0) { nx = -nx; ny = -ny; }
                                IrCreateText(doc, view, M2Ft(mx + nx * 2.5 * paper, my + ny * 2.5 * paper),
                                    InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(le[4])), labelType.Id, ang,
                                    HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                                pieceNotes++;
                            }
                        }
                    }
                    foreach (var sb in sumBlocks.Where(b => b.Key != null))
                    {
                        IrCreateText(doc, view, M2Ft(sb.Key[0], sb.Key[1] - 8 * paper), sb.Value, labelType.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Top);
                        sumNotes++;
                    }
                    double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (maxX > double.MinValue ? maxX + 15 * paper : 0);
                    double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? (maxY > double.MinValue ? maxY : 0);
                    if (parameters["textX"] == null && maxX == double.MinValue)
                        warnings.Add("未指定 textX/textY 且無 Filled Region 可定位，檢討文字放在原點 (0,0)。");
                    reviewId = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", reviewFull), type.Id).Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view?.Id.GetIdValue(),
                LimitM2 = limit,
                Compartments = compResults,
                ReviewText = string.Join("\n", reviewFull),
                ReviewTextNoteId = reviewId,
                PieceTextNotesCreated = pieceNotes,
                SumTextNotesCreated = sumNotes,
                SplitLinesCreated = linesDrawn,
                Warnings = warnings
            };
        }

        #endregion

        #region 6. set_project_information

        private object SetProjectInformation(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var fields = parameters["fields"] as JObject;
            if (fields == null || !fields.Properties().Any()) throw new Exception("請提供 fields（參數名稱 → 值）");
            bool createMissing = parameters["createMissing"]?.Value<bool>() ?? true;
            bool useAliases = parameters["useBuiltInAliases"]?.Value<bool>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            ProjectInfo pi = doc.ProjectInformation;
            var aliases = new Dictionary<string, BuiltInParameter>(StringComparer.OrdinalIgnoreCase)
            {
                { "起造人", BuiltInParameter.CLIENT_NAME },
                { "Owner", BuiltInParameter.CLIENT_NAME },
                { "ClientName", BuiltInParameter.CLIENT_NAME },
                { "申請位置", BuiltInParameter.PROJECT_ADDRESS },
                { "Address", BuiltInParameter.PROJECT_ADDRESS },
            };

            Func<string, Parameter> find = name =>
            {
                if (useAliases && aliases.TryGetValue(name, out var bip)) return pi.get_Parameter(bip);
                return pi.LookupParameter(name);
            };

            var missing = fields.Properties().Select(p => p.Name).Where(nm => find(nm) == null).ToList();
            var results = new List<object>();

            if (dryRun)
            {
                foreach (var p in fields.Properties())
                {
                    var prm = find(p.Name);
                    results.Add(new
                    {
                        Field = p.Name,
                        Parameter = prm?.Definition?.Name,
                        Current = prm == null ? null : (prm.StorageType == StorageType.String ? prm.AsString() : prm.AsValueString()),
                        NewValue = p.Value?.ToString(),
                        Status = prm == null ? (createMissing ? "缺少，將建立 Project Parameter（文字）" : "缺少，不會建立") : (prm.IsReadOnly ? "唯讀，無法寫入" : "將寫入")
                    });
                }
                return new { DryRun = true, Missing = missing, Results = results };
            }

            var created = new List<string>();
            var notCreated = new List<string>();
            using (var trans = TransactionHelper.Begin(doc, "寫入專案資訊"))
            {
                trans.Start();
                if (missing.Count > 0 && createMissing)
                {
                    created = CreateProjectInfoTextParameters(doc, missing, notCreated);
                    doc.Regenerate();
                }
                foreach (var p in fields.Properties())
                {
                    string val = p.Value?.Type == JTokenType.Null ? "" : p.Value?.ToString() ?? "";
                    var prm = find(p.Name);
                    if (prm == null) { results.Add(new { Field = p.Name, Success = false, Status = "參數不存在" + (createMissing ? "（建立失敗）" : "（createMissing=false）") }); continue; }
                    if (prm.IsReadOnly) { results.Add(new { Field = p.Name, Parameter = prm.Definition.Name, Success = false, Status = "唯讀" }); continue; }
                    bool ok;
                    switch (prm.StorageType)
                    {
                        case StorageType.String: ok = prm.Set(val); break;
                        case StorageType.Integer: ok = int.TryParse(val, out int iv) && prm.Set(iv); break;
                        case StorageType.Double: ok = prm.SetValueString(val); break;
                        default: ok = false; break;
                    }
                    results.Add(new { Field = p.Name, Parameter = prm.Definition.Name, Success = ok, Value = val, Status = ok ? "已寫入" : "寫入失敗（型別不符）" });
                }
                trans.Commit();
            }
            return new { CreatedParameters = created, FailedToCreate = notCreated, Results = results };
        }

        /// <summary>
        /// 以暫存共用參數檔建立文字型參數並以 Instance 綁定到 Project Information。
        /// 結束後還原使用者原本的共用參數檔設定並刪除暫存檔。須在 Transaction 內呼叫。
        /// </summary>
        private List<string> CreateProjectInfoTextParameters(Document doc, List<string> names, List<string> failed)
        {
            var created = new List<string>();
            var app = doc.Application;
            string original = app.SharedParametersFilename ?? string.Empty;
            string tmp = Path.Combine(Path.GetTempPath(), $"RevitMCP_ProjectInfo_{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(tmp,
                    "# This is a Revit shared parameter file.\r\n# Do not edit manually.\r\n*META\tVERSION\tMINVERSION\r\nMETA\t2\t1\r\n" +
                    "*GROUP\tID\tNAME\r\n*PARAM\tGUID\tNAME\tDATATYPE\tDATACATEGORY\tGROUP\tVISIBLE\tDESCRIPTION\tUSERMODIFIABLE\tHIDEWHENNOVALUE\r\n",
                    new UTF8Encoding(false));
                app.SharedParametersFilename = tmp;
                DefinitionFile defFile = app.OpenSharedParameterFile();
                if (defFile == null) throw new Exception("無法開啟暫存共用參數檔");
                DefinitionGroup grp = defFile.Groups.get_Item("RevitMCP_InteriorReview") ?? defFile.Groups.Create("RevitMCP_InteriorReview");

                var cats = new CategorySet();
                cats.Insert(Category.GetCategory(doc, BuiltInCategory.OST_ProjectInformation));
                var binding = app.Create.NewInstanceBinding(cats);

                foreach (var name in names)
                {
                    try
                    {
                        var opt = new ExternalDefinitionCreationOptions(name, SpecTypeId.String.Text) { Visible = true, UserModifiable = true };
                        var def = grp.Definitions.Create(opt);
                        bool ok = false;
#if REVIT2024_OR_GREATER
                        ok = doc.ParameterBindings.Insert(def, binding, GroupTypeId.IdentityData);
#else
                        ok = doc.ParameterBindings.Insert(def, binding, BuiltInParameterGroup.PG_IDENTITY_DATA);
#endif
                        if (ok) created.Add(name); else failed.Add(name);
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{name}: {ex.Message}");
                    }
                }
            }
            finally
            {
                try { app.SharedParametersFilename = original; } catch { }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            return created;
        }

        #endregion
    }
}
