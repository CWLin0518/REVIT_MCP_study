using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;

#nullable disable

namespace RevitMCP.Core
{
    /// <summary>
    /// 室裝審查圖說：面積分割幾何（純幾何，不開 Transaction）。
    ///
    /// 方法（domain/interior-review-area-calculation.md）：
    ///   1. 邊界 CurveLoop（Room 牆心 / Ceiling Sketch / Filled Region）轉成公尺座標的邊。
    ///   2. 弧段：優先以「兩條半徑」取代弧（得到扇形塊，π*r*r*θ/360）；
    ///      若半徑取代後面積對不上（圓心落在區域外等），退回「弦＋弓形」。
    ///   3. 以水平掃描線做梯形分割（even-odd，可處理內洞），相鄰且兩側邊共線的切片合併，
    ///      得到矩形 / 三角形 / 梯形。
    ///   4. 依主要邊方向嘗試多個旋轉角（含 +90°），取塊數最少、非矩形最少者。
    ///   5. 面積以「已四捨五入至 2 位的尺寸」計算，使計算式可被計算機驗算；同時回報精確面積。
    /// </summary>
    internal static class InteriorAreaDecomposer
    {
        internal const double FT_TO_M = 0.3048;
        private const double TOL = 1e-6;          // m
        private const double MERGE_TOL = 1e-5;    // m

        internal class BEdge
        {
            public double X0, Y0, X1, Y1;
            public bool IsArc;
            public double Cx, Cy, R, Theta; // Theta: 弧心角（rad，正值）
            public bool Ccw;                // 從 P0 到 P1 是否逆時針繞圓心
        }

        internal class AreaPiece
        {
            public string Shape;            // rectangle / triangle / trapezoid / sector / segment
            public int Sign = 1;            // -1 = 扣除
            public List<double[]> Vertices = new List<double[]>(); // m（模型座標）
            public Dictionary<string, double> Dimensions = new Dictionary<string, double>(); // m / deg（已取 2 位）
            public double ExactArea;        // m²（正值）
            public double RoundedArea;      // m²（以 2 位尺寸計算後取 2 位，正值）
            public string Expression;       // 例 12.00*8.50
            public double Cx, Cy;           // 標註位置（m）
            public double AngleRad;         // 分割座標系旋轉角（標註文字用）
            // 標註用邊（模型座標 m）：[x0,y0,x1,y1,lengthM]
            public List<double[]> LabelEdges = new List<double[]>();

            public string AreaText => Fmt(Sign * RoundedArea);
            public string Formula => (Sign < 0 ? "-" + WrapNeg(Expression) : Expression) + "=" + AreaText;

            private string WrapNeg(string expr) => Shape == "segment" ? "(" + expr + ")" : expr;
        }

        internal class DecompositionResult
        {
            public List<AreaPiece> Pieces = new List<AreaPiece>();
            public double ExactArea;        // m²
            public double RoundedTotal;     // m²
            public double SweepAngleDeg;
            public List<string> Warnings = new List<string>();
            public List<List<BEdge>> Loops = new List<List<BEdge>>(); // 原始邊界（m）
            // 分割線（非邊界）[x0,y0,x1,y1]（m），供繪圖
            public List<double[]> SplitLines = new List<double[]>();
        }

