using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ADDIN.Commands.DxfChecking;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands
{
    public sealed class DfTkFlatDiffLocation
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double GapMm { get; set; }
        public string Category { get; set; }
        public string Label { get; set; }
        public string Detail { get; set; }
    }

    public sealed class DfTkFlatLoop2D
    {
        public bool IsOuter { get; set; }
        public double PerimeterMm { get; set; }
        public double CircleRadiusMm { get; set; }
        internal List<DxfEdge> Edges { get; } = new List<DxfEdge>();
        internal DxfBox Bounds { get; set; }
        internal DxfPoint Centroid { get; set; }
    }

    public sealed class DfTkFlatPattern2D
    {
        public bool Valid { get; set; }
        public string Label { get; set; }
        public string Error { get; set; }
        internal List<DfTkFlatLoop2D> Loops { get; } = new List<DfTkFlatLoop2D>();

        internal DxfFileResult ToDxfFileResult()
        {
            var file = new DxfFileResult
            {
                RelativeName = string.IsNullOrWhiteSpace(Label) ? "Flat" : Label,
                SourcePath = string.IsNullOrWhiteSpace(Label) ? "Flat" : Label
            };
            foreach (DfTkFlatLoop2D loop in Loops)
            {
                if (loop != null && loop.Edges.Count > 0)
                    file.Edges.AddRange(loop.Edges);
            }
            file.GeometryCount = file.Edges.Count;
            return file;
        }
    }

    public sealed class DfTkFlatComparison
    {
        public bool Available { get; set; }
        public bool HasVisualDifference { get; set; }
        public double MaxGapMm { get; set; }
        public double MaxOuterGapMm { get; set; }
        public double MaxInnerGapMm { get; set; }
        public string StatusNote { get; set; }
        public string AlignmentNote { get; set; }
        internal DxfFileResult DfFile { get; set; }
        internal DxfFileResult TkFile { get; set; }
        internal DxfPartComparison Overlay { get; set; }
        public List<DfTkFlatDiffLocation> DiffLocations { get; } = new List<DfTkFlatDiffLocation>();

        internal IEnumerable<KeyValuePair<DxfPoint, string>> ToMarkerPairs()
        {
            foreach (DfTkFlatDiffLocation loc in DiffLocations)
            {
                if (loc == null) continue;
                yield return new KeyValuePair<DxfPoint, string>(new DxfPoint(loc.X, loc.Y), loc.Label ?? "Khác");
            }
        }
    }

    internal static class DfTkFlatPatternOverlay
    {
        private const double DiffToleranceMm = 0.1;
        private const double MetersToMm = 1000.0;

        internal static DfTkFlatPattern2D ExtractFromPlanarFace(Face2 face, string label)
        {
            var pattern = new DfTkFlatPattern2D { Label = label ?? "Flat" };
            if (face == null)
            {
                pattern.Error = "Không có mặt phẳng trải";
                return pattern;
            }

            try
            {
                Surface surface = face.GetSurface() as Surface;
                if (surface == null || !surface.IsPlane())
                {
                    pattern.Error = "Mặt lớn nhất không phải mặt phẳng";
                    return pattern;
                }

                double[] planeParams = surface.PlaneParams as double[];
                if (planeParams == null || planeParams.Length < 6)
                {
                    pattern.Error = "Không đọc được tham số mặt phẳng";
                    return pattern;
                }

                Vec3 n = new Vec3(planeParams[0], planeParams[1], planeParams[2]).Normalized();
                if (n.Length < 1e-9)
                {
                    pattern.Error = "Pháp tuyến mặt phẳng không hợp lệ";
                    return pattern;
                }

                Vec3 origin = new Vec3(planeParams[3], planeParams[4], planeParams[5]);
                Vec3 refAxis = Math.Abs(n.X) < 0.85 ? new Vec3(1, 0, 0) : new Vec3(0, 1, 0);
                Vec3 u = (refAxis - n * refAxis.Dot(n)).Normalized();
                Vec3 v = n.Cross(u).Normalized();

                object[] loopsObj = face.GetLoops() as object[];
                if (loopsObj == null || loopsObj.Length == 0)
                {
                    pattern.Error = "Mặt phẳng không có biên dạng";
                    return pattern;
                }

                int handleIndex = 1;
                foreach (object loopObj in loopsObj)
                {
                    Loop2 loop = loopObj as Loop2;
                    if (loop == null) continue;

                    object[] edgesObj = loop.GetEdges() as object[];
                    if (edgesObj == null || edgesObj.Length == 0) continue;

                    bool isOuter = loop.IsOuter();
                    string layer = isOuter ? "OUTER" : "INNER";
                    var loop2d = new DfTkFlatLoop2D { IsOuter = isOuter };
                    double totalPerimeter = 0;
                    bool allCircular = true;
                    double circleRadiusSum = 0;
                    int circleCount = 0;

                    foreach (object edgeObj in edgesObj)
                    {
                        Edge edge = edgeObj as Edge;
                        if (edge == null) continue;

                        double edgeLenMm;
                        bool edgeIsCircle;
                        double edgeRadiusMm;
                        List<DxfEdge> extracted = ExtractEdge2D(
                            edge, origin, u, v, layer, ref handleIndex,
                            out edgeLenMm, out edgeIsCircle, out edgeRadiusMm);

                        if (extracted.Count > 0)
                            loop2d.Edges.AddRange(extracted);

                        totalPerimeter += edgeLenMm;
                        if (edgeIsCircle)
                        {
                            circleRadiusSum += edgeRadiusMm;
                            circleCount++;
                        }
                        else
                        {
                            allCircular = false;
                        }
                    }

                    if (loop2d.Edges.Count == 0) continue;

                    loop2d.PerimeterMm = totalPerimeter;
                    if (allCircular && circleCount > 0)
                        loop2d.CircleRadiusMm = circleRadiusSum / circleCount;

                    FinalizeLoopMetrics(loop2d);
                    pattern.Loops.Add(loop2d);
                }

                if (pattern.Loops.Count == 0 || !pattern.Loops.Any(l => l.Edges.Count > 0))
                {
                    pattern.Error = "Không trích xuất được cạnh 2D";
                    return pattern;
                }

                CanonicalizePattern(pattern);
                pattern.Valid = true;
                return pattern;
            }
            catch (Exception ex)
            {
                pattern.Error = ex.Message;
                return pattern;
            }
        }

        internal static DfTkFlatComparison Compare(DfTkFlatPattern2D df, DfTkFlatPattern2D tk)
        {
            var result = new DfTkFlatComparison();
            if (df == null || !df.Valid || tk == null || !tk.Valid)
            {
                result.Available = false;
                result.StatusNote = "Chưa đủ dữ liệu biên dạng trải 2D";
                return result;
            }

            DxfFileResult dfFile = df.ToDxfFileResult();
            DxfFileResult tkFile = tk.ToDxfFileResult();
            if (dfFile.Edges.Count == 0 || tkFile.Edges.Count == 0)
            {
                result.Available = false;
                result.StatusNote = "Biên dạng 2D trống";
                return result;
            }

            var dfGeom = BuildAnalysisData(df);
            var tkGeom = BuildAnalysisData(tk);
            if (dfGeom.OuterSegments.Count == 0 || tkGeom.OuterSegments.Count == 0)
            {
                result.Available = false;
                result.StatusNote = "Không có biên ngoài để căn chỉnh";
                return result;
            }

            AlignmentScore best = FindBestAlignment(dfGeom, tkGeom);
            DxfTransform tkToDf = best.Transform;

            // Compute exact bidirectional outer boundary differences
            List<DxfPoint> tkOuterSamplesT = TransformPoints(tkGeom.OuterSamples, tkToDf);
            List<Segment2D> tkOuterSegsT = TransformSegments(tkGeom.OuterSegments, tkToDf);

            double maxOuterGap = 0;
            double sumOuterGap = 0;
            int outerGapCount = 0;
            DxfPoint worstOuterDf = new DxfPoint();
            DxfPoint worstOuterTk = new DxfPoint();
            var outerOutliers = new List<OuterOutlier>();

            foreach (DxfPoint pDf in dfGeom.OuterSamples)
            {
                DxfPoint nearestTk;
                double d = NearestDistanceToSegments(pDf, tkOuterSegsT, out nearestTk);
                sumOuterGap += d;
                outerGapCount++;
                if (d > maxOuterGap)
                {
                    maxOuterGap = d;
                    worstOuterDf = pDf;
                    worstOuterTk = nearestTk;
                }
                if (d > DiffToleranceMm)
                    outerOutliers.Add(new OuterOutlier { PointDf = pDf, PointTk = nearestTk, Gap = d });
            }

            foreach (DxfPoint pTk in tkOuterSamplesT)
            {
                DxfPoint nearestDf;
                double d = NearestDistanceToSegments(pTk, dfGeom.OuterSegments, out nearestDf);
                sumOuterGap += d;
                outerGapCount++;
                if (d > maxOuterGap)
                {
                    maxOuterGap = d;
                    worstOuterDf = nearestDf;
                    worstOuterTk = pTk;
                }
                if (d > DiffToleranceMm)
                    outerOutliers.Add(new OuterOutlier { PointDf = nearestDf, PointTk = pTk, Gap = d });
            }

            double meanOuterGap = outerGapCount > 0 ? sumOuterGap / outerGapCount : 0;

            // Compute exact inner loop matching & differences
            var tkInnerLoopsT = tkGeom.InnerLoops.Select(l => l.Transformed(tkToDf)).ToList();
            InnerDiffSummary innerSummary = AnalyzeInnerLoops(dfGeom.InnerLoops, tkInnerLoopsT);

            DxfBox dfOuterBox = DxfBox.From(dfGeom.OuterSamples);
            DxfBox tkOuterBoxT = DxfBox.From(tkOuterSamplesT);
            double outerClusterRadius = Math.Max(35.0, dfOuterBox.Size * 0.15);

            // Build clustered diff markers for the UI
            var locations = new List<DfTkFlatDiffLocation>();
            locations.AddRange(innerSummary.Locations);
            locations.AddRange(ClusterOuterOutliers(outerOutliers, outerClusterRadius, 5));
            locations = locations
                .OrderByDescending(l => l.GapMm)
                .Take(12)
                .ToList();

            double maxGap = Math.Max(maxOuterGap, innerSummary.MaxGap);
            bool hasDiff = maxGap > DiffToleranceMm || innerSummary.UnmatchedCount > 0;

            DxfPoint diffA = new DxfPoint();
            DxfPoint diffB = new DxfPoint();
            if (hasDiff)
            {
                if (innerSummary.HasPrimary && (innerSummary.MaxGap >= maxOuterGap || maxOuterGap <= DiffToleranceMm))
                {
                    diffA = innerSummary.WorstDf;
                    diffB = innerSummary.WorstTk;
                }
                else
                {
                    diffA = worstOuterDf;
                    diffB = worstOuterTk;
                }
            }

            double widthDiff = Math.Abs(dfOuterBox.Width - tkOuterBoxT.Width);
            double heightDiff = Math.Abs(dfOuterBox.Height - tkOuterBoxT.Height);
            double score = Math.Max(0.0, Math.Min(100.0, 100.0 * (1.0 - Math.Min(1.0, meanOuterGap / Math.Max(1.0, dfOuterBox.Size * 0.05)))));

            var overlay = new DxfPartComparison
            {
                First = dfFile,
                Second = tkFile,
                SecondToFirst = tkToDf,
                Score = score,
                MaxBoundaryGap = maxOuterGap,
                MeanBoundaryGap = meanOuterGap,
                MaxInnerGap = innerSummary.MaxGap,
                WidthDifference = widthDiff,
                HeightDifference = heightDiff,
                FirstOuterCount = dfGeom.OuterLoopCount,
                SecondOuterCount = tkGeom.OuterLoopCount,
                FirstInnerCount = dfGeom.InnerLoops.Count,
                SecondInnerCount = tkGeom.InnerLoops.Count,
                InternalDifferences = innerSummary.DifferingLoopCount,
                Exact = !hasDiff,
                DifferenceA = diffA,
                DifferenceB = diffB
            };

            string alignNote = DescribeAlignment(tkToDf);
            string statusNote;
            if (!hasDiff)
            {
                statusNote = "Khớp 2D (≤ 0,1 mm)";
            }
            else
            {
                string maxText = maxGap > 0.001
                    ? "Lệch tối đa " + maxGap.ToString("0.00", CultureInfo.InvariantCulture) + " mm"
                    : "Khác số lượng lỗ";
                statusNote = locations.Count > 1
                    ? maxText + " · " + locations.Count + " vị trí"
                    : maxText;
            }

            result.Available = true;
            result.HasVisualDifference = hasDiff;
            result.MaxGapMm = maxGap;
            result.MaxOuterGapMm = maxOuterGap;
            result.MaxInnerGapMm = innerSummary.MaxGap;
            result.StatusNote = statusNote;
            result.AlignmentNote = alignNote;
            result.DfFile = dfFile;
            result.TkFile = tkFile;
            result.Overlay = overlay;
            result.DiffLocations.AddRange(locations);
            return result;
        }

        // Pure helper for unit testing and synthetic 2D pattern construction
        internal static DfTkFlatPattern2D BuildFromLoops(string label, IEnumerable<DfTkFlatLoop2D> loops, bool canonicalize = true)
        {
            var pattern = new DfTkFlatPattern2D { Label = label ?? "Flat" };
            if (loops != null)
            {
                foreach (DfTkFlatLoop2D loop in loops)
                {
                    if (loop == null || loop.Edges.Count == 0) continue;
                    FinalizeLoopMetrics(loop);
                    pattern.Loops.Add(loop);
                }
            }
            if (pattern.Loops.Count > 0)
            {
                if (canonicalize) CanonicalizePattern(pattern);
                pattern.Valid = true;
            }
            return pattern;
        }

        internal static DxfEdge CreateLineEdge(DxfPoint a, DxfPoint b, string layer, string handle)
        {
            double len = a.Distance(b);
            DxfPoint d = b - a;
            return new DxfEdge
            {
                Type = "LINE",
                OriginalType = "LINE",
                Handle = handle,
                Layer = layer,
                Space = "MODEL",
                Start = a,
                End = b,
                Length = len,
                Evaluate = t => new DxfPoint(a.X + d.X * t, a.Y + d.Y * t),
                Bounds = DxfBox.From(new[] { a, b })
            };
        }

        internal static DxfEdge CreateArcEdge(DxfPoint center, double radius, double startAngle, double sweep, bool closed, string layer, string handle)
        {
            DxfPoint start = new DxfPoint(center.X + radius * Math.Cos(startAngle), center.Y + radius * Math.Sin(startAngle));
            DxfPoint end = closed ? start : new DxfPoint(center.X + radius * Math.Cos(startAngle + sweep), center.Y + radius * Math.Sin(startAngle + sweep));
            var edge = new DxfEdge
            {
                Type = closed ? "CIRCLE" : "ARC",
                OriginalType = closed ? "CIRCLE" : "ARC",
                Handle = handle,
                Layer = layer,
                Space = "MODEL",
                Closed = closed,
                EntityClosed = closed,
                Center = center,
                Radius = radius,
                StartAngle = startAngle,
                Sweep = sweep,
                Start = start,
                End = end,
                Length = Math.Abs(sweep) * radius,
                Evaluate = t =>
                {
                    double ang = startAngle + sweep * t;
                    return new DxfPoint(center.X + radius * Math.Cos(ang), center.Y + radius * Math.Sin(ang));
                }
            };
            edge.Bounds = DxfBox.From(edge.Preview);
            return edge;
        }

        private static List<DxfEdge> ExtractEdge2D(
            Edge edge,
            Vec3 origin,
            Vec3 u,
            Vec3 v,
            string layer,
            ref int handleIndex,
            out double lengthMm,
            out bool isCircle,
            out double radiusMm)
        {
            var output = new List<DxfEdge>();
            lengthMm = 0;
            isCircle = false;
            radiusMm = 0;

            Curve curve = null;
            CurveParamData cp = null;
            try
            {
                curve = edge.GetCurve() as Curve;
                cp = edge.GetCurveParams3();
            }
            catch
            {
                return output;
            }

            if (curve == null || cp == null)
                return output;

            double uMin = cp.UMinValue;
            double uMax = cp.UMaxValue;
            try
            {
                lengthMm = Math.Abs(curve.GetLength3(uMin, uMax)) * MetersToMm;
            }
            catch
            {
                lengthMm = 0;
            }

            DxfPoint pStart;
            DxfPoint pEnd;
            bool hasStart = TryProjectArray(cp.StartPoint as double[], origin, u, v, out pStart);
            bool hasEnd = TryProjectArray(cp.EndPoint as double[], origin, u, v, out pEnd);

            if (curve.IsLine())
            {
                if (hasStart && hasEnd && pStart.Distance(pEnd) > 1e-4)
                {
                    if (lengthMm <= 0) lengthMm = pStart.Distance(pEnd);
                    output.Add(CreateLineEdge(pStart, pEnd, layer, "E" + (handleIndex++)));
                }
                return output;
            }

            if (curve.IsCircle())
            {
                double[] cparams = curve.CircleParams as double[];
                if (cparams != null && cparams.Length >= 7)
                {
                    Vec3 center3D = new Vec3(cparams[0], cparams[1], cparams[2]);
                    DxfPoint center = Project(center3D, origin, u, v);
                    double rMeters = Math.Abs(cparams[6]);
                    double r = rMeters * MetersToMm;
                    if (r > 1e-4)
                    {
                        isCircle = true;
                        radiusMm = r;
                        double fullCircumference = 2.0 * Math.PI * r;
                        bool isFullCircle = !hasStart || !hasEnd
                            || (pStart.Distance(pEnd) <= Math.Max(0.02, r * 1e-3) && (lengthMm <= 0 || lengthMm >= fullCircumference * 0.92));

                        if (isFullCircle)
                        {
                            if (lengthMm <= 0) lengthMm = fullCircumference;
                            output.Add(CreateArcEdge(center, r, 0.0, 2.0 * Math.PI, true, layer, "E" + (handleIndex++)));
                            return output;
                        }

                        double aStart = Math.Atan2(pStart.Y - center.Y, pStart.X - center.X);
                        double aEnd = Math.Atan2(pEnd.Y - center.Y, pEnd.X - center.X);
                        double sweep = ResolveCircularArcSweep(
                            edge, curve, cp, center3D, center, rMeters, r,
                            pStart, pEnd, aStart, aEnd, lengthMm, origin, u, v);

                        if (Math.Abs(sweep) > 1e-5)
                        {
                            lengthMm = Math.Abs(sweep) * r;
                            output.Add(CreateArcEdge(center, r, aStart, sweep, false, layer, "E" + (handleIndex++)));
                            return output;
                        }
                    }
                }
            }

            // General curve (spline / ellipse / intersection curve): tessellate in the matching parameter space
            int steps = Math.Max(12, Math.Min(96, (int)Math.Ceiling(Math.Max(1.0, lengthMm) / 1.5)));
            var pts = SampleGeneralEdge2D(edge, curve, uMin, uMax, pStart, pEnd, hasStart, hasEnd, steps, origin, u, v);

            if (pts.Count < 2 && hasStart && hasEnd)
            {
                pts.Clear();
                pts.Add(pStart);
                pts.Add(pEnd);
            }

            double polyLen = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                double segLen = pts[i - 1].Distance(pts[i]);
                if (segLen <= 1e-4) continue;
                polyLen += segLen;
                output.Add(CreateLineEdge(pts[i - 1], pts[i], layer, "E" + (handleIndex++)));
            }
            if (lengthMm <= 0) lengthMm = polyLen;
            return output;
        }

        private static double ResolveCircularArcSweep(
            Edge edge,
            Curve curve,
            CurveParamData cp,
            Vec3 center3D,
            DxfPoint center,
            double rMeters,
            double rMm,
            DxfPoint pStart,
            DxfPoint pEnd,
            double aStart,
            double aEnd,
            double lengthMm,
            Vec3 origin,
            Vec3 u,
            Vec3 v)
        {
            double ccw = NormalizePositiveAngle(aEnd - aStart);
            double cw = ccw - 2.0 * Math.PI;

            // Tier 1: Topological check against the trimmed Edge (parameterization-independent).
            // The true arc midpoint lies on the trimmed edge (distance ~0), while the complementary
            // arc midpoint clamps to an endpoint with a large distance (works for 90°, 180°, 270°, etc.).
            double midAngCcw = aStart + ccw * 0.5;
            double midAngCw = aStart + cw * 0.5;
            Vec3 midCcw3D = center3D + u * (rMeters * Math.Cos(midAngCcw)) + v * (rMeters * Math.Sin(midAngCcw));
            Vec3 midCw3D = center3D + u * (rMeters * Math.Cos(midAngCw)) + v * (rMeters * Math.Sin(midAngCw));

            double distCcw, distCw;
            if (TryDistanceToTrimmedEdge(edge, midCcw3D, out distCcw)
                && TryDistanceToTrimmedEdge(edge, midCw3D, out distCw))
            {
                double minDist = Math.Min(distCcw, distCw);
                double diffDist = Math.Abs(distCcw - distCw);
                if (minDist <= Math.Max(1e-4, rMeters * 0.05) && diffDist > Math.Max(1e-5, rMeters * 1e-3))
                    return distCcw < distCw ? ccw : cw;
            }

            // Tier 2: Verified midpoint evaluation in a consistent parameter space
            // (Edge.Evaluate2 for cp.UMinValue..UMaxValue, or Curve.GetEndParams + Curve.Evaluate2).
            DxfPoint pMid;
            if (TryEvaluateVerifiedArcMidpoint(edge, curve, cp, pStart, pEnd, rMm, origin, u, v, out pMid))
            {
                double aMid = Math.Atan2(pMid.Y - center.Y, pMid.X - center.X);
                double relMid = NormalizePositiveAngle(aMid - aStart);
                return relMid <= ccw + 1e-4 ? ccw : cw;
            }

            // Tier 3: Length fallback for non-semicircle arcs.
            if (lengthMm > 0 && Math.Abs(ccw - Math.PI) > 0.02)
            {
                double ccwLen = ccw * rMm;
                double cwLen = (2.0 * Math.PI - ccw) * rMm;
                if (Math.Abs(cwLen - lengthMm) < Math.Abs(ccwLen - lengthMm))
                    return cw;
            }

            return ccw;
        }

        private static bool TryDistanceToTrimmedEdge(Edge edge, Vec3 probe3D, out double distanceMeters)
        {
            distanceMeters = double.MaxValue;
            if (edge == null) return false;
            try
            {
                double[] closest = edge.GetClosestPointOn(probe3D.X, probe3D.Y, probe3D.Z) as double[];
                if (closest == null || closest.Length < 3) return false;
                Vec3 pt = new Vec3(closest[0], closest[1], closest[2]);
                distanceMeters = (pt - probe3D).Length;
                return !double.IsNaN(distanceMeters) && !double.IsInfinity(distanceMeters);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryEvaluateVerifiedArcMidpoint(
            Edge edge,
            Curve curve,
            CurveParamData cp,
            DxfPoint pStart,
            DxfPoint pEnd,
            double rMm,
            Vec3 origin,
            Vec3 u,
            Vec3 v,
            out DxfPoint pMid)
        {
            pMid = new DxfPoint();
            double endTolMm = Math.Max(0.05, rMm * 0.02);

            // 2a. Evaluate directly on Edge in cp's parameter space and verify endpoints match.
            if (edge != null && cp != null)
            {
                double u0 = cp.UMinValue;
                double u1 = cp.UMaxValue;
                DxfPoint e0, e1;
                if (TryEvaluateEdge2D(edge, u0, origin, u, v, out e0)
                    && TryEvaluateEdge2D(edge, u1, origin, u, v, out e1)
                    && EndpointsMatchUnordered(e0, e1, pStart, pEnd, endTolMm))
                {
                    double midU = (u0 + u1) * 0.5;
                    if (TryEvaluateEdge2D(edge, midU, origin, u, v, out pMid))
                        return true;
                }
            }

            // 2b. Evaluate on Curve using Curve's own GetEndParams (handles reparameterized curves).
            if (curve != null)
            {
                try
                {
                    double c0, c1;
                    bool closed, periodic;
                    if (curve.GetEndParams(out c0, out c1, out closed, out periodic) && !closed)
                    {
                        while (c1 < c0) c1 += 2.0 * Math.PI;
                        DxfPoint e0, e1;
                        if (TryEvaluateCurve2D(curve, c0, origin, u, v, out e0)
                            && TryEvaluateCurve2D(curve, c1, origin, u, v, out e1)
                            && EndpointsMatchUnordered(e0, e1, pStart, pEnd, endTolMm))
                        {
                            if (TryEvaluateCurve2D(curve, (c0 + c1) * 0.5, origin, u, v, out pMid))
                                return true;
                        }
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static bool EndpointsMatchUnordered(DxfPoint a, DxfPoint b, DxfPoint pStart, DxfPoint pEnd, double tolMm)
        {
            bool direct = a.Distance(pStart) <= tolMm && b.Distance(pEnd) <= tolMm;
            bool reversed = a.Distance(pEnd) <= tolMm && b.Distance(pStart) <= tolMm;
            return direct || reversed;
        }

        private static List<DxfPoint> SampleGeneralEdge2D(
            Edge edge,
            Curve curve,
            double uMin,
            double uMax,
            DxfPoint pStart,
            DxfPoint pEnd,
            bool hasStart,
            bool hasEnd,
            int steps,
            Vec3 origin,
            Vec3 u,
            Vec3 v)
        {
            var pts = new List<DxfPoint>(steps + 1);

            // Prefer Edge.Evaluate2 with Edge's own [uMin, uMax] parameter range.
            for (int i = 0; i <= steps; i++)
            {
                double param = uMin + (uMax - uMin) * i / steps;
                DxfPoint pt;
                if (TryEvaluateEdge2D(edge, param, origin, u, v, out pt))
                    pts.Add(pt);
            }

            if (pts.Count >= 2 && (!hasStart || !hasEnd || EndpointsMatchUnordered(pts[0], pts[pts.Count - 1], pStart, pEnd, 0.2)))
                return pts;

            // Fallback: use Curve's own GetEndParams with Curve.Evaluate2.
            pts.Clear();
            double c0 = uMin, c1 = uMax;
            try
            {
                double s, e;
                bool closed, periodic;
                if (curve.GetEndParams(out s, out e, out closed, out periodic) && Math.Abs(e - s) > 1e-12)
                {
                    c0 = s;
                    c1 = e;
                }
            }
            catch
            {
            }

            for (int i = 0; i <= steps; i++)
            {
                double param = c0 + (c1 - c0) * i / steps;
                DxfPoint pt;
                if (TryEvaluateCurve2D(curve, param, origin, u, v, out pt))
                    pts.Add(pt);
            }
            return pts;
        }

        private static bool TryEvaluateEdge2D(Edge edge, double uParam, Vec3 origin, Vec3 u, Vec3 v, out DxfPoint point)
        {
            point = new DxfPoint();
            if (edge == null) return false;
            try
            {
                double[] eval = edge.Evaluate2(uParam, 0) as double[];
                return TryProjectArray(eval, origin, u, v, out point);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryEvaluateCurve2D(Curve curve, double uParam, Vec3 origin, Vec3 u, Vec3 v, out DxfPoint point)
        {
            point = new DxfPoint();
            try
            {
                double[] eval = curve.Evaluate2(uParam, 0) as double[];
                return TryProjectArray(eval, origin, u, v, out point);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryProjectArray(double[] coords, Vec3 origin, Vec3 u, Vec3 v, out DxfPoint point)
        {
            point = new DxfPoint();
            if (coords == null || coords.Length < 3)
                return false;
            point = Project(new Vec3(coords[0], coords[1], coords[2]), origin, u, v);
            return true;
        }

        private static DxfPoint Project(Vec3 p, Vec3 origin, Vec3 u, Vec3 v)
        {
            Vec3 d = p - origin;
            return new DxfPoint(d.Dot(u) * MetersToMm, d.Dot(v) * MetersToMm);
        }

        private static void FinalizeLoopMetrics(DfTkFlatLoop2D loop)
        {
            var allPoints = new List<DxfPoint>();
            double weightedX = 0, weightedY = 0, totalLen = 0;
            foreach (DxfEdge edge in loop.Edges)
            {
                List<DxfPoint> preview = edge.Preview;
                if (preview == null || preview.Count == 0) continue;
                allPoints.AddRange(preview);
                for (int i = 1; i < preview.Count; i++)
                {
                    DxfPoint a = preview[i - 1];
                    DxfPoint b = preview[i];
                    double len = a.Distance(b);
                    if (len <= 1e-9) continue;
                    weightedX += (a.X + b.X) * 0.5 * len;
                    weightedY += (a.Y + b.Y) * 0.5 * len;
                    totalLen += len;
                }
            }

            if (allPoints.Count > 0)
                loop.Bounds = DxfBox.From(allPoints);

            if (totalLen > 1e-6)
                loop.Centroid = new DxfPoint(weightedX / totalLen, weightedY / totalLen);
            else if (allPoints.Count > 0)
                loop.Centroid = loop.Bounds.Center;

            if (loop.PerimeterMm <= 0)
                loop.PerimeterMm = totalLen;
        }

        private static void CanonicalizePattern(DfTkFlatPattern2D pattern)
        {
            // Align longest straight outer edge horizontally so both DF and TK render upright
            double bestLen = 0;
            double bestAngle = 0;
            foreach (DfTkFlatLoop2D loop in pattern.Loops.Where(l => l.IsOuter))
            {
                foreach (DxfEdge edge in loop.Edges)
                {
                    if (edge.Type == "LINE" && edge.Length > bestLen)
                    {
                        bestLen = edge.Length;
                        bestAngle = Math.Atan2(edge.End.Y - edge.Start.Y, edge.End.X - edge.Start.X);
                    }
                }
            }

            if (bestLen > 1e-3)
            {
                // Normalize angle to [-pi/2, pi/2) so horizontal edges don't flip unnecessarily
                while (bestAngle >= Math.PI * 0.5) bestAngle -= Math.PI;
                while (bestAngle < -Math.PI * 0.5) bestAngle += Math.PI;
            }

            DxfTransform rot = RotationTransform(-bestAngle, false, 0, 0);
            ApplyTransformToPattern(pattern, rot);

            // Shift so overall MinX = 0, MinY = 0
            DxfBox totalBox = DxfBox.From(pattern.Loops.SelectMany(l => l.Edges).SelectMany(e => e.Preview));
            if (!double.IsInfinity(totalBox.MinX) && !double.IsInfinity(totalBox.MinY))
            {
                var shift = new DxfTransform { A = 1, D = 1, X = -totalBox.MinX, Y = -totalBox.MinY };
                ApplyTransformToPattern(pattern, shift);
            }
        }

        private static void ApplyTransformToPattern(DfTkFlatPattern2D pattern, DxfTransform transform)
        {
            bool mirrored = transform.Determinant < 0;
            double rotAngle = Math.Atan2(transform.B, transform.A);

            foreach (DfTkFlatLoop2D loop in pattern.Loops)
            {
                var rebuilt = new List<DxfEdge>(loop.Edges.Count);
                foreach (DxfEdge edge in loop.Edges)
                {
                    if (edge.Type == "CIRCLE" || edge.Type == "ARC")
                    {
                        DxfPoint newCenter = transform.Apply(edge.Center);
                        DxfPoint startVec = transform.Vector(new DxfPoint(Math.Cos(edge.StartAngle), Math.Sin(edge.StartAngle)));
                        double newStart = Math.Atan2(startVec.Y, startVec.X);
                        double newSweep = mirrored ? -edge.Sweep : edge.Sweep;
                        rebuilt.Add(CreateArcEdge(newCenter, edge.Radius, newStart, newSweep, edge.Closed, edge.Layer, edge.Handle));
                    }
                    else
                    {
                        DxfPoint a = transform.Apply(edge.Start);
                        DxfPoint b = transform.Apply(edge.End);
                        rebuilt.Add(CreateLineEdge(a, b, edge.Layer, edge.Handle));
                    }
                }
                loop.Edges.Clear();
                loop.Edges.AddRange(rebuilt);
                FinalizeLoopMetrics(loop);
            }
            // Keep rotAngle referenced cleanly
            if (double.IsNaN(rotAngle)) return;
        }

        private static AnalysisPattern BuildAnalysisData(DfTkFlatPattern2D pattern)
        {
            var data = new AnalysisPattern();
            var outerLoops = pattern.Loops.Where(l => l.IsOuter).ToList();
            if (outerLoops.Count == 0 && pattern.Loops.Count > 0)
            {
                // Fallback: treat largest-perimeter loop as outer
                outerLoops.Add(pattern.Loops.OrderByDescending(l => l.PerimeterMm).First());
            }

            data.OuterLoopCount = outerLoops.Count;
            var outerSet = new HashSet<DfTkFlatLoop2D>(outerLoops);

            foreach (DfTkFlatLoop2D loop in outerLoops)
            {
                AddLoopSegments(loop, data.OuterSegments);
                foreach (DxfEdge edge in loop.Edges)
                {
                    if (edge.Type == "LINE" && edge.Length >= 2.0)
                        data.LongOuterLines.Add(new Segment2D(edge.Start, edge.End));
                }
            }

            data.LongOuterLines = data.LongOuterLines
                .OrderByDescending(s => s.Length)
                .Take(6)
                .ToList();

            double outerTotalLen = data.OuterSegments.Sum(s => s.Length);
            double outerStep = Math.Max(1.0, outerTotalLen / 220.0);
            data.OuterSamples = SampleSegments(data.OuterSegments, outerStep, 320);
            data.OuterCoarseSamples = SampleSegments(data.OuterSegments, Math.Max(outerStep * 4.0, outerTotalLen / 48.0), 60);
            data.OuterBox = DxfBox.From(data.OuterSamples);
            data.OuterCentroid = ComputeSegmentCentroid(data.OuterSegments, data.OuterBox.Center);

            foreach (DfTkFlatLoop2D loop in pattern.Loops)
            {
                if (outerSet.Contains(loop)) continue;
                var segs = new List<Segment2D>();
                AddLoopSegments(loop, segs);
                if (segs.Count == 0) continue;
                double loopLen = segs.Sum(s => s.Length);
                double step = Math.Max(0.5, loopLen / 32.0);
                var samples = SampleSegments(segs, step, 48);
                data.InnerLoops.Add(new AnalysisLoop
                {
                    Source = loop,
                    Segments = segs,
                    Samples = samples,
                    Centroid = loop.Centroid,
                    PerimeterMm = loop.PerimeterMm,
                    CircleRadiusMm = loop.CircleRadiusMm,
                    Bounds = loop.Bounds
                });
            }

            return data;
        }

        private static void AddLoopSegments(DfTkFlatLoop2D loop, List<Segment2D> segments)
        {
            foreach (DxfEdge edge in loop.Edges)
            {
                List<DxfPoint> preview = edge.Preview;
                if (preview == null || preview.Count < 2) continue;
                for (int i = 1; i < preview.Count; i++)
                {
                    if (preview[i - 1].Distance(preview[i]) > 1e-5)
                        segments.Add(new Segment2D(preview[i - 1], preview[i]));
                }
            }
        }

        private static List<DxfPoint> SampleSegments(List<Segment2D> segments, double stepMm, int maxPoints)
        {
            var points = new List<DxfPoint>();
            if (segments == null || segments.Count == 0) return points;

            double totalLen = segments.Sum(s => s.Length);
            if (totalLen > 1e-6 && maxPoints > 8)
                stepMm = Math.Max(stepMm, totalLen / maxPoints);

            foreach (Segment2D seg in segments)
            {
                points.Add(seg.A);
                int subdiv = Math.Max(1, (int)Math.Ceiling(seg.Length / Math.Max(0.25, stepMm)));
                for (int i = 1; i < subdiv; i++)
                {
                    double t = (double)i / subdiv;
                    points.Add(new DxfPoint(seg.A.X + (seg.B.X - seg.A.X) * t, seg.A.Y + (seg.B.Y - seg.A.Y) * t));
                }
                points.Add(seg.B);
            }

            if (points.Count > maxPoints * 2)
            {
                var reduced = new List<DxfPoint>(maxPoints);
                double stride = (double)points.Count / maxPoints;
                for (int i = 0; i < maxPoints; i++)
                    reduced.Add(points[(int)(i * stride)]);
                return reduced;
            }
            return points;
        }

        private static DxfPoint ComputeSegmentCentroid(List<Segment2D> segments, DxfPoint fallback)
        {
            double wx = 0, wy = 0, w = 0;
            foreach (Segment2D seg in segments)
            {
                double len = seg.Length;
                if (len <= 1e-9) continue;
                wx += (seg.A.X + seg.B.X) * 0.5 * len;
                wy += (seg.A.Y + seg.B.Y) * 0.5 * len;
                w += len;
            }
            return w > 1e-6 ? new DxfPoint(wx / w, wy / w) : fallback;
        }

        private static AlignmentScore FindBestAlignment(AnalysisPattern df, AnalysisPattern tk)
        {
            var candidates = new List<DxfTransform>();

            // 1. Canonical 0/90/180/270 x {normal, mirror} aligned by BBox center & perimeter centroid
            double[] baseAngles = { 0.0, Math.PI * 0.5, Math.PI, -Math.PI * 0.5 };
            foreach (bool mirror in new[] { false, true })
            {
                foreach (double ang in baseAngles)
                {
                    candidates.Add(BuildTransformAligningPoint(tk.OuterBox.Center, df.OuterBox.Center, ang, mirror));
                    candidates.Add(BuildTransformAligningPoint(tk.OuterCentroid, df.OuterCentroid, ang, mirror));
                }
            }

            // 2. Longest outer straight-edge anchor pairs (handles arbitrary rotation AND one-sided extensions/notches!)
            foreach (Segment2D eDf in df.LongOuterLines)
            {
                double angDf = Math.Atan2(eDf.B.Y - eDf.A.Y, eDf.B.X - eDf.A.X);
                DxfPoint midDf = (eDf.A + eDf.B) * 0.5;
                foreach (Segment2D eTk in tk.LongOuterLines)
                {
                    foreach (bool mirror in new[] { false, true })
                    {
                        DxfPoint aTk = mirror ? new DxfPoint(-eTk.A.X, eTk.A.Y) : eTk.A;
                        DxfPoint bTk = mirror ? new DxfPoint(-eTk.B.X, eTk.B.Y) : eTk.B;
                        double angTk = Math.Atan2(bTk.Y - aTk.Y, bTk.X - aTk.X);

                        foreach (double flip in new[] { 0.0, Math.PI })
                        {
                            double ang = angDf - angTk + flip;
                            DxfPoint anchorTkStart = flip == 0.0 ? eTk.A : eTk.B;
                            DxfPoint anchorTkEnd = flip == 0.0 ? eTk.B : eTk.A;
                            DxfPoint midTk = (eTk.A + eTk.B) * 0.5;

                            candidates.Add(BuildTransformAligningPoint(anchorTkStart, eDf.A, ang, mirror));
                            candidates.Add(BuildTransformAligningPoint(anchorTkEnd, eDf.B, ang, mirror));
                            candidates.Add(BuildTransformAligningPoint(midTk, midDf, ang, mirror));
                        }
                    }
                }
            }

            // Deduplicate candidates within 0.4 mm translation & 0.5 deg rotation
            var unique = DeduplicateTransforms(candidates);

            // Coarse pre-score on coarse outer samples
            var coarseScored = new List<Tuple<double, DxfTransform>>(unique.Count);
            foreach (DxfTransform tr in unique)
            {
                double coarse = EvaluateCoarseOuterError(df, tk, tr);
                coarseScored.Add(Tuple.Create(coarse, tr));
            }
            coarseScored.Sort((x, y) => x.Item1.CompareTo(y.Item1));

            double bestCoarse = coarseScored.Count > 0 ? coarseScored[0].Item1 : double.MaxValue;
            double coarseLimit = Math.Max(bestCoarse * 3.0 + 1.5, 5.0);
            int evalLimit = Math.Min(coarseScored.Count, 40);

            AlignmentScore best = null;
            for (int i = 0; i < evalLimit; i++)
            {
                if (i >= 12 && coarseScored[i].Item1 > coarseLimit)
                    break;

                AlignmentScore score = EvaluateFullCandidate(df, tk, coarseScored[i].Item2);
                if (best == null || IsBetterAlignment(score, best))
                    best = score;
            }

            if (best == null)
                best = EvaluateFullCandidate(df, tk, DxfTransform.Identity);

            // Micro translation polish on inliers (snaps sub-0.5 mm residual if it strictly improves fit)
            DxfTransform refined = RefineTranslationOnInliers(df, tk, best.Transform);
            if (!TransformsClose(refined, best.Transform, 1e-4, 1e-5))
            {
                AlignmentScore refinedScore = EvaluateFullCandidate(df, tk, refined);
                if (IsBetterAlignment(refinedScore, best))
                    best = refinedScore;
            }

            return best;
        }

        private static double EvaluateCoarseOuterError(AnalysisPattern df, AnalysisPattern tk, DxfTransform tr)
        {
            double sum = 0;
            int count = 0;
            foreach (DxfPoint p in tk.OuterCoarseSamples)
            {
                DxfPoint tp = tr.Apply(p);
                DxfPoint nearest;
                sum += NearestDistanceToSegments(tp, df.OuterSegments, out nearest);
                count++;
            }
            return count > 0 ? sum / count : double.MaxValue;
        }

        private static AlignmentScore EvaluateFullCandidate(AnalysisPattern df, AnalysisPattern tk, DxfTransform tr)
        {
            var tkSegs = TransformSegments(tk.OuterSegments, tr);
            var dists = new List<double>(df.OuterSamples.Count + tk.OuterSamples.Count);
            int inliers = 0;
            double maxOuter = 0;

            foreach (DxfPoint p in tk.OuterSamples)
            {
                DxfPoint tp = tr.Apply(p);
                DxfPoint nearest;
                double d = NearestDistanceToSegments(tp, df.OuterSegments, out nearest);
                dists.Add(d);
                if (d <= 0.25) inliers++;
                if (d > maxOuter) maxOuter = d;
            }

            foreach (DxfPoint p in df.OuterSamples)
            {
                DxfPoint nearest;
                double d = NearestDistanceToSegments(p, tkSegs, out nearest);
                dists.Add(d);
                if (d <= 0.25) inliers++;
                if (d > maxOuter) maxOuter = d;
            }

            dists.Sort();
            int trimCount = Math.Max(1, (int)Math.Ceiling(dists.Count * 0.8));
            double trimmedSum = 0;
            for (int i = 0; i < trimCount; i++) trimmedSum += dists[i];
            double outerTrimmedMean = trimmedSum / trimCount;
            double outerInlierRatio = dists.Count > 0 ? (double)inliers / dists.Count : 0;

            // Inner loop score (crucial tie-breaker for symmetric outer rectangles!)
            double innerScore = 0;
            int innerInliers = 0;
            if (df.InnerLoops.Count > 0 && tk.InnerLoops.Count > 0)
            {
                var innerDists = new List<double>(df.InnerLoops.Count + tk.InnerLoops.Count);
                var tkCenters = tk.InnerLoops.Select(l => tr.Apply(l.Centroid)).ToList();

                foreach (AnalysisLoop dl in df.InnerLoops)
                {
                    double minD = double.MaxValue;
                    for (int j = 0; j < tk.InnerLoops.Count; j++)
                    {
                        double d = dl.Centroid.Distance(tkCenters[j])
                            + Math.Abs(dl.PerimeterMm - tk.InnerLoops[j].PerimeterMm) * 0.25;
                        if (d < minD) minD = d;
                    }
                    innerDists.Add(minD);
                    if (minD <= 0.45) innerInliers++;
                }

                for (int j = 0; j < tk.InnerLoops.Count; j++)
                {
                    DxfPoint tc = tkCenters[j];
                    double tkPerim = tk.InnerLoops[j].PerimeterMm;
                    double minD = double.MaxValue;
                    foreach (AnalysisLoop dl in df.InnerLoops)
                    {
                        double d = tc.Distance(dl.Centroid)
                            + Math.Abs(dl.PerimeterMm - tkPerim) * 0.25;
                        if (d < minD) minD = d;
                    }
                    innerDists.Add(minD);
                    if (minD <= 0.45) innerInliers++;
                }

                innerDists.Sort();
                int innerTrim = Math.Max(1, (int)Math.Ceiling(innerDists.Count * 0.8));
                double innerTrimSum = 0;
                for (int i = 0; i < innerTrim; i++) innerTrimSum += innerDists[i];
                innerScore = innerTrimSum / innerTrim;
            }

            return new AlignmentScore
            {
                Transform = tr,
                OuterTrimmedMean = outerTrimmedMean,
                OuterInlierRatio = outerInlierRatio,
                OuterMax = maxOuter,
                InnerTrimmedMean = innerScore,
                InnerInliers = innerInliers,
                Mirrored = tr.Determinant < 0
            };
        }

        private static bool IsBetterAlignment(AlignmentScore a, AlignmentScore b)
        {
            // 1. If outer trimmed mean differs significantly (> 0.15 mm), prefer better outer fit
            if (Math.Abs(a.OuterTrimmedMean - b.OuterTrimmedMean) > 0.15)
                return a.OuterTrimmedMean < b.OuterTrimmedMean;

            // 2. If outer inlier ratio differs notably (> 5%), prefer higher inlier ratio
            if (Math.Abs(a.OuterInlierRatio - b.OuterInlierRatio) > 0.05)
                return a.OuterInlierRatio > b.OuterInlierRatio;

            // 3. Break symmetric outer ties by inner loop matches!
            if (a.InnerInliers != b.InnerInliers)
                return a.InnerInliers > b.InnerInliers;

            if (Math.Abs(a.InnerTrimmedMean - b.InnerTrimmedMean) > 0.05)
                return a.InnerTrimmedMean < b.InnerTrimmedMean;

            // 4. Finer outer fit
            if (Math.Abs(a.OuterTrimmedMean - b.OuterTrimmedMean) > 0.005)
                return a.OuterTrimmedMean < b.OuterTrimmedMean;

            if (Math.Abs(a.OuterMax - b.OuterMax) > 0.01)
                return a.OuterMax < b.OuterMax;

            // 5. Prefer non-mirrored if completely identical (e.g. symmetric part)
            if (a.Mirrored != b.Mirrored)
                return !a.Mirrored;

            return false;
        }

        private static DxfTransform RefineTranslationOnInliers(AnalysisPattern df, AnalysisPattern tk, DxfTransform tr)
        {
            double sumDx = 0, sumDy = 0;
            int count = 0;
            foreach (DxfPoint p in tk.OuterSamples)
            {
                DxfPoint tp = tr.Apply(p);
                DxfPoint nearest;
                double d = NearestDistanceToSegments(tp, df.OuterSegments, out nearest);
                if (d > 1e-6 && d <= 0.5)
                {
                    sumDx += nearest.X - tp.X;
                    sumDy += nearest.Y - tp.Y;
                    count++;
                }
            }

            if (count < 6) return tr;
            double dx = sumDx / count;
            double dy = sumDy / count;
            if (Math.Abs(dx) < 1e-4 && Math.Abs(dy) < 1e-4) return tr;

            DxfTransform refined = tr;
            refined.X += dx;
            refined.Y += dy;
            return refined;
        }

        private static InnerDiffSummary AnalyzeInnerLoops(List<AnalysisLoop> dfLoops, List<AnalysisLoop> tkLoops)
        {
            var summary = new InnerDiffSummary();
            int nDf = dfLoops.Count;
            int nTk = tkLoops.Count;
            if (nDf == 0 && nTk == 0)
                return summary;

            // Compute pairwise match table
            var pairs = new List<InnerPairScore>(nDf * nTk);
            for (int i = 0; i < nDf; i++)
            {
                for (int j = 0; j < nTk; j++)
                {
                    DxfPoint wDf, wTk;
                    double shapeGap = BidirectionalLoopGap(dfLoops[i], tkLoops[j], out wDf, out wTk);
                    double centerDist = dfLoops[i].Centroid.Distance(tkLoops[j].Centroid);
                    double perimDiff = Math.Abs(dfLoops[i].PerimeterMm - tkLoops[j].PerimeterMm);
                    pairs.Add(new InnerPairScore
                    {
                        DfIndex = i,
                        TkIndex = j,
                        ShapeGap = shapeGap,
                        CenterDist = centerDist,
                        PerimDiff = perimDiff,
                        WorstDf = wDf,
                        WorstTk = wTk
                    });
                }
            }

            pairs.Sort((a, b) =>
            {
                int c = a.ShapeGap.CompareTo(b.ShapeGap);
                if (c != 0) return c;
                return a.CenterDist.CompareTo(b.CenterDist);
            });

            bool[] usedDf = new bool[nDf];
            bool[] usedTk = new bool[nTk];
            var matched = new List<InnerPairScore>();

            // Pass 1: Match close / clear correspondences
            foreach (InnerPairScore pair in pairs)
            {
                if (usedDf[pair.DfIndex] || usedTk[pair.TkIndex]) continue;
                double maxLoopSize = Math.Max(dfLoops[pair.DfIndex].Bounds.Size, tkLoops[pair.TkIndex].Bounds.Size);
                double matchRadius = Math.Max(30.0, maxLoopSize * 2.5);
                if (pair.CenterDist <= matchRadius)
                {
                    usedDf[pair.DfIndex] = true;
                    usedTk[pair.TkIndex] = true;
                    matched.Add(pair);
                }
            }

            // Pass 2: If equal remaining unmatched count (e.g. a hole shifted > 30 mm), pair remaining by nearest center
            int remDf = usedDf.Count(u => !u);
            int remTk = usedTk.Count(u => !u);
            if (remDf > 0 && remDf == remTk)
            {
                foreach (InnerPairScore pair in pairs.OrderBy(p => p.CenterDist))
                {
                    if (usedDf[pair.DfIndex] || usedTk[pair.TkIndex]) continue;
                    usedDf[pair.DfIndex] = true;
                    usedTk[pair.TkIndex] = true;
                    matched.Add(pair);
                }
            }

            foreach (InnerPairScore pair in matched)
            {
                if (pair.ShapeGap <= DiffToleranceMm && pair.CenterDist <= DiffToleranceMm)
                    continue;

                summary.DifferingLoopCount++;
                double reportedGap = Math.Max(pair.ShapeGap, pair.CenterDist);
                if (reportedGap > summary.MaxGap)
                {
                    summary.MaxGap = reportedGap;
                    summary.HasPrimary = true;
                    summary.WorstDf = pair.CenterDist > pair.ShapeGap * 0.7 ? dfLoops[pair.DfIndex].Centroid : pair.WorstDf;
                    summary.WorstTk = pair.CenterDist > pair.ShapeGap * 0.7 ? tkLoops[pair.TkIndex].Centroid : pair.WorstTk;
                }

                bool primarilySize = pair.CenterDist <= 0.15 && pair.ShapeGap > DiffToleranceMm;
                DxfPoint markPt = dfLoops[pair.DfIndex].Centroid;
                string label = primarilySize
                    ? "Lỗ khác Ø/KT " + pair.ShapeGap.ToString("0.00", CultureInfo.InvariantCulture) + " mm"
                    : "Lỗ lệch " + reportedGap.ToString("0.00", CultureInfo.InvariantCulture) + " mm";

                summary.Locations.Add(new DfTkFlatDiffLocation
                {
                    X = markPt.X,
                    Y = markPt.Y,
                    GapMm = reportedGap,
                    Category = primarilySize ? "INNER_SIZE" : "INNER_SHIFT",
                    Label = label,
                    Detail = label
                });
            }

            for (int i = 0; i < nDf; i++)
            {
                if (usedDf[i]) continue;
                summary.DifferingLoopCount++;
                summary.UnmatchedCount++;
                double size = Math.Max(1.0, dfLoops[i].Bounds.Size);
                DxfPoint c = dfLoops[i].Centroid;
                if (!summary.HasPrimary || size > summary.MaxGap)
                {
                    summary.MaxGap = Math.Max(summary.MaxGap, size);
                    summary.HasPrimary = true;
                    summary.WorstDf = c;
                    summary.WorstTk = c;
                }
                summary.Locations.Add(new DfTkFlatDiffLocation
                {
                    X = c.X,
                    Y = c.Y,
                    GapMm = size,
                    Category = "MISSING_TK",
                    Label = "Thiếu lỗ ở TK",
                    Detail = "Biên trong chỉ có ở DF (chu vi " + dfLoops[i].PerimeterMm.ToString("0.0", CultureInfo.InvariantCulture) + " mm)"
                });
            }

            for (int j = 0; j < nTk; j++)
            {
                if (usedTk[j]) continue;
                summary.DifferingLoopCount++;
                summary.UnmatchedCount++;
                double size = Math.Max(1.0, tkLoops[j].Bounds.Size);
                DxfPoint c = tkLoops[j].Centroid;
                if (!summary.HasPrimary || size > summary.MaxGap)
                {
                    summary.MaxGap = Math.Max(summary.MaxGap, size);
                    summary.HasPrimary = true;
                    summary.WorstDf = c;
                    summary.WorstTk = c;
                }
                summary.Locations.Add(new DfTkFlatDiffLocation
                {
                    X = c.X,
                    Y = c.Y,
                    GapMm = size,
                    Category = "EXTRA_TK",
                    Label = "Thừa lỗ ở TK",
                    Detail = "Biên trong chỉ có ở TK (chu vi " + tkLoops[j].PerimeterMm.ToString("0.0", CultureInfo.InvariantCulture) + " mm)"
                });
            }

            return summary;
        }

        private static double BidirectionalLoopGap(AnalysisLoop a, AnalysisLoop b, out DxfPoint worstA, out DxfPoint worstB)
        {
            double maxGap = 0;
            worstA = a.Centroid;
            worstB = b.Centroid;

            foreach (DxfPoint p in a.Samples)
            {
                DxfPoint nearest;
                double d = NearestDistanceToSegments(p, b.Segments, out nearest);
                if (d > maxGap)
                {
                    maxGap = d;
                    worstA = p;
                    worstB = nearest;
                }
            }

            foreach (DxfPoint p in b.Samples)
            {
                DxfPoint nearest;
                double d = NearestDistanceToSegments(p, a.Segments, out nearest);
                if (d > maxGap)
                {
                    maxGap = d;
                    worstA = nearest;
                    worstB = p;
                }
            }

            return maxGap;
        }

        private static List<DfTkFlatDiffLocation> ClusterOuterOutliers(List<OuterOutlier> outliers, double clusterRadiusMm, int maxClusters)
        {
            var result = new List<DfTkFlatDiffLocation>();
            if (outliers == null || outliers.Count == 0) return result;

            foreach (OuterOutlier item in outliers.OrderByDescending(o => o.Gap))
            {
                DxfPoint pt = item.PointDf;
                bool nearExisting = result.Any(r =>
                {
                    double dx = r.X - pt.X;
                    double dy = r.Y - pt.Y;
                    return dx * dx + dy * dy <= clusterRadiusMm * clusterRadiusMm;
                });
                if (nearExisting) continue;

                string label = "Biên ngoài lệch " + item.Gap.ToString("0.00", CultureInfo.InvariantCulture) + " mm";
                result.Add(new DfTkFlatDiffLocation
                {
                    X = pt.X,
                    Y = pt.Y,
                    GapMm = item.Gap,
                    Category = "OUTER_GAP",
                    Label = label,
                    Detail = label
                });

                if (result.Count >= maxClusters)
                    break;
            }

            return result;
        }

        private static string DescribeAlignment(DxfTransform tr)
        {
            bool mirrored = tr.Determinant < 0;
            double deg = Math.Atan2(tr.B, tr.A) * 180.0 / Math.PI;
            while (deg <= -180.0) deg += 360.0;
            while (deg > 180.0) deg -= 360.0;
            double absDeg = Math.Abs(deg);

            string rotText = absDeg < 0.5 ? ""
                : Math.Abs(absDeg - 90.0) < 0.5 ? "xoay 90°"
                : Math.Abs(absDeg - 180.0) < 0.5 ? "xoay 180°"
                : "xoay " + deg.ToString("0.0", CultureInfo.InvariantCulture) + "°";

            if (mirrored && !string.IsNullOrEmpty(rotText))
                return "Tự căn (lật mặt + " + rotText + ")";
            if (mirrored)
                return "Tự căn (lật mặt)";
            if (!string.IsNullOrEmpty(rotText))
                return "Tự căn (" + rotText + ")";
            return "Đã căn 1:1";
        }

        private static DxfTransform RotationTransform(double angleRad, bool mirrorX, double tx, double ty)
        {
            double c = Math.Cos(angleRad);
            double s = Math.Sin(angleRad);
            double sx = mirrorX ? -1.0 : 1.0;
            // Apply mirrorX first (x -> sx*x, y -> y), then rotate by angleRad, then translate (tx, ty)
            return new DxfTransform
            {
                A = c * sx,
                B = s * sx,
                C = -s,
                D = c,
                X = tx,
                Y = ty
            };
        }

        private static DxfTransform BuildTransformAligningPoint(DxfPoint srcPoint, DxfPoint dstPoint, double angleRad, bool mirrorX)
        {
            DxfTransform linear = RotationTransform(angleRad, mirrorX, 0, 0);
            DxfPoint mapped = linear.Vector(srcPoint);
            linear.X = dstPoint.X - mapped.X;
            linear.Y = dstPoint.Y - mapped.Y;
            return linear;
        }

        private static List<DxfTransform> DeduplicateTransforms(List<DxfTransform> candidates)
        {
            var unique = new List<DxfTransform>();
            foreach (DxfTransform tr in candidates)
            {
                bool exists = false;
                for (int i = 0; i < unique.Count; i++)
                {
                    if (TransformsClose(tr, unique[i], 0.4, 0.01))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) unique.Add(tr);
            }
            return unique;
        }

        private static bool TransformsClose(DxfTransform a, DxfTransform b, double posTol, double matTol)
        {
            return Math.Abs(a.X - b.X) <= posTol
                && Math.Abs(a.Y - b.Y) <= posTol
                && Math.Abs(a.A - b.A) <= matTol
                && Math.Abs(a.B - b.B) <= matTol
                && Math.Abs(a.C - b.C) <= matTol
                && Math.Abs(a.D - b.D) <= matTol;
        }

        private static List<DxfPoint> TransformPoints(List<DxfPoint> points, DxfTransform tr)
        {
            var result = new List<DxfPoint>(points.Count);
            foreach (DxfPoint p in points)
                result.Add(tr.Apply(p));
            return result;
        }

        private static List<Segment2D> TransformSegments(List<Segment2D> segments, DxfTransform tr)
        {
            var result = new List<Segment2D>(segments.Count);
            foreach (Segment2D s in segments)
                result.Add(new Segment2D(tr.Apply(s.A), tr.Apply(s.B)));
            return result;
        }

        private static double NearestDistanceToSegments(DxfPoint p, List<Segment2D> segments, out DxfPoint nearest)
        {
            double bestSq = double.MaxValue;
            nearest = p;
            for (int i = 0; i < segments.Count; i++)
            {
                Segment2D seg = segments[i];
                double dx = seg.B.X - seg.A.X;
                double dy = seg.B.Y - seg.A.Y;
                double lenSq = dx * dx + dy * dy;
                double t = lenSq <= 1e-12 ? 0.0 : ((p.X - seg.A.X) * dx + (p.Y - seg.A.Y) * dy) / lenSq;
                if (t < 0.0) t = 0.0;
                else if (t > 1.0) t = 1.0;

                double qx = seg.A.X + dx * t;
                double qy = seg.A.Y + dy * t;
                double ex = p.X - qx;
                double ey = p.Y - qy;
                double dSq = ex * ex + ey * ey;
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    nearest = new DxfPoint(qx, qy);
                }
            }
            return bestSq < double.MaxValue ? Math.Sqrt(bestSq) : 0.0;
        }

        private static double NormalizePositiveAngle(double rad)
        {
            double twoPi = 2.0 * Math.PI;
            rad %= twoPi;
            if (rad < 0) rad += twoPi;
            return rad;
        }

        private struct Vec3
        {
            public readonly double X, Y, Z;
            public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
            public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
            public double Dot(Vec3 o) => X * o.X + Y * o.Y + Z * o.Z;
            public Vec3 Cross(Vec3 o) => new Vec3(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);
            public Vec3 Normalized() { double l = Length; return l > 1e-12 ? new Vec3(X / l, Y / l, Z / l) : new Vec3(0, 0, 0); }
            public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
            public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
            public static Vec3 operator *(Vec3 a, double k) => new Vec3(a.X * k, a.Y * k, a.Z * k);
        }

        private struct Segment2D
        {
            public readonly DxfPoint A, B;
            public readonly double Length;
            public Segment2D(DxfPoint a, DxfPoint b) { A = a; B = b; Length = a.Distance(b); }
        }

        private sealed class AnalysisLoop
        {
            public DfTkFlatLoop2D Source;
            public List<Segment2D> Segments;
            public List<DxfPoint> Samples;
            public DxfPoint Centroid;
            public double PerimeterMm;
            public double CircleRadiusMm;
            public DxfBox Bounds;

            public AnalysisLoop Transformed(DxfTransform tr)
            {
                var samples = TransformPoints(Samples, tr);
                return new AnalysisLoop
                {
                    Source = Source,
                    Segments = TransformSegments(Segments, tr),
                    Samples = samples,
                    Centroid = tr.Apply(Centroid),
                    PerimeterMm = PerimeterMm,
                    CircleRadiusMm = CircleRadiusMm,
                    Bounds = DxfBox.From(samples)
                };
            }
        }

        private sealed class AnalysisPattern
        {
            public int OuterLoopCount;
            public List<Segment2D> OuterSegments = new List<Segment2D>();
            public List<Segment2D> LongOuterLines = new List<Segment2D>();
            public List<DxfPoint> OuterSamples = new List<DxfPoint>();
            public List<DxfPoint> OuterCoarseSamples = new List<DxfPoint>();
            public DxfBox OuterBox;
            public DxfPoint OuterCentroid;
            public List<AnalysisLoop> InnerLoops = new List<AnalysisLoop>();
        }

        private sealed class AlignmentScore
        {
            public DxfTransform Transform;
            public double OuterTrimmedMean;
            public double OuterInlierRatio;
            public double OuterMax;
            public double InnerTrimmedMean;
            public int InnerInliers;
            public bool Mirrored;
        }

        private sealed class OuterOutlier
        {
            public DxfPoint PointDf;
            public DxfPoint PointTk;
            public double Gap;
        }

        private sealed class InnerPairScore
        {
            public int DfIndex;
            public int TkIndex;
            public double ShapeGap;
            public double CenterDist;
            public double PerimDiff;
            public DxfPoint WorstDf;
            public DxfPoint WorstTk;
        }

        private sealed class InnerDiffSummary
        {
            public double MaxGap;
            public int DifferingLoopCount;
            public int UnmatchedCount;
            public bool HasPrimary;
            public DxfPoint WorstDf;
            public DxfPoint WorstTk;
            public List<DfTkFlatDiffLocation> Locations = new List<DfTkFlatDiffLocation>();
        }
    }
}
