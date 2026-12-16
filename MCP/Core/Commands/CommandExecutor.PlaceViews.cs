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
    public partial class CommandExecutor
    {
        /// <summary>
        /// 將模型視圖（剖面/立面/平面等）放置到圖紙上，沿圖紙水平等分排列於圖框範圍內。
        /// </summary>
        private object PlaceViewsOnSheet(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            IdType sheetIdVal = parameters["sheetId"]?.Value<IdType>() ?? 0;
            var viewIdsArr = parameters["viewIds"] as JArray;

            if (sheetIdVal == 0) throw new Exception("請提供 sheetId");
            if (viewIdsArr == null || viewIdsArr.Count == 0) throw new Exception("請提供 viewIds");

            ViewSheet sheet = doc.GetElement(sheetIdVal.ToElementId()) as ViewSheet;
            if (sheet == null) throw new Exception($"找不到圖紙 ID: {sheetIdVal}");

            // 圖框範圍（無圖框時退回圖紙輪廓）
            double minX, maxX, minY, maxY;
            var tb = new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType()
                .FirstOrDefault();
            BoundingBoxXYZ bb = tb?.get_BoundingBox(sheet);
            if (bb != null) { minX = bb.Min.X; maxX = bb.Max.X; minY = bb.Min.Y; maxY = bb.Max.Y; }
            else
            {
                BoundingBoxUV o = sheet.Outline;
                minX = o.Min.U; maxX = o.Max.U; minY = o.Min.V; maxY = o.Max.V;
            }

            int n = viewIdsArr.Count;
            double cy = (minY + maxY) / 2.0;
            var results = new List<object>();

            using (Transaction trans = TransactionHelper.Begin(doc, "放置視圖到圖紙"))
            {
                trans.Start();
                for (int i = 0; i < n; i++)
                {
                    IdType vid = viewIdsArr[i].Value<IdType>();
                    try
                    {
                        ElementId viewId = vid.ToElementId();
                        if (doc.GetElement(viewId) is ViewSchedule)
                        {
                            if (n != 1 || parameters["scheduleLeftMm"] == null || parameters["scheduleTopMm"] == null)
                                throw new Exception("明細表須逐張指定圖框左、上邊距（mm）。");
                            var existing = new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance))
                                .Cast<ScheduleSheetInstance>().FirstOrDefault(s => s.ScheduleId == viewId);
                            var point = new XYZ(minX + parameters["scheduleLeftMm"].Value<double>() / 304.8,
                                maxY - parameters["scheduleTopMm"].Value<double>() / 304.8, 0);
                            var instance = existing ?? ScheduleSheetInstance.Create(doc, sheet.Id, viewId, point);
                            if (existing != null) instance.Point = point;
                            results.Add(new { ViewId = vid, ScheduleInstanceId = instance.Id.GetIdValue(), Success = true });
                            continue;
                        }
                        if (!Viewport.CanAddViewToSheet(doc, sheet.Id, viewId))
                            throw new Exception("此視圖無法加入圖紙（可能已放置於其他圖紙）");
                        double cx = minX + (maxX - minX) * (i + 0.5) / n;
                        Viewport vp = Viewport.Create(doc, sheet.Id, viewId, new XYZ(cx, cy, 0));
                        results.Add(new { ViewId = vid, ViewportId = vp.Id.GetIdValue(), Success = true });
                    }
                    catch (Exception ex)
                    {
                        results.Add(new { ViewId = vid, Success = false, Error = ex.Message });
                    }
                }
                trans.Commit();
            }

            return new
            {
                SheetId = sheetIdVal,
                SheetNumber = sheet.SheetNumber,
                Results = results
            };
        }
    }
}