        internal static string Fmt(double v) => v.ToString("F2", CultureInfo.InvariantCulture);
        internal static double R2(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

        private static string FmtDeg(double deg)
        {
            double r = Math.Round(deg);
            return Math.Abs(deg - r) < 0.005 ? r.ToString("F0", CultureInfo.InvariantCulture) : Fmt(deg);
        }

        // ------------------------------------------------------------------
        // Revit Curve → BEdge（m）
        // ------------------------------------------------------------------
        internal static List<List<BEdge>> FromCurveLoops(IEnumerable<IEnumerable<Curve>> loops, List<string> warnings)
        {
            var result = new List<List<BEdge>>();
            foreach (var loop in loops)
            {
                var edges = new List<BEdge>();
                foreach (Curve c in loop)
                {
                    if (c == null) continue;
                    if (c is Arc arc)
                    {
                        if (!arc.IsBound)
                        {
                            // 完整圓：拆成兩個半圓
                            XYZ cc = arc.Center;
                            double r = arc.Radius;
                            bool ccw = arc.Normal.Z > 0;
                            XYZ xd = arc.XDirection;
                            double a0 = Math.Atan2(xd.Y, xd.X);
                            var p0 = new XYZ(cc.X + r * Math.Cos(a0), cc.Y + r * Math.Sin(a0), 0);
                            var p1 = new XYZ(cc.X - r * Math.Cos(a0), cc.Y - r * Math.Sin(a0), 0);
                            edges.Add(MakeArc(p0, p1, cc, r, Math.PI, ccw));
                            edges.Add(MakeArc(p1, p0, cc, r, Math.PI, ccw));
                            continue;
                        }
                        XYZ s = arc.GetEndPoint(0), e = arc.GetEndPoint(1);
                        double theta = arc.Length / arc.Radius;
                        edges.Add(MakeArc(s, e, arc.Center, arc.Radius, theta, arc.Normal.Z > 0));
                    }
                    else if (c is Line)
                    {
                        XYZ s = c.GetEndPoint(0), e = c.GetEndPoint(1);
                        edges.Add(new BEdge { X0 = s.X * FT_TO_M, Y0 = s.Y * FT_TO_M, X1 = e.X * FT_TO_M, Y1 = e.Y * FT_TO_M });
                    }
                    else
                    {
                        warnings?.Add($"非直線/圓弧邊界（{c.GetType().Name}）已以折線近似，面積可能有微小誤差。");
                        IList<XYZ> pts = c.Tessellate();
                        for (int i = 0; i + 1 < pts.Count; i++)
                            edges.Add(new BEdge { X0 = pts[i].X * FT_TO_M, Y0 = pts[i].Y * FT_TO_M, X1 = pts[i + 1].X * FT_TO_M, Y1 = pts[i + 1].Y * FT_TO_M });
                    }
                }
                edges = MergeCollinear(edges);
                if (edges.Count >= 2 || edges.Any(x => x.IsArc)) result.Add(edges);
            }
            return result;
        }

        private static BEdge MakeArc(XYZ s, XYZ e, XYZ c, double rFt, double theta, bool ccw)
        {
            return new BEdge
            {
                X0 = s.X * FT_TO_M, Y0 = s.Y * FT_TO_M, X1 = e.X * FT_TO_M, Y1 = e.Y * FT_TO_M,
                IsArc = true, Cx = c.X * FT_TO_M, Cy = c.Y * FT_TO_M, R = rFt * FT_TO_M, Theta = theta, Ccw = ccw
            };
        }

        private static List<BEdge> MergeCollinear(List<BEdge> edges)
        {
            if (edges.Count < 3) return edges;
            var list = new List<BEdge>(edges);
            bool changed = true;
            while (changed && list.Count > 3)
            {
                changed = false;
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    var b = list[(i + 1) % list.Count];
                    if (a.IsArc || b.IsArc) continue;
                    if (Math.Abs(a.X1 - b.X0) > 1e-4 || Math.Abs(a.Y1 - b.Y0) > 1e-4) continue;
                    double ax = a.X1 - a.X0, ay = a.Y1 - a.Y0, bx = b.X1 - b.X0, by = b.Y1 - b.Y0;
                    double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
                    if (la < TOL || lb < TOL) { /* 退化邊直接併入 */ }
                    else
                    {
                        double cross = (ax * by - ay * bx) / (la * lb);
                        double dot = (ax * bx + ay * by) / (la * lb);
                        if (Math.Abs(cross) > 1e-6 || dot < 0) continue;
                    }
                    var m = new BEdge { X0 = a.X0, Y0 = a.Y0, X1 = b.X1, Y1 = b.Y1 };
                    int j = (i + 1) % list.Count;
                    list[i] = m;
                    list.RemoveAt(j);
                    changed = true;
                    break;
                }
            }
            return list;
        }

        // ------------------------------------------------------------------
        // 面積（Green 定理，含弧段）
        // ------------------------------------------------------------------
        private static double ArcSegmentSigned(BEdge e)
        {
            double seg = 0.5 * e.R * e.R * (e.Theta - Math.Sin(e.Theta));
            return e.Ccw ? seg : -seg;
        }

        internal static double SignedArea(List<List<BEdge>> loops)
        {
            double a = 0;
            foreach (var loop in loops)
                foreach (var e in loop)
                {
                    a += 0.5 * (e.X0 * e.Y1 - e.X1 * e.Y0);
                    if (e.IsArc) a += ArcSegmentSigned(e);
                }
            return a;
        }

