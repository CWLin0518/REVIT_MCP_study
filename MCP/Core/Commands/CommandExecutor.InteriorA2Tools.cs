using System;
using System.Collections.Generic;
using System.Linq;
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
    /// 室裝審查 A2 裝修後平面圖：
    /// create_partition_wall_review（隔間牆尺寸標記、數量計算）、
    /// tag_doors_windows_in_view（門窗標籤）、
    /// create_door_window_brief_schedules（D/W/DW 簡表）、
    /// create_scope_wall_legend（裝修範圍、隔間牆圖例表格）。
    /// </summary>
    public partial class CommandExecutor
    {
        #region 共用

        private const string A2_DEFAULT_STRIP = @"__Wall(Cut|Custom).*$";

        private static List<string> A2StrList(JToken t, params string[] defaults)
            => (t as JArray)?.Select(x => x.Value<string>()).Where(s => !string.IsNullOrEmpty(s)).ToList() ?? defaults.ToList();

        private static string A2NormalizeTypeName(string name, string stripRegex)
        {
            if (string.IsNullOrEmpty(name)) return name;
            if (string.IsNullOrEmpty(stripRegex)) return name;
            try { return Regex.Replace(name, stripRegex, "").Trim(); } catch { return name; }
        }

        private static bool A2KeywordMatch(string s, List<string> include, List<string> exclude)
        {
            s = s ?? "";
            if (exclude != null && exclude.Any(k => s.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)) return false;
            if (include == null || include.Count == 0) return true;
            return include.Any(k => s.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static Phase A2ViewPhase(Document doc, View view)
            => doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;

        /// <summary>視圖階段、視圖樓層中 `室裝申請範圍`=Yes 的房間多邊形（Finish 邊界）。</summary>
        private static List<IrRoomPoly> A2ApplicationRoomPolys(Document doc, ViewPlan vp, string roomParam, out List<Room> rooms)
        {
            Phase ph = A2ViewPhase(doc, vp);
            rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.Area > 0 && r.LevelId == vp.GenLevel.Id && (ph == null || IrRoomPhaseId(r) == ph.Id) && IrYesNo(r, roomParam)).ToList();
            return rooms.Select(IrRoomPolygon).Where(p => p != null).ToList();
        }

        private static bool A2InAnyPoly(double xm, double ym, List<IrRoomPoly> polys)
            => polys.Any(p => xm >= p.MinX && xm <= p.MaxX && ym >= p.MinY && ym <= p.MaxY && InteriorAreaDecomposer.PointInPolygons(xm, ym, p.P));

        /// <summary>取得或建立 Lines 子類別線型（只在缺少時建立，不修改既有線型）。</summary>
        internal static GraphicsStyle IrEnsureLineStyle(Document doc, string name, Color color, int weight, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            Category lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            foreach (Category sub in lines.SubCategories)
                if (sub.Name == name) return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
            try
            {
                Category created = doc.Settings.Categories.NewSubcategory(lines, name);
                created.LineColor = color;
                created.SetLineWeight(weight, GraphicsStyleType.Projection);
                warnings?.Add($"已建立線型「{name}」（RGB {color.Red},{color.Green},{color.Blue}，線寬 {weight}）");
                return created.GetGraphicsStyle(GraphicsStyleType.Projection);
            }
            catch (Exception ex)
            {
                warnings?.Add($"無法建立線型「{name}」：{ex.Message}");
                return null;
            }
        }

        private static string A2WallTypeDescription(WallType wt, string normalizedName)
        {
            string d = wt?.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString();
            return string.IsNullOrWhiteSpace(d) ? normalizedName : d.Trim();
        }

        #endregion

        #region create_partition_wall_review

        private object CreatePartitionWallReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            if (!(view is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定裝修後樓層平面視圖（ViewPlan）");
            Level level = vp.GenLevel;
            Phase phase = A2ViewPhase(doc, view);

            var include = A2StrList(parameters["includeTypeKeywords"], "隔間");
            var exclude = A2StrList(parameters["excludeTypeKeywords"]);
            var singleKw = A2StrList(parameters["singleSidedKeywords"], "單面", "面層", "吸音");
            string strip = parameters["typeNameStripRegex"]?.Value<string>() ?? A2_DEFAULT_STRIP;
            bool newOnly = parameters["newOnly"]?.Value<bool>() ?? true;
            bool restrict = parameters["restrictToApplicationRooms"]?.Value<bool>() ?? true;
            string roomParam = parameters["roomParameterName"]?.Value<string>() ?? "室裝申請範圍";
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool drawDims = parameters["drawDimensions"]?.Value<bool>() ?? true;
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            bool clearExisting = parameters["clearExisting"]?.Value<bool>() ?? true;
            double offPaperMm = parameters["dimensionOffsetMm"]?.Value<double>() ?? 4;
            string dimTypeName = parameters["dimensionTypeName"]?.Value<string>();
            string marker = parameters["marker"]?.Value<string>() ?? "室裝_隔間牆尺寸";
            string groupName = parameters["groupName"]?.Value<string>() ?? $"{level.Name}_隔間牆數量計算";
            string titlePrefix = parameters["titlePrefix"]?.Value<string>() ?? level.Name;

            List<IrRoomPoly> appPolys = restrict ? A2ApplicationRoomPolys(doc, vp, roomParam, out _) : null;
            if (restrict && appPolys.Count == 0) warnings.Add($"視圖階段中沒有 `{roomParam}`=Yes 的房間，未套用申請範圍篩選");

            var walls = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>()
                .Where(w => w.LevelId == level.Id && w.WallType.Kind != WallKind.Curtain).ToList();

            var picked = new List<(Wall W, string TypeKey, WallType WT, Curve C, double LenM, double HM, bool Single)>();
            var skippedTypes = new Dictionary<string, int>();
            foreach (var w in walls)
            {
                string norm = A2NormalizeTypeName(w.WallType.Name, strip);
                if (!A2KeywordMatch(norm, include, exclude)) { skippedTypes[norm] = (skippedTypes.TryGetValue(norm, out var c0) ? c0 : 0) + 1; continue; }
                if (newOnly && phase != null && w.CreatedPhaseId != phase.Id) continue;
                if (!(w.Location is LocationCurve lc)) continue;
                Curve c = lc.Curve;
                if (restrict && appPolys.Count > 0)
                {
                    XYZ mid = c.Evaluate(0.5, true);
                    XYZ d = c.ComputeDerivatives(0.5, true).BasisX.Normalize();
                    XYZ n = new XYZ(-d.Y, d.X, 0);
                    double off = w.Width / 2 + 0.15 * IR_M_TO_FT;
                    XYZ a = mid + n * off, b = mid - n * off;
                    if (!A2InAnyPoly(a.X * 0.3048, a.Y * 0.3048, appPolys) && !A2InAnyPoly(b.X * 0.3048, b.Y * 0.3048, appPolys)) continue;
                }
                double lenM = InteriorAreaDecomposer.R2(c.Length * 0.3048);
                double hFt = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0;
                double hM = InteriorAreaDecomposer.R2(hFt * 0.3048);
                bool single = singleKw.Any(k => norm.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                picked.Add((w, norm, w.WallType, c, lenM, hM, single));
            }

            // 計算式：同 Type 依高度分列
            var lines = new List<string> { $"{titlePrefix} 隔間牆數量計算：".Trim() };
            var typeResults = new List<object>();
            double grand = 0;
            foreach (var tg in picked.GroupBy(p => p.TypeKey).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                string desc = A2WallTypeDescription(tg.First().WT, tg.Key);
                lines.Add($"{desc}：");
                double typeTotal = 0;
                foreach (var hg in tg.GroupBy(p => p.HM).OrderBy(g => g.Key))
                {
                    var terms = hg.Select(p => p.LenM).ToList();
                    double sumLen = InteriorAreaDecomposer.R2(terms.Sum());
                    double area = InteriorAreaDecomposer.R2(sumLen * hg.Key);
                    bool single = hg.First().Single;
                    double result = single ? area : InteriorAreaDecomposer.R2(area * 2);
                    string lenExpr = terms.Count == 1 ? InteriorAreaDecomposer.Fmt(terms[0]) : "(" + string.Join("+", terms.Select(InteriorAreaDecomposer.Fmt)) + ")";
                    lines.Add(single
                        ? $"{lenExpr}*{InteriorAreaDecomposer.Fmt(hg.Key)}={InteriorAreaDecomposer.Fmt(area)}㎡"
                        : $"{lenExpr}*{InteriorAreaDecomposer.Fmt(hg.Key)}={InteriorAreaDecomposer.Fmt(area)}㎡*2={InteriorAreaDecomposer.Fmt(result)}㎡");
                    typeTotal += result;
                }
                typeTotal = InteriorAreaDecomposer.R2(typeTotal);
                lines.Add($"合計：{InteriorAreaDecomposer.Fmt(typeTotal)}㎡");
                grand += typeTotal;
                typeResults.Add(new
                {
                    Type = tg.Key,
                    Description = desc,
                    WallCount = tg.Count(),
                    SingleSided = tg.First().Single,
                    TotalM2 = typeTotal,
                    Walls = tg.Select(p => new { WallId = p.W.Id.GetIdValue(), LengthM = p.LenM, HeightM = p.HM }).ToList()
                });
            }
            if (picked.Count == 0) warnings.Add("找不到符合條件的隔間牆（檢查 includeTypeKeywords／newOnly／申請範圍）");

            int dimCount = 0; IdType? groupId = null; int deleted = 0;
            if (!dryRun && picked.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "隔間牆尺寸標記、數量計算"))
                {
                    trans.Start();
                    if (clearExisting)
                    {
                        var old = new FilteredElementCollector(doc, view.Id).OfClass(typeof(CurveElement)).Where(e => HasMarker(e, marker)).Select(e => e.Id).ToList();
                        var oldGt = new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Where(g => g.Name == groupName).Select(g => g.Id).ToList();
                        if (old.Count + oldGt.Count > 0) { doc.Delete(old.Concat(oldGt).ToList()); deleted = old.Count; }
                    }
                    DimensionType dimType = null;
                    if (!string.IsNullOrWhiteSpace(dimTypeName))
                    {
                        dimType = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                            .Where(t => t.StyleType == DimensionStyleType.Linear)
                            .FirstOrDefault(t => t.Name == dimTypeName) ?? new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                            .FirstOrDefault(t => t.Name.IndexOf(dimTypeName, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (dimType == null) warnings.Add($"找不到標註類型「{dimTypeName}」，使用預設");
                    }
                    GraphicsStyle invisible = TryFindExistingInvisibleLineStyle(doc);
                    double offFt = offPaperMm / 304.8 * view.Scale;
                    if (drawDims)
                    {
                        foreach (var p in picked)
                        {
                            if (!(p.C is Line ln)) { warnings.Add($"牆 {p.W.Id.GetIdValue()} 為弧牆，未自動標註"); continue; }
                            try
                            {
                                XYZ a = new XYZ(ln.GetEndPoint(0).X, ln.GetEndPoint(0).Y, 0), b = new XYZ(ln.GetEndPoint(1).X, ln.GetEndPoint(1).Y, 0);
                                DetailCurve dc = doc.Create.NewDetailCurve(view, Line.CreateBound(a, b));
                                if (invisible != null) dc.LineStyle = invisible;
                                SetMarker(dc, $"{marker}; WallId={p.W.Id.GetIdValue()}");
                                var refs = new ReferenceArray();
                                refs.Append(dc.GeometryCurve.GetEndPointReference(0));
                                refs.Append(dc.GeometryCurve.GetEndPointReference(1));
                                XYZ dir = (b - a).Normalize(); XYZ n = new XYZ(-dir.Y, dir.X, 0);
                                double o = p.W.Width / 2 + offFt;
                                Line dl = Line.CreateBound(a + n * o, b + n * o);
                                Dimension dim = dimType != null ? doc.Create.NewDimension(view, dl, refs, dimType) : doc.Create.NewDimension(view, dl, refs);
                                if (dim != null) dimCount++;
                            }
                            catch (Exception ex) { warnings.Add($"牆 {p.W.Id.GetIdValue()} 標註失敗：{ex.Message}"); }
                        }
                    }
                    if (place)
                    {
                        var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                        double tx, ty;
                        if (parameters["textX"] != null && parameters["textY"] != null)
                        { tx = parameters["textX"].Value<double>() / 1000.0; ty = parameters["textY"].Value<double>() / 1000.0; }
                        else
                        {
                            var pts = picked.SelectMany(p => new[] { p.C.GetEndPoint(0), p.C.GetEndPoint(1) }).ToList();
                            tx = pts.Max(q => q.X) * 0.3048 + 10 * view.Scale / 1000.0;
                            ty = pts.Max(q => q.Y) * 0.3048;
                        }
                        var note = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", lines), type.Id);
                        Autodesk.Revit.DB.Group g = doc.Create.NewGroup(new List<ElementId> { note.Id });
                        try { g.GroupType.Name = groupName; } catch { warnings.Add($"Group 名稱「{groupName}」已存在"); }
                        groupId = g.Id.GetIdValue();
                    }
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                DryRun = dryRun,
                Phase = phase?.Name,
                WallCount = picked.Count,
                GrandTotalM2 = InteriorAreaDecomposer.R2(grand),
                Types = typeResults,
                SkippedTypesByKeyword = skippedTypes.OrderByDescending(k => k.Value).Select(k => $"{k.Key} ×{k.Value}").ToList(),
                ReviewText = string.Join("\n", lines),
                DimensionCount = dimCount,
                DeletedOldDetailLines = deleted,
                GroupId = groupId,
                Warnings = warnings
            };
        }

        #endregion

        #region tag_doors_windows_in_view

        private object TagDoorsWindowsInView(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            if (!(view is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定樓層平面視圖（ViewPlan）");
            Phase phase = A2ViewPhase(doc, view);
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool skipTagged = parameters["skipTagged"]?.Value<bool>() ?? true;
            bool restrict = parameters["restrictToApplicationRooms"]?.Value<bool>() ?? true;
            string roomParam = parameters["roomParameterName"]?.Value<string>() ?? "室裝申請範圍";
            double offPaperMm = parameters["offsetMm"]?.Value<double>() ?? 5;
            var prefixes = A2StrList(parameters["validPrefixes"], "DW", "D", "W");
            var cats = A2StrList(parameters["categories"], "Doors", "Windows");

            var targets = new List<(BuiltInCategory Cat, BuiltInCategory TagCat, string TagName)>();
            if (cats.Any(c => c.Equals("Doors", StringComparison.OrdinalIgnoreCase))) targets.Add((BuiltInCategory.OST_Doors, BuiltInCategory.OST_DoorTags, parameters["doorTagTypeName"]?.Value<string>()));
            if (cats.Any(c => c.Equals("Windows", StringComparison.OrdinalIgnoreCase))) targets.Add((BuiltInCategory.OST_Windows, BuiltInCategory.OST_WindowTags, parameters["windowTagTypeName"]?.Value<string>()));

            var tagged = new HashSet<ElementId>();
            if (skipTagged)
                foreach (IndependentTag t in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)))
                    foreach (var id in t.GetTaggedLocalElementIds()) tagged.Add(id);

            var appRoomIds = new HashSet<ElementId>();
            if (restrict) { A2ApplicationRoomPolys(doc, vp, roomParam, out var rs); foreach (var r in rs) appRoomIds.Add(r.Id); }

            var plan = new List<(FamilyInstance FI, ElementId TagType, XYZ Pt, string Mark)>();
            var report = new List<object>();
            var badMarks = new List<string>();
            int alreadyTagged = 0, outOfScope = 0;
            foreach (var tg in targets)
            {
                var tagTypes = new FilteredElementCollector(doc).OfCategory(tg.TagCat).WhereElementIsElementType().Cast<FamilySymbol>().ToList();
                FamilySymbol tagType = null;
                if (!string.IsNullOrWhiteSpace(tg.TagName))
                    tagType = tagTypes.FirstOrDefault(s => $"{s.FamilyName}: {s.Name}" == tg.TagName || s.Name == tg.TagName)
                           ?? tagTypes.FirstOrDefault(s => $"{s.FamilyName}: {s.Name}".IndexOf(tg.TagName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (tagType == null)
                {
                    ElementId def = doc.GetDefaultFamilyTypeId(new ElementId(tg.TagCat));
                    tagType = (def != null && def != ElementId.InvalidElementId ? doc.GetElement(def) as FamilySymbol : null) ?? tagTypes.FirstOrDefault();
                }
                if (tagType == null) { warnings.Add($"專案中沒有 {tg.TagCat} 標籤族群，請先載入"); continue; }

                int count = 0;
                foreach (FamilyInstance fi in new FilteredElementCollector(doc, view.Id).OfCategory(tg.Cat).WhereElementIsNotElementType().OfType<FamilyInstance>())
                {
                    string mark = doc.GetElement(fi.GetTypeId())?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "";
                    if (string.IsNullOrWhiteSpace(mark) || !prefixes.Any(p => Regex.IsMatch(mark, "^" + Regex.Escape(p) + @"\d")))
                        badMarks.Add($"{fi.Id.GetIdValue()} {fi.Symbol?.FamilyName}: {fi.Symbol?.Name} → Type Mark「{mark}」");
                    if (tagged.Contains(fi.Id)) { alreadyTagged++; continue; }
                    if (restrict && appRoomIds.Count > 0 && phase != null)
                    {
                        Room fr = null, to = null;
                        try { fr = fi.get_FromRoom(phase); } catch { }
                        try { to = fi.get_ToRoom(phase); } catch { }
                        if (!(fr != null && appRoomIds.Contains(fr.Id)) && !(to != null && appRoomIds.Contains(to.Id))) { outOfScope++; continue; }
                    }
                    if (!(fi.Location is LocationPoint lp)) continue;
                    XYZ f = fi.FacingOrientation; f = new XYZ(f.X, f.Y, 0);
                    f = f.IsZeroLength() ? XYZ.BasisY : f.Normalize();
                    double hw = (fi.Host as Wall)?.Width ?? 0.5;
                    XYZ pt = new XYZ(lp.Point.X, lp.Point.Y, 0) - f * (hw / 2 + offPaperMm / 304.8 * view.Scale);
                    plan.Add((fi, tagType.Id, pt, mark));
                    count++;
                }
                report.Add(new { Category = tg.Cat.ToString(), TagType = $"{tagType.FamilyName}: {tagType.Name}", ToTag = count });
            }

            int created = 0;
            if (!dryRun && plan.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "門窗標籤"))
                {
                    trans.Start();
                    foreach (var p in plan)
                    {
                        try
                        {
                            var sym = doc.GetElement(p.TagType) as FamilySymbol;
                            if (sym != null && !sym.IsActive) sym.Activate();
                            IndependentTag.Create(doc, p.TagType, view.Id, new Reference(p.FI), false, TagOrientation.Horizontal, p.Pt);
                            created++;
                        }
                        catch (Exception ex) { warnings.Add($"{p.FI.Id.GetIdValue()} 標籤失敗：{ex.Message}"); }
                    }
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                DryRun = dryRun,
                Categories = report,
                ToTagCount = plan.Count,
                CreatedCount = created,
                AlreadyTagged = alreadyTagged,
                OutOfApplicationScope = outOfScope,
                Marks = plan.GroupBy(p => p.Mark).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} ×{g.Count()}").ToList(),
                InvalidTypeMarks = badMarks.Distinct().Take(50).ToList(),
                Warnings = warnings
            };
        }

        #endregion

        #region create_door_window_brief_schedules

        private static SchedulableField A2FindField(ScheduleDefinition def, Document doc, BuiltInParameter bip, params string[] names)
        {
            var fields = def.GetSchedulableFields();
            var byId = fields.FirstOrDefault(f => f.ParameterId != null && f.ParameterId.GetIdValue() == (IdType)(int)bip);
            if (byId != null) return byId;
            return fields.FirstOrDefault(f => names.Contains(f.GetName(doc)));
        }

        private object CreateDoorWindowBriefSchedules(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            string levelName = parameters["levelName"]?.Value<string>() ?? throw new Exception("請提供 levelName");
            Level level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == levelName)
                          ?? throw new Exception($"找不到樓層 {levelName}");
            Phase phase = null;
            string phaseName = parameters["phaseName"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(phaseName)) phase = IrFindPhase(doc, phaseName);
            var prefixes = A2StrList(parameters["prefixes"], "D", "W", "DW");
            string descParam = parameters["descriptionParameterName"]?.Value<string>();
            string namePattern = parameters["namePattern"]?.Value<string>() ?? "{level}_門窗簡表_{prefix}";
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool replaceExisting = parameters["replaceExisting"]?.Value<bool>() ?? true;
            string h1 = parameters["markHeading"]?.Value<string>() ?? "編號";
            string h2 = parameters["descriptionHeading"]?.Value<string>() ?? "說明";

            // 以「最長前綴優先」判斷每樘的前綴（DW 先於 D）
            var ordered = prefixes.OrderByDescending(p => p.Length).ToList();
            Func<string, string> prefixOf = m => ordered.FirstOrDefault(p => Regex.IsMatch(m ?? "", "^" + Regex.Escape(p) + @"\d"));

            var plan = new List<(BuiltInCategory Cat, string Prefix, List<string> Marks)>();
            var missingDesc = new List<string>();
            foreach (var cat in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows })
            {
                var inst = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType().OfType<FamilyInstance>()
                    .Where(fi => fi.LevelId == level.Id && (phase == null || fi.GetPhaseStatus(phase.Id) == ElementOnPhaseStatus.New || fi.GetPhaseStatus(phase.Id) == ElementOnPhaseStatus.Existing)).ToList();
                foreach (var g in inst.GroupBy(fi => doc.GetElement(fi.GetTypeId())?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "")
                                       .GroupBy(g => prefixOf(g.Key)).Where(pg => pg.Key != null))
                {
                    plan.Add((cat, g.Key, g.Select(x => x.Key).OrderBy(k => k, StringComparer.Ordinal).ToList()));
                    foreach (var mg in g)
                    {
                        Element t = doc.GetElement(mg.First().GetTypeId());
                        string d = string.IsNullOrWhiteSpace(descParam) ? t?.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString() : t?.LookupParameter(descParam)?.AsString();
                        if (string.IsNullOrWhiteSpace(d)) missingDesc.Add($"{mg.Key}（{(t as FamilySymbol)?.FamilyName}: {t?.Name}）");
                    }
                }
            }
            plan = plan.OrderBy(p => prefixes.IndexOf(p.Prefix)).ThenBy(p => p.Cat.ToString()).ToList();
            bool multiCat(string pre) => plan.Count(x => x.Prefix == pre) > 1;

            var created = new List<object>();
            if (!dryRun && plan.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "門窗簡表"))
                {
                    trans.Start();
                    foreach (var p in plan)
                    {
                        string name = namePattern.Replace("{level}", level.Name).Replace("{prefix}", p.Prefix) + (multiCat(p.Prefix) ? (p.Cat == BuiltInCategory.OST_Doors ? "_門" : "_窗") : "");
                        var exist = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().FirstOrDefault(v => v.Name == name);
                        if (exist != null)
                        {
                            if (replaceExisting) doc.Delete(exist.Id);
                            else { warnings.Add($"明細表「{name}」已存在，略過"); continue; }
                        }
                        ViewSchedule vs = ViewSchedule.CreateSchedule(doc, new ElementId(p.Cat));
                        vs.Name = name;
                        if (phase != null) vs.get_Parameter(BuiltInParameter.VIEW_PHASE)?.Set(phase.Id);
                        var def = vs.Definition;
                        def.IsItemized = false;
                        var fMark = A2FindField(def, doc, BuiltInParameter.ALL_MODEL_TYPE_MARK, "Type Mark", "類型標記");
                        var fDesc = string.IsNullOrWhiteSpace(descParam)
                            ? A2FindField(def, doc, BuiltInParameter.ALL_MODEL_DESCRIPTION, "Description", "描述")
                            : def.GetSchedulableFields().FirstOrDefault(f => f.GetName(doc) == descParam);
                        var fLevel = A2FindField(def, doc, BuiltInParameter.FAMILY_LEVEL_PARAM, "Level", "樓層");
                        if (fMark == null) throw new Exception("明細表找不到 Type Mark 欄位");
                        var sfMark = def.AddField(fMark); sfMark.ColumnHeading = h1;
                        if (fDesc != null) { var sfDesc = def.AddField(fDesc); sfDesc.ColumnHeading = h2; }
                        else warnings.Add($"{name}：找不到說明欄位「{descParam ?? "Description"}」");
                        def.AddFilter(new ScheduleFilter(sfMark.FieldId, ScheduleFilterType.BeginsWith, p.Prefix));
                        foreach (var longer in prefixes.Where(x => x.Length > p.Prefix.Length && x.StartsWith(p.Prefix)))
                            def.AddFilter(new ScheduleFilter(sfMark.FieldId, ScheduleFilterType.NotBeginsWith, longer));
                        if (fLevel != null)
                        {
                            var sfLevel = def.AddField(fLevel); sfLevel.IsHidden = true;
                            def.AddFilter(new ScheduleFilter(sfLevel.FieldId, ScheduleFilterType.Equal, level.Id));
                        }
                        else warnings.Add($"{name}：找不到 Level 欄位，未依樓層篩選");
                        def.AddSortGroupField(new ScheduleSortGroupField(sfMark.FieldId, ScheduleSortOrder.Ascending));
                        created.Add(new { ScheduleId = vs.Id.GetIdValue(), Name = name, Category = p.Cat.ToString(), p.Prefix, p.Marks });
                    }
                    trans.Commit();
                }
            }

            return new
            {
                Level = level.Name,
                Phase = phase?.Name,
                DryRun = dryRun,
                Planned = plan.Select(p => new { Category = p.Cat.ToString(), p.Prefix, p.Marks }).ToList(),
                Created = created,
                MissingDescription = missingDesc.Distinct().ToList(),
                Warnings = warnings
            };
        }

        #endregion

        #region create_scope_wall_legend

        private object CreateScopeWallLegend(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View plan = ResolveViewOrActive(doc, parameters);
            if (!(plan is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定裝修後樓層平面視圖（ViewPlan）");
            Phase phase = A2ViewPhase(doc, plan);
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            string legendName = parameters["legendName"]?.Value<string>() ?? $"圖例_隔間牆_{vp.GenLevel.Name}";
            string seedName = parameters["seedLegendName"]?.Value<string>();
            var include = A2StrList(parameters["includeTypeKeywords"], "隔間");
            var exclude = A2StrList(parameters["excludeTypeKeywords"]);
            string strip = parameters["typeNameStripRegex"]?.Value<string>() ?? A2_DEFAULT_STRIP;
            string inName = parameters["applicationRegionTypeName"]?.Value<string>() ?? "室裝_申請範圍";
            string outName = parameters["nonApplicationRegionTypeName"]?.Value<string>() ?? "室裝_非申請範圍";
            string inText = parameters["applicationText"]?.Value<string>() ?? "本案申請範圍";
            string outText = parameters["nonApplicationText"]?.Value<string>() ?? "非本案申請範圍";
            double colW1 = parameters["symbolColumnMm"]?.Value<double>() ?? 30;
            double colW2 = parameters["textColumnMm"]?.Value<double>() ?? 110;
            double rowH = parameters["rowHeightMm"]?.Value<double>() ?? 12;
            int scale = parameters["scale"]?.Value<int>() ?? plan.Scale;

            // 列：申請範圍 → 非申請範圍 → 原有牆 → 新設牆
            var rows = new List<(string Kind, ElementId TypeId, string Text)>();
            var frTypes = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            var frIn = frTypes.FirstOrDefault(t => t.Name == inName);
            var frOut = frTypes.FirstOrDefault(t => t.Name == outName);
            if (frIn != null) rows.Add(("Region", frIn.Id, inText)); else warnings.Add($"找不到 Filled Region Type「{inName}」");
            if (frOut != null) rows.Add(("Region", frOut.Id, outText)); else warnings.Add($"找不到 Filled Region Type「{outName}」");

            var walls = new FilteredElementCollector(doc, plan.Id).OfClass(typeof(Wall)).Cast<Wall>()
                .Where(w => w.LevelId == vp.GenLevel.Id && w.WallType.Kind != WallKind.Curtain).ToList();
            var wallRows = walls.Select(w => new { W = w, Norm = A2NormalizeTypeName(w.WallType.Name, strip), IsNew = phase != null && w.CreatedPhaseId == phase.Id })
                .Where(x => A2KeywordMatch(x.Norm, include, exclude))
                .GroupBy(x => (x.Norm, x.IsNew))
                .OrderBy(g => g.Key.IsNew).ThenBy(g => g.Key.Norm, StringComparer.Ordinal)
                .Select(g =>
                {
                    // 取未經後綴的原 Type（若存在）作圖塊來源
                    WallType wt = g.Select(x => x.W.WallType).FirstOrDefault(t => t.Name == g.Key.Norm) ?? g.First().W.WallType;
                    string d = A2WallTypeDescription(wt, g.Key.Norm);
                    string pre = g.Key.IsNew ? "新設" : "原有";
                    return (Kind: "Wall", TypeId: wt.Id, Text: d.StartsWith("新設") || d.StartsWith("原有") ? d : pre + d);
                }).ToList();
            rows.AddRange(wallRows);

            IdType? legendId = null; int componentCount = 0;
            if (!dryRun && rows.Count > 0)
            {
                var legends = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.ViewType == ViewType.Legend && !v.IsTemplate).ToList();
                if (legends.Count == 0) throw new Exception("專案中沒有任何 Legend 視圖可複製（Revit API 無法憑空建立 Legend）");
                // 圖塊來源：任一既有 Legend Component
                Element seedComp = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_LegendComponents).WhereElementIsNotElementType().FirstOrDefault();
                if (seedComp == null && wallRows.Count > 0) warnings.Add("專案中沒有任何 Legend Component，牆圖塊需人工放置（Legend Component）");

                using (var trans = TransactionHelper.Begin(doc, "裝修範圍、隔間牆圖例"))
                {
                    trans.Start();
                    View legend = legends.FirstOrDefault(v => v.Name == legendName);
                    if (legend != null)
                    {
                        var own = A2LegendContentIds(doc, legend);
                        if (own.Count > 0) doc.Delete(own);
                    }
                    else
                    {
                        View seed = (!string.IsNullOrWhiteSpace(seedName) ? legends.FirstOrDefault(v => v.Name == seedName) : null)
                                    ?? legends.OrderBy(v => new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType().GetElementCount()).First();
                        legend = doc.GetElement(seed.Duplicate(ViewDuplicateOption.Duplicate)) as View;
                        legend.Name = legendName;
                        // ViewDuplicateOption.Duplicate 不複製內容；不可刪除視圖自有的內部元素（會使視圖失效）
                    }
                    try { legend.Scale = scale; } catch { }
                    double k = legend.Scale / 304.8; // 紙面 mm → ft
                    double w1 = colW1 * k, w2 = colW2 * k, h = rowH * k;
                    int n = rows.Count + 1;
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    Action<XYZ, XYZ> line = (a, b) => doc.Create.NewDetailCurve(legend, Line.CreateBound(a, b));
                    // 表格線
                    for (int i = 0; i <= n; i++) line(new XYZ(0, -i * h, 0), new XYZ(w1 + w2, -i * h, 0));
                    foreach (double x in new[] { 0, w1, w1 + w2 }) line(new XYZ(x, 0, 0), new XYZ(x, -n * h, 0));
                    IrCreateText(doc, legend, new XYZ(w1 / 2, -h / 2, 0), "圖例", type.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                    IrCreateText(doc, legend, new XYZ(w1 + w2 / 2, -h / 2, 0), "說　明", type.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);

                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        double yc = -(i + 1.5) * h;
                        double sw = w1 * 0.7, sh = h * 0.5;
                        if (r.Kind == "Region")
                        {
                            var loop = CurveLoop.Create(new List<Curve>
                            {
                                Line.CreateBound(new XYZ((w1 - sw) / 2, yc - sh / 2, 0), new XYZ((w1 + sw) / 2, yc - sh / 2, 0)),
                                Line.CreateBound(new XYZ((w1 + sw) / 2, yc - sh / 2, 0), new XYZ((w1 + sw) / 2, yc + sh / 2, 0)),
                                Line.CreateBound(new XYZ((w1 + sw) / 2, yc + sh / 2, 0), new XYZ((w1 - sw) / 2, yc + sh / 2, 0)),
                                Line.CreateBound(new XYZ((w1 - sw) / 2, yc + sh / 2, 0), new XYZ((w1 - sw) / 2, yc - sh / 2, 0))
                            });
                            FilledRegion.Create(doc, r.TypeId, legend.Id, new List<CurveLoop> { loop });
                        }
                        else if (seedComp != null)
                        {
                            try
                            {
                                var ids = ElementTransformUtils.CopyElements(doc.GetElement(seedComp.OwnerViewId) as View, new List<ElementId> { seedComp.Id }, legend, Transform.Identity, new CopyPasteOptions());
                                Element comp = doc.GetElement(ids.First());
                                comp.get_Parameter(BuiltInParameter.LEGEND_COMPONENT)?.Set(r.TypeId);
                                A2SetLegendPlanView(comp);
                                comp.get_Parameter(BuiltInParameter.LEGEND_COMPONENT_LENGTH)?.Set(sw);
                                doc.Regenerate();
                                var bb = comp.get_BoundingBox(legend);
                                if (bb != null)
                                {
                                    XYZ c = (bb.Min + bb.Max) / 2;
                                    ElementTransformUtils.MoveElement(doc, comp.Id, new XYZ(w1 / 2 - c.X, yc - c.Y, 0));
                                }
                                componentCount++;
                            }
                            catch (Exception ex) { warnings.Add($"牆圖塊「{r.Text}」建立失敗：{ex.Message}"); }
                        }
                        IrCreateText(doc, legend, new XYZ(w1 + 2 * k, yc, 0), r.Text, type.Id, 0, HorizontalTextAlignment.Left, VerticalTextAlignment.Middle);
                    }
                    legendId = legend.Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                PlanViewId = plan.Id.GetIdValue(),
                LegendName = legendName,
                LegendId = legendId,
                DryRun = dryRun,
                Rows = rows.Select(r => new { r.Kind, TypeId = r.TypeId.GetIdValue(), TypeName = doc.GetElement(r.TypeId)?.Name, r.Text }).ToList(),
                WallComponentCount = componentCount,
                Warnings = warnings
            };
        }

        /// <summary>Legend 中可清除的繪製內容（線、文字、填充、尺寸、圖例元件、標籤、註解符號），不含視圖內部元素。</summary>
        private static List<ElementId> A2LegendContentIds(Document doc, View legend)
        {
            var cats = new HashSet<long>
            {
                (long)BuiltInCategory.OST_LegendComponents, (long)BuiltInCategory.OST_GenericAnnotation,
                (long)BuiltInCategory.OST_DetailComponents, (long)BuiltInCategory.OST_TextNotes,
                (long)BuiltInCategory.OST_Lines, (long)BuiltInCategory.OST_Dimensions
            };
            return new FilteredElementCollector(doc, legend.Id).WhereElementIsNotElementType()
                .Where(e => e.OwnerViewId == legend.Id && e.Category != null &&
                            (e is CurveElement || e is TextNote || e is FilledRegion || e is Dimension || cats.Contains((long)e.Category.Id.GetIdValue())))
                .Select(e => e.Id).ToList();
        }

        /// <summary>Legend Component 的視圖方向設為平面（值因版本/語系不同，逐一嘗試並以顯示字串確認）。</summary>
        private static void A2SetLegendPlanView(Element comp)
        {
            Parameter p = comp.get_Parameter(BuiltInParameter.LEGEND_COMPONENT_VIEW);
            if (p == null || p.IsReadOnly) return;
            foreach (int v in new[] { -8, -7, -9, -6, -10, -5, -11, -4, -12, -3, -2, -1 })
            {
                try
                {
                    if (!p.Set(v)) continue;
                    string s = p.AsValueString() ?? "";
                    if (s.IndexOf("Plan", StringComparison.OrdinalIgnoreCase) >= 0 || s.Contains("平面")) return;
                }
                catch { }
            }
            try { p.Set(-8); } catch { }
        }

        #endregion
    }
}