        // ------------------------------------------------------------------
        // 主程式
        // ------------------------------------------------------------------
        internal static DecompositionResult Decompose(List<List<BEdge>> loops, double? forcedAngleDeg)
        {
            var res = new DecompositionResult { Loops = loops };
            if (loops == null || loops.Count == 0)
            {
                res.Warnings.Add("沒有可用的邊界。");
                return res;
            }

            double signed = SignedArea(loops);
            double orient = signed >= 0 ? 1 : -1;
            res.ExactArea = Math.Abs(signed);

            // --- 弧段表示法：先全部用弦，逐一嘗試改用半徑（扇形） ---
            var arcs = new List<BEdge>();
            foreach (var loop in loops) foreach (var e in loop) if (e.IsArc) arcs.Add(e);
            var useRadii = new Dictionary<BEdge, int>(); // arc → sign（+1/-1），未列入 = 弦
            double tolA = 1e-4 + 1e-6 * res.ExactArea;

            if (arcs.Count > 0)
            {
                double chordAll = EvenOddArea(BuildSegments(loops, useRadii), 0);
                double segSum = arcs.Sum(a => orient * ArcSegmentSigned(a));
                if (Math.Abs(chordAll + segSum - res.ExactArea) > tolA * 10)
                    res.Warnings.Add($"弧段弦近似面積檢核差 {Fmt(chordAll + segSum - res.ExactArea)} ㎡，邊界可能自交或方向異常。");

                foreach (var arc in arcs)
                {
                    var trial = new Dictionary<BEdge, int>(useRadii) { [arc] = 1 };
                    double a1 = EvenOddArea(BuildSegments(loops, trial), 0);
                    double others = 0;
                    foreach (var o in arcs)
                    {
                        if (o == arc) continue;
                        if (useRadii.TryGetValue(o, out int sg)) others += sg * SectorArea(o);
                        else others += orient * ArcSegmentSigned(o);
                    }
                    double need = res.ExactArea - a1 - others;
                    double sector = SectorArea(arc);
                    if (Math.Abs(need - sector) < tolA) useRadii[arc] = 1;
                    else if (Math.Abs(need + sector) < tolA) useRadii[arc] = -1;
                }
            }

            // --- 候選掃描角 ---
            var candidates = new List<double>();
            if (forcedAngleDeg.HasValue)
            {
                candidates.Add(forcedAngleDeg.Value * Math.PI / 180.0);
            }
            else
            {
                var dirWeights = new List<KeyValuePair<double, double>>();
                foreach (var loop in loops)
                    foreach (var e in loop)
                    {
                        if (e.IsArc) continue;
                        double dx = e.X1 - e.X0, dy = e.Y1 - e.Y0;
                        double len = Math.Sqrt(dx * dx + dy * dy);
                        if (len < 1e-3) continue;
                        double ang = Math.Atan2(dy, dx);
                        ang = ((ang % (Math.PI / 2)) + Math.PI / 2) % (Math.PI / 2);
                        if (Math.Abs(ang - Math.PI / 2) < 1e-6) ang = 0;
                        int idx = dirWeights.FindIndex(k => AngleClose(k.Key, ang));
                        if (idx >= 0) dirWeights[idx] = new KeyValuePair<double, double>(dirWeights[idx].Key, dirWeights[idx].Value + len);
                        else dirWeights.Add(new KeyValuePair<double, double>(ang, len));
                    }
                candidates.Add(0);
                foreach (var kv in dirWeights.OrderByDescending(k => k.Value).Take(6))
                    if (!candidates.Any(c => AngleClose(c, kv.Key))) candidates.Add(kv.Key);
                foreach (var c in candidates.ToList()) candidates.Add(c + Math.PI / 2);
            }

            List<RawPiece> best = null;
            double bestAngle = 0;
            double bestScore = double.MaxValue;
            var segsModel = BuildSegments(loops, useRadii);
            foreach (double ang in candidates)
            {
                var pieces = Sweep(Rotate(segsModel, -ang));
                int nonRect = pieces.Count(p => Classify(p) != "rectangle");
                double score = pieces.Count * 10 + nonRect;
                if (score < bestScore - 1e-9)
                {
                    bestScore = score; best = pieces; bestAngle = ang;
                }
            }
            res.SweepAngleDeg = Math.Round(bestAngle * 180 / Math.PI, 4);

            // --- 多邊形塊 ---
            double cosA = Math.Cos(bestAngle), sinA = Math.Sin(bestAngle);
            Func<double, double, double[]> toModel = (x, y) => new[] { x * cosA - y * sinA, x * sinA + y * cosA };

            foreach (var p in best ?? new List<RawPiece>())
            {
                var piece = new AreaPiece { Shape = Classify(p), AngleRad = bestAngle };
                double h = p.Yt - p.Yb;
                double wb = p.Xrb - p.Xlb, wt = p.Xrt - p.Xlt;
                double h2 = R2(h);
                var corners = new List<double[]>
                {
                    toModel(p.Xlb, p.Yb), toModel(p.Xrb, p.Yb), toModel(p.Xrt, p.Yt), toModel(p.Xlt, p.Yt)
                };
                switch (piece.Shape)
                {
                    case "rectangle":
                    {
                        double w2 = R2(wb);
                        piece.Dimensions["width"] = w2; piece.Dimensions["height"] = h2;
                        piece.Expression = $"{Fmt(w2)}*{Fmt(h2)}";
                        piece.RoundedArea = R2(w2 * h2);
                        piece.ExactArea = wb * h;
                        piece.Vertices = corners;
                        piece.LabelEdges.Add(Edge(corners[0], corners[1], wb));
                        piece.LabelEdges.Add(Edge(corners[3], corners[0], h));
                        break;
                    }
                    case "triangle":
                    {
                        bool baseBottom = wb >= wt;
                        double b = baseBottom ? wb : wt;
                        double b2 = R2(b);
                        piece.Dimensions["base"] = b2; piece.Dimensions["height"] = h2;
                        piece.Expression = $"{Fmt(b2)}*{Fmt(h2)}/2";
                        piece.RoundedArea = R2(b2 * h2 / 2);
                        piece.ExactArea = b * h / 2;
                        piece.Vertices = baseBottom
                            ? new List<double[]> { corners[0], corners[1], toModel((p.Xlt + p.Xrt) / 2, p.Yt) }
                            : new List<double[]> { toModel((p.Xlb + p.Xrb) / 2, p.Yb), corners[2], corners[3] };
                        piece.LabelEdges.Add(baseBottom ? Edge(corners[0], corners[1], b) : Edge(corners[2], corners[3], b));
                        // 高：沿垂直方向的虛擬邊（文字位置用）
                        double hx = baseBottom ? (p.Xlt + p.Xrt) / 2 : (p.Xlb + p.Xrb) / 2;
                        piece.LabelEdges.Add(Edge(toModel(hx, p.Yt), toModel(hx, p.Yb), h));
                        break;
                    }
                    default: // trapezoid
                    {
                        double t2 = R2(wt), b2 = R2(wb);
                        piece.Dimensions["top"] = t2; piece.Dimensions["bottom"] = b2; piece.Dimensions["height"] = h2;
                        piece.Expression = $"({Fmt(t2)}+{Fmt(b2)})*{Fmt(h2)}/2";
                        piece.RoundedArea = R2((t2 + b2) * h2 / 2);
                        piece.ExactArea = (wt + wb) * h / 2;
                        piece.Vertices = corners;
                        piece.LabelEdges.Add(Edge(corners[0], corners[1], wb));
                        piece.LabelEdges.Add(Edge(corners[2], corners[3], wt));
                        double hx = (Math.Max(p.Xlb, p.Xlt) + Math.Min(p.Xrb, p.Xrt)) / 2;
                        piece.LabelEdges.Add(Edge(toModel(hx, p.Yt), toModel(hx, p.Yb), h));
                        break;
                    }
                }
                double cx = 0, cy = 0;
                foreach (var v in piece.Vertices) { cx += v[0]; cy += v[1]; }
                piece.Cx = cx / piece.Vertices.Count; piece.Cy = cy / piece.Vertices.Count;
                res.Pieces.Add(piece);
            }

            // --- 弧段塊 ---
            foreach (var arc in arcs)
            {
                double r2 = R2(arc.R);
                double deg = arc.Theta * 180 / Math.PI;
                string degText = FmtDeg(deg);
                double degUsed = double.Parse(degText, CultureInfo.InvariantCulture);
                var arcPts = ArcPoints(arc, 16);
                if (useRadii.TryGetValue(arc, out int sg))
                {
                    var piece = new AreaPiece { Shape = "sector", Sign = sg, AngleRad = 0 };
                    piece.Dimensions["radius"] = r2; piece.Dimensions["angleDeg"] = degUsed;
                    piece.Expression = $"π*{Fmt(r2)}*{Fmt(r2)}*{degText}/360";
                    piece.RoundedArea = R2(Math.PI * r2 * r2 * degUsed / 360);
                    piece.ExactArea = SectorArea(arc);
                    piece.Vertices.Add(new[] { arc.Cx, arc.Cy });
                    piece.Vertices.AddRange(arcPts);
                    var mid = arcPts[arcPts.Count / 2];
                    piece.Cx = arc.Cx + (mid[0] - arc.Cx) * 0.6; piece.Cy = arc.Cy + (mid[1] - arc.Cy) * 0.6;
                    piece.LabelEdges.Add(Edge(new[] { arc.Cx, arc.Cy }, new[] { arc.X0, arc.Y0 }, arc.R));
                    res.Pieces.Add(piece);
                }
                else
                {
                    double segSigned = orient * ArcSegmentSigned(arc);
                    double c = Math.Sqrt(Sq(arc.X1 - arc.X0) + Sq(arc.Y1 - arc.Y0));
                    double hh = Math.Abs(arc.R * Math.Cos(arc.Theta / 2));
                    double c2 = R2(c), hh2 = R2(hh);
                    bool major = arc.Theta > Math.PI + 1e-9;
                    var piece = new AreaPiece { Shape = "segment", Sign = segSigned >= 0 ? 1 : -1, AngleRad = 0 };
                    piece.Dimensions["radius"] = r2; piece.Dimensions["angleDeg"] = degUsed;
                    piece.Dimensions["chord"] = c2; piece.Dimensions["chordDistance"] = hh2;
                    piece.Expression = $"π*{Fmt(r2)}*{Fmt(r2)}*{degText}/360{(major ? "+" : "-")}{Fmt(c2)}*{Fmt(hh2)}/2";
                    double sec = Math.PI * r2 * r2 * degUsed / 360;
                    piece.RoundedArea = R2(major ? sec + c2 * hh2 / 2 : sec - c2 * hh2 / 2);
                    piece.ExactArea = Math.Abs(segSigned);
                    piece.Vertices.AddRange(arcPts);
                    var mid = arcPts[arcPts.Count / 2];
                    piece.Cx = (mid[0] + (arc.X0 + arc.X1) / 2) / 2; piece.Cy = (mid[1] + (arc.Y0 + arc.Y1) / 2) / 2;
                    piece.LabelEdges.Add(Edge(new[] { arc.X0, arc.Y0 }, new[] { arc.X1, arc.Y1 }, c));
                    res.Pieces.Add(piece);
                }
            }

            res.RoundedTotal = R2(res.Pieces.Sum(p => p.Sign * p.RoundedArea));
            double exactSum = res.Pieces.Sum(p => p.Sign * p.ExactArea);
            if (Math.Abs(exactSum - res.ExactArea) > 0.01)
                res.Warnings.Add($"分割塊精確面積合計 {Fmt(exactSum)} ㎡ 與邊界面積 {Fmt(res.ExactArea)} ㎡ 不符（差 {Fmt(exactSum - res.ExactArea)}），請檢查邊界是否自交或重疊。");
            else if (Math.Abs(res.RoundedTotal - res.ExactArea) >= 0.01)
                res.Warnings.Add($"以 2 位小數尺寸計算之合計 {Fmt(res.RoundedTotal)} ㎡ 與精確面積 {res.ExactArea.ToString("F4", CultureInfo.InvariantCulture)} ㎡ 差 ≧0.01㎡（繪製原則檢核項）。常見原因：牆心尺寸非整 cm、或含大半徑淺弧；請確認或手動調整分割。");

            res.SplitLines = ComputeSplitLines(loops, res.Pieces, useRadii);
            return res;
        }

        private static double Sq(double v) => v * v;
        private static double SectorArea(BEdge a) => 0.5 * a.R * a.R * a.Theta;
        private static bool AngleClose(double a, double b) => Math.Abs(a - b) < 1e-4 || Math.Abs(Math.Abs(a - b) - Math.PI / 2) < 1e-4;
        private static double[] Edge(double[] a, double[] b, double len) => new[] { a[0], a[1], b[0], b[1], len };

        internal static List<double[]> ArcPoints(BEdge arc, int n)
        {
            var pts = new List<double[]>();
            double a0 = Math.Atan2(arc.Y0 - arc.Cy, arc.X0 - arc.Cx);
            double dir = arc.Ccw ? 1 : -1;
            for (int i = 0; i <= n; i++)
            {
                double a = a0 + dir * arc.Theta * i / n;
                pts.Add(new[] { arc.Cx + arc.R * Math.Cos(a), arc.Cy + arc.R * Math.Sin(a) });
            }
            return pts;
        }

        // ------------------------------------------------------------------
        // 掃描線梯形分割
        // ------------------------------------------------------------------
        private class Seg { public double X0, Y0, X1, Y1; }

        private class RawPiece
        {
            public double Yb, Yt, Xlb, Xrb, Xlt, Xrt;
        }

        private static List<Seg> BuildSegments(List<List<BEdge>> loops, Dictionary<BEdge, int> useRadii)
        {
            var segs = new List<Seg>();
            foreach (var loop in loops)
                foreach (var e in loop)
                {
                    if (e.IsArc && useRadii.ContainsKey(e))
                    {
                        segs.Add(new Seg { X0 = e.X0, Y0 = e.Y0, X1 = e.Cx, Y1 = e.Cy });
                        segs.Add(new Seg { X0 = e.Cx, Y0 = e.Cy, X1 = e.X1, Y1 = e.Y1 });
                    }
                    else
                    {
                        segs.Add(new Seg { X0 = e.X0, Y0 = e.Y0, X1 = e.X1, Y1 = e.Y1 });
                    }
                }
            return segs.Where(s => Math.Abs(s.X1 - s.X0) > TOL || Math.Abs(s.Y1 - s.Y0) > TOL).ToList();
        }

        private static List<Seg> Rotate(List<Seg> segs, double ang)
        {
            double c = Math.Cos(ang), s = Math.Sin(ang);
            return segs.Select(g => new Seg
            {
                X0 = g.X0 * c - g.Y0 * s, Y0 = g.X0 * s + g.Y0 * c,
                X1 = g.X1 * c - g.Y1 * s, Y1 = g.X1 * s + g.Y1 * c
            }).ToList();
        }

        private static double EvenOddArea(List<Seg> segs, double ang)
        {
            return Sweep(Rotate(segs, -ang)).Sum(p => ((p.Xrb - p.Xlb) + (p.Xrt - p.Xlt)) * (p.Yt - p.Yb) / 2);
        }

        private static List<RawPiece> Sweep(List<Seg> segs)
        {
            var ys = new List<double>();
            foreach (var s in segs) { ys.Add(s.Y0); ys.Add(s.Y1); }
            ys.Sort();
            var uy = new List<double>();
            foreach (var y in ys) if (uy.Count == 0 || y - uy[uy.Count - 1] > MERGE_TOL) uy.Add(y);

            var pieces = new List<RawPiece>();
            var open = new List<RawPiece>();
            for (int k = 0; k + 1 < uy.Count; k++)
            {
                double ya = uy[k], yb = uy[k + 1];
                double ym = (ya + yb) / 2;
                var cross = new List<double[]>(); // [xAtMid, xAtA, xAtB]
                foreach (var s in segs)
                {
                    double lo = Math.Min(s.Y0, s.Y1), hi = Math.Max(s.Y0, s.Y1);
                    if (!(lo < ym && ym < hi)) continue;
                    Func<double, double> xAt = y => s.X0 + (s.X1 - s.X0) * (y - s.Y0) / (s.Y1 - s.Y0);
                    cross.Add(new[] { xAt(ym), xAt(ya), xAt(yb) });
                }
                cross.Sort((a, b) => a[0].CompareTo(b[0]));
                var next = new List<RawPiece>();
                for (int i = 0; i + 1 < cross.Count; i += 2)
                {
                    var l = cross[i]; var r = cross[i + 1];
                    if (r[0] - l[0] < TOL) continue;
                    var np = new RawPiece { Yb = ya, Yt = yb, Xlb = l[1], Xrb = r[1], Xlt = l[2], Xrt = r[2] };
                    // 合併：上一切片中頂邊相符且兩側斜率相同
                    RawPiece match = open.FirstOrDefault(o =>
                        Math.Abs(o.Yt - ya) < MERGE_TOL &&
                        Math.Abs(o.Xlt - np.Xlb) < MERGE_TOL && Math.Abs(o.Xrt - np.Xrb) < MERGE_TOL &&
                        SameSlope(o.Xlb, o.Xlt, o.Yt - o.Yb, np.Xlb, np.Xlt, np.Yt - np.Yb) &&
                        SameSlope(o.Xrb, o.Xrt, o.Yt - o.Yb, np.Xrb, np.Xrt, np.Yt - np.Yb));
                    if (match != null)
                    {
                        match.Yt = yb; match.Xlt = np.Xlt; match.Xrt = np.Xrt;
                        next.Add(match);
                    }
                    else
                    {
                        pieces.Add(np);
                        next.Add(np);
                    }
                }
                open = next;
            }
            return pieces;
        }

        private static bool SameSlope(double xb1, double xt1, double h1, double xb2, double xt2, double h2)
        {
            if (h1 < TOL || h2 < TOL) return false;
            return Math.Abs((xt1 - xb1) / h1 - (xt2 - xb2) / h2) < 1e-6;
        }

        private static string Classify(RawPiece p)
        {
            double wb = p.Xrb - p.Xlb, wt = p.Xrt - p.Xlt;
            bool leftV = Math.Abs(p.Xlt - p.Xlb) < MERGE_TOL * 10;
            bool rightV = Math.Abs(p.Xrt - p.Xrb) < MERGE_TOL * 10;
            if (leftV && rightV) return "rectangle";
            if (wb < MERGE_TOL * 10 || wt < MERGE_TOL * 10) return "triangle";
            return "trapezoid";
        }

        // ------------------------------------------------------------------
        // 分割線：塊邊扣除邊界與已畫線（共線區間相減），避免重疊 Detail Line
        // ------------------------------------------------------------------
        private static List<double[]> ComputeSplitLines(List<List<BEdge>> loops, List<AreaPiece> pieces, Dictionary<BEdge, int> useRadii)
        {
            var drawn = new List<double[]>();
            foreach (var loop in loops)
                foreach (var e in loop)
                    if (!e.IsArc) drawn.Add(new[] { e.X0, e.Y0, e.X1, e.Y1 });

            var result = new List<double[]>();
            var candidates = new List<double[]>();
            foreach (var p in pieces)
            {
                if (p.Shape == "sector")
                {
                    candidates.Add(new[] { p.Vertices[0][0], p.Vertices[0][1], p.Vertices[1][0], p.Vertices[1][1] });
                    var last = p.Vertices[p.Vertices.Count - 1];
                    candidates.Add(new[] { p.Vertices[0][0], p.Vertices[0][1], last[0], last[1] });
                    continue;
                }
                if (p.Shape == "segment")
                {
                    var f = p.Vertices[0]; var l = p.Vertices[p.Vertices.Count - 1];
                    candidates.Add(new[] { f[0], f[1], l[0], l[1] });
                    continue;
                }
                for (int i = 0; i < p.Vertices.Count; i++)
                {
                    var a = p.Vertices[i]; var b = p.Vertices[(i + 1) % p.Vertices.Count];
                    candidates.Add(new[] { a[0], a[1], b[0], b[1] });
                }
            }

            foreach (var c in candidates)
            {
                foreach (var part in Subtract(c, drawn))
                {
                    result.Add(part);
                    drawn.Add(part);
                }
            }
            return result;
        }

        private static List<double[]> Subtract(double[] s, List<double[]> drawn)
        {
            double dx = s[2] - s[0], dy = s[3] - s[1];
            double L = Math.Sqrt(dx * dx + dy * dy);
            var outList = new List<double[]>();
            if (L < 1e-4) return outList;
            double ux = dx / L, uy = dy / L;
            var covered = new List<double[]>();
            foreach (var d in drawn)
            {
                // 共線判斷：兩端點到 s 的距離
                double d0 = Math.Abs((d[0] - s[0]) * uy - (d[1] - s[1]) * ux);
                double d1 = Math.Abs((d[2] - s[0]) * uy - (d[3] - s[1]) * ux);
                if (d0 > 1e-4 || d1 > 1e-4) continue;
                double t0 = (d[0] - s[0]) * ux + (d[1] - s[1]) * uy;
                double t1 = (d[2] - s[0]) * ux + (d[3] - s[1]) * uy;
                double lo = Math.Max(0, Math.Min(t0, t1)), hi = Math.Min(L, Math.Max(t0, t1));
                if (hi - lo > 1e-6) covered.Add(new[] { lo, hi });
            }
            covered.Sort((a, b) => a[0].CompareTo(b[0]));
            double cur = 0;
            foreach (var iv in covered)
            {
                if (iv[0] - cur > 1e-3)
                    outList.Add(new[] { s[0] + ux * cur, s[1] + uy * cur, s[0] + ux * iv[0], s[1] + uy * iv[0] });
                cur = Math.Max(cur, iv[1]);
            }
            if (L - cur > 1e-3)
                outList.Add(new[] { s[0] + ux * cur, s[1] + uy * cur, s[2], s[3] });
            return outList;
        }

        // ------------------------------------------------------------------
        // 共用：圓圈編號 ①…㊿、ⓐ…ⓩ
        // ------------------------------------------------------------------
        internal static string CircledNumber(int n)
        {
            if (n >= 1 && n <= 20) return char.ConvertFromUtf32(0x2460 + n - 1);
            if (n >= 21 && n <= 35) return char.ConvertFromUtf32(0x3251 + n - 21);
            if (n >= 36 && n <= 50) return char.ConvertFromUtf32(0x32B1 + n - 36);
            return "(" + n.ToString(CultureInfo.InvariantCulture) + ")";
        }

        internal static string CircledLetter(int index0)
        {
            if (index0 >= 0 && index0 < 26) return char.ConvertFromUtf32(0x24D0 + index0);
            return "(" + index0.ToString(CultureInfo.InvariantCulture) + ")";
        }

        // ------------------------------------------------------------------
        // 共用：2D 點在多邊形內（even-odd，邊界以折線近似）
        // ------------------------------------------------------------------
        internal static List<List<double[]>> ToPolylines(List<List<BEdge>> loops)
        {
            var polys = new List<List<double[]>>();
            foreach (var loop in loops)
            {
                var pts = new List<double[]>();
                foreach (var e in loop)
                {
                    if (e.IsArc)
                    {
                        var ap = ArcPoints(e, 24);
                        for (int i = 0; i < ap.Count - 1; i++) pts.Add(ap[i]);
                    }
                    else pts.Add(new[] { e.X0, e.Y0 });
                }
                if (pts.Count >= 3) polys.Add(pts);
            }
            return polys;
        }

        internal static bool PointInPolygons(double x, double y, List<List<double[]>> polys)
        {
            bool inside = false;
            foreach (var poly in polys)
            {
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                {
                    double xi = poly[i][0], yi = poly[i][1], xj = poly[j][0], yj = poly[j][1];
                    if (((yi > y) != (yj > y)) && (x < (xj - xi) * (y - yi) / (yj - yi) + xi))
                        inside = !inside;
                }
            }
            return inside;
        }

        /// <summary>線段與多邊形邊界的交點參數 t（0~1）。</summary>
        internal static List<double> SegmentBoundaryIntersections(double x0, double y0, double x1, double y1, List<List<double[]>> polys)
        {
            var ts = new List<double>();
            double rx = x1 - x0, ry = y1 - y0;
            foreach (var poly in polys)
            {
                for (int i = 0; i < poly.Count; i++)
                {
                    var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                    double sx = b[0] - a[0], sy = b[1] - a[1];
                    double denom = rx * sy - ry * sx;
                    if (Math.Abs(denom) < 1e-12) continue;
                    double qx = a[0] - x0, qy = a[1] - y0;
                    double t = (qx * sy - qy * sx) / denom;
                    double u = (qx * ry - qy * rx) / denom;
                    if (t >= -1e-9 && t <= 1 + 1e-9 && u >= -1e-9 && u <= 1 + 1e-9) ts.Add(Math.Max(0, Math.Min(1, t)));
                }
            }
            ts.Sort();
            return ts;
        }
    }
}
