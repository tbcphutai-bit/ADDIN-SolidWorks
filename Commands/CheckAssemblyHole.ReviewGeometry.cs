using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        // The standalone test host can opt in. Normal runs do not depend on
        // any external setting or write reports into the add-in directory.
        internal static string ReviewTracePrefix { get; set; }
        private static bool RecordReviewTrace => !string.IsNullOrEmpty(ReviewTracePrefix);
        private string boundaryTrace;
        private readonly List<string> candidateTrace = new List<string>();
        private readonly List<string> rimTrace = new List<string>();
        private readonly HashSet<int> bossRings = new HashSet<int>();
        private readonly List<string> reviewDecisions = new List<string>();
        private readonly List<string> localInterference = new List<string>();
        private readonly Dictionary<int, double> localInterferenceById = new Dictionary<int, double>();
        private readonly List<string> sectionTrace = new List<string>();

        private double LocalDiskFraction(Body2 block, double[] axis, double[] mid, double radius, double length)
        {
            var start = Subtract(mid, Scale(axis, length * .5));
            var modeler = (IModeler)swApp.GetModeler();
            var tool = (Body2)modeler.CreateBodyFromCyl(start.Concat(axis).Concat(new[] {radius, length}).ToArray());
            if (tool == null) throw new InvalidOperationException("Disk creation");
            var regions = IntersectTemporaryBodies((Body2)block.Copy(), tool);
            double volume = regions.Sum(piece => ToDoubleArray(piece.GetMassProperties(1))[3]);
            var fraction = volume / (Math.PI * radius * radius * length);
            if (double.IsNaN(fraction) || fraction < 0 || fraction > 1.0001)
                throw new InvalidOperationException("Volume outside disk");
            return fraction;
        }

        // Resolve only local material at an outer edge. Do not synthesize a through
        // hole, a CG2.2 ray interval or a design decision from this measurement.
        private bool TryConfirmMaterialNearEdge(CheckHoleCg2ExpectedHoleRow row, Cg2TargetBodyContext context, HoleAxis probe,
            double[] direction, double[] raw, int hits)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var data = new List<string>();
            try
            {
                if (hits <= 0 || raw == null || raw.Length % hits != 0 || hits > 20 || probe.IsSlot
                    || row.IntentHint != null || row.MatingPath != null) return false;
                var stride = raw.Length / hits;
                var axis = Cg22Unit(direction);
                var origin = TransformPoint(probe.Center,context.FromWorldToPart);
                if (axis == null || !Cg2ValidVector(origin) || probe.AxialLength <= 0 || probe.RadiusM <= 0) return false;
                if (Enumerable.Range(0,hits).Select(i => raw[i*stride]).Distinct().Count()!=1) return false;
                foreach (var i in Enumerable.Range(0,hits))
                {
                    var h = raw.Skip(i * stride).Take(stride).ToArray();
                    var delta = Subtract(h.Skip(3).Take(3).ToArray(), origin);
                    data.Add("hit=" + h[0] + ":" + h[2] + " z=" + Millimeters(Dot(delta,axis)) +
                        " r=" + Millimeters(Length(InPlane(delta,axis))));
                }
                foreach (var index in Enumerable.Range(0,hits).Select(i => (int)raw[i*stride]).Distinct())
                {
                    var body = context.Bodies[index];
                    var edges = new List<(double Z, double R, bool Outer, string Type, double[] Foot, double Sign)>();
                    int edgeCount = 0;
                    foreach (Face2 face in ToObjectArray(body.GetFaces()).OfType<Face2>())
                    {
                        if (watch.ElapsedMilliseconds > 300) {data.Add("timeout");return false;}
                        var normal = ToDoubleArray(face.Normal);
                        if (!IsDirection(normal) || AxisAngleDeg(normal,axis) > AngleToleranceDeg) continue;
                        foreach (Loop2 loop in ToObjectArray(face.GetLoops()).OfType<Loop2>())
                        {
                            bool outer = loop.IsOuter();
                            foreach (Edge edge in ToObjectArray(loop.GetEdges()).OfType<Edge>())
                            {
                                if ((++edgeCount & 31) == 0)
                                {
                                    ThrowIfCanceled();
                                    if (watch.ElapsedMilliseconds > 300) return false;
                                }
                                var p = ToDoubleArray(edge.GetClosestPointOn(origin[0],origin[1],origin[2]));
                                if (!Cg23Finite3(p)) return false;
                                var delta = Subtract(p.Take(3).ToArray(), origin);
                                double z = Dot(axis,delta);
                                double r = Length(InPlane(delta,axis));
                                if (r > Math.Max(probe.RadiusM, .0005) + PositionToleranceM ||
                                    Math.Abs(z) > .02+probe.AxialLength*.5) continue;
                                var curve = (Curve)edge.GetCurve();
                                edges.Add((z,r,outer,curve.IsLine()?"line":curve.IsCircle()?"round":"other",InPlane(delta,axis),Dot(normal,axis)));
                            }
                        }
                    }
                    foreach (var edge in edges.OrderBy(e=>e.Z).Take(15))
                        data.Add((edge.Outer?"outer":"inner")+"/"+edge.Type+" z="+Millimeters(edge.Z)+" r="+Millimeters(edge.R));
                    var near = edges.Where(e=>e.R<probe.RadiusM).OrderBy(e=>e.Z).ToList();
                    if (near.Count != 2 || near.Any(e=>!e.Outer || e.Type!="line") ||
                        near[0].Sign*near[1].Sign >= 0 ||
                        Distance(near[0].Foot,near[1].Foot) > PositionToleranceM ||
                        Math.Min(Math.Abs(near[0].Z),Math.Abs(near[1].Z)) >
                            .5*probe.AxialLength + AdjacentFaceGapM + PositionToleranceM) continue;
                    double halfSpan=(near.Last().Z-near.First().Z)*.5;
                    if (halfSpan < Cg2MinMaterialSpanM) continue;
                    var mid=Add(origin, Scale(axis,near.First().Z+halfSpan));
                    double core=LocalDiskFraction(body,axis,mid,Math.Min(probe.RadiusM*.25,.0005),1.4*halfSpan);
                    data.Add("core="+core.ToString("F8",CultureInfo.InvariantCulture));
                    if (core < .99999) continue;
                    bool cut = false;
                    double rOuter = probe.RadiusM*.95;
                    foreach(double dt in new[]{-.65,0,.65})
                    {
                        ThrowIfCanceled();
                        if (watch.ElapsedMilliseconds > 300) return false;
                        double portion=LocalDiskFraction(body,axis,Add(mid,Scale(axis,dt*halfSpan)),rOuter,Math.Min(.0001,.5*halfSpan));
                        data.Add("fill@"+Millimeters(rOuter)+"="+portion.ToString("F6",CultureInfo.InvariantCulture));
                        if (portion > .001 && portion < .999) cut = true;
                    }
                    if (!cut) continue;
                    data.Add("LOCAL_CORE_AT_OUTER_EDGE");
                    return true;
                }
                return false;
            }
            catch (OperationCanceledException) {throw;}
            catch (Exception e) {data.Add("error="+e.Message);return false;}
            finally
            {
                sectionTrace.Add(string.Join("\t",row.Id,row.SourceOccurrence,row.TargetOccurrence,Coordinates(probe.Center),
                    Millimeters(2*probe.RadiusM),Millimeters(probe.AxialLength),watch.ElapsedMilliseconds,string.Join(" / ",data)));
            }
        }

        private static Body2 CopyBodyInAssembly(Component2 component, string name)
        {
            var bodies = ToObjectArray(component.GetBodies3((int)swBodyType_e.swSolidBody, out _)).OfType<Body2>().ToArray();
            for (int i = 0; i < bodies.Length; i++)
            {
                if (ResolveBodyIdentity(bodies[i], i) != name) continue;
                var copy = (Body2)bodies[i].Copy();
                if (!copy.ApplyTransform(component.Transform2)) throw new InvalidOperationException("Body transform");
                return copy;
            }
            throw new InvalidOperationException("Body identity");
        }

        private static Body2[] IntersectTemporaryBodies(Body2 body, Body2 tool)
        {
            var common = body.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, tool, out int code);
            if (code == (int)swBodyOperationError_e.swBodyOperationNoIntersect ||
                code == (int)swBodyOperationError_e.swBodyOperationDisjointBodies) return Array.Empty<Body2>();
            var regions = ToObjectArray(common).OfType<Body2>().ToArray();
            if (code != (int)swBodyOperationError_e.swBodyOperationNoError || regions.Length == 0)
                throw new InvalidOperationException("Intersection unavailable " + code);
            return regions;
        }

        private void MeasureLocalInterference(CheckHoleCg2ExpectedHoleRow row, HoleAxis probe)
        {
            try
            {
                var modeler = (IModeler)swApp.GetModeler();
                double half = probe.AxialLength * .5;
                var start = Subtract(probe.Center, Scale(probe.Direction, half));
                var cylinder = (Body2)modeler.CreateBodyFromCyl(start.Concat(probe.Direction)
                    .Concat(new[] { probe.RadiusM + .0015, 2 * half }).ToArray());
                var target = CopyBodyInAssembly(reportComponents[row.TargetOccurrence], row.IntentHitBody);
                var bounded = IntersectTemporaryBodies(target, cylinder);
                double mm3 = 0;
                double targetMm3 = 0;
                foreach (var piece in bounded)
                {
                    targetMm3 += ToDoubleArray(piece.GetMassProperties(1))[3] * 1e9;
                    var source = CopyBodyInAssembly(reportComponents[row.SourceOccurrence], probe.BodyName);
                    foreach (var common in IntersectTemporaryBodies(source, piece))
                        mm3 += ToDoubleArray(common.GetMassProperties(1))[3] * 1e9;
                }
                if (double.IsNaN(mm3) || double.IsInfinity(mm3) || mm3 < 0)
                    throw new InvalidOperationException("Intersection volume unavailable");
                localInterferenceById[row.Id] = mm3;
                localInterference.Add(string.Join("\t", row.Id, row.TargetOccurrence, Coordinates(probe.Center),
                    Millimeters(2 * probe.RadiusM), Millimeters(2 * half), targetMm3.ToString("F6", CultureInfo.InvariantCulture),
                    mm3.ToString("F6", CultureInfo.InvariantCulture)));
            }
            catch (Exception ex) { localInterference.Add(row.Id + "\tERROR " + ex.Message); }
        }

        private static bool SameMeasuredAxis(HoleAxis first, HoleAxis second)
        {
            return first != null && second != null
                && AxisAngleDeg(first.Direction, second.Direction) <= AngleToleranceDeg
                && TransverseCenterDistance(first, second) <= PositionToleranceM;
        }

        private static bool IsCopyAtSameStation(HoleAxis first, HoleAxis second)
        {
            return SameMeasuredAxis(first, second) && first.RepeatedRoundKey != null
                && first.RepeatedRoundKey == second.RepeatedRoundKey
                && Distance(first.Center, second.Center) <= SameHolePositionToleranceM;
        }

        private static bool FindRelatedLayer(CheckHoleCg2ExpectedHoleRow row, HoleAxis source,
            List<HoleAxis> holes, List<PatternIssue> issues, out bool alreadyNg, out double? offsetMm)
        {
            alreadyNg = false;
            offsetMm = null;
            var center = Scale(Add(row.Cg23EntryWorldM, row.Cg23ExitWorldM), 0.5);
            var paired = new HashSet<HoleAxis>();
            foreach (var issue in issues)
            {
                if (issue.IsMissingHole || issue.ExpectedHole == null || issue.ActualHole == null) continue;
                var other = IsCopyAtSameStation(source, issue.ActualHole) ? issue.ExpectedHole
                    : IsCopyAtSameStation(source, issue.ExpectedHole) ? issue.ActualHole : null;
                if (other == null) continue;
                foreach (var target in holes)
                {
                    if (target.ComponentOccurrence != row.TargetOccurrence || target.BodyName != row.IntentHitBody ||
                        !SameMeasuredAxis(other, target) || !AreFarHoleSizesCompatible(source, target) ||
                        Math.Abs(Dot(Subtract(target.Center, center), source.Direction)) > PositionToleranceM ||
                        !AreHoleLayersAdjacent(other, target, out _) && other != target) continue;
                    if (target == other) alreadyNg = true;
                    paired.Add(target);
                }
            }
            if (paired.Count != 1) return false;
            offsetMm = TransverseCenterDistance(source, paired.Single()) * 1000;
            return true;
        }

        private sealed class AdjacentReviewPoint
        {
            public CheckHoleCg2ExpectedHoleRow Candidate;
            public HoleAxis Source;
            public bool Supported;
            public bool Covered;
            public double? OffsetMm;
        }

        private readonly List<AdjacentReviewPoint> adjacentReviewPoints = new List<AdjacentReviewPoint>();

        private void ResolveAdjacentReviews(List<MissingHoleEvidence> evidence, IntentScopeReader scope)
        {
            var confirmed = new List<AdjacentReviewPoint>();
            var keep = new HashSet<int>();
            foreach (var point in adjacentReviewPoints.OrderBy(p => p.Candidate.SourceOccurrence.Count(c => c == '/'))
                .ThenBy(p => p.Candidate.SourceOccurrence, StringComparer.OrdinalIgnoreCase))
            {
                var row = point.Candidate;
                var prior = confirmed.FirstOrDefault(other => other.Candidate.TargetOccurrence == row.TargetOccurrence
                    && other.Candidate.IntentHitBody == row.IntentHitBody
                    && IsCopyAtSameStation(other.Source, point.Source)
                    && Distance(other.Candidate.Cg23EntryWorldM, row.Cg23EntryWorldM) <= SameHolePositionToleranceM
                    && Distance(other.Candidate.Cg23ExitWorldM, row.Cg23ExitWorldM) <= SameHolePositionToleranceM);
                bool boss = bossRings.Contains(row.Id);
                bool measured = localInterferenceById.TryGetValue(row.Id, out double volume);
                bool interference = boss && measured && volume > 1e-6;
                string decision = point.Covered ? "COVERED_BY_NG"
                    : boss && !measured ? "INTERSECTION_UNVERIFIED"
                    : boss && !interference && !point.Supported ? "NO_LOCAL_INTERFERENCE"
                    : !point.Supported && !interference ? "NO_JOINT_EVIDENCE"
                    : prior != null ? "SAME_POINT_" + prior.Candidate.Id
                    : interference ? "LOCAL_INTERFERENCE" : "REVIEW";
                if (decision == "REVIEW" || decision == "LOCAL_INTERFERENCE") { confirmed.Add(point); keep.Add(row.Id); }
                if (!point.Covered)
                {
                    var item = evidence.First(e => e.Id == row.Id);
                    if (!interference && keep.Contains(row.Id)) item.AdjacentLayerOffsetMm = point.OffsetMm;
                    if (interference && keep.Contains(row.Id))
                    {
                        item.LocalInterferenceMm3 = volume;
                        item.InterferenceGroupKey = string.Join("|", "INTERFERENCE", item.Source, item.Target,
                            row.IntentHitBody, point.Source.BodyName, Coordinates(point.Source.Direction),
                            Millimeters(Dot(point.Source.Direction, point.Source.Center)));
                    }
                    if (!keep.Contains(row.Id))
                        item.DiagnosticReasonCode = decision;
                    else if (item.Existing == MissingHoleExisting.None && item.ReviewRejection == null
                        && (item.LocalInterferenceMm3.HasValue || item.AdjacentLayerOffsetMm.HasValue))
                    {
                        var location = scope.ForPosition(row, point.Source, point.Source, item.Position.Array(), out _);
                        if (location != null)
                        {
                            // Keep measured exceptions in a different book from required/missing-hole decisions.
                            string book = MissingHoleRuleStore.Hash("check-hole-review-v1", location.AssemblyKey);
                            string kind = item.LocalInterferenceMm3.HasValue ? "interference" : "offset";
                            string key = MissingHoleRuleStore.Hash(book, location.Key, point.Source.BodyName, kind);
                            double reading = item.LocalInterferenceMm3 ?? item.AdjacentLayerOffsetMm.Value;
                            if (MissingHolePoint.Finite(reading) && reading > 0)
                                item.ReviewScope = new MissingHoleScope(book, key, MissingHoleRuleStore.Hash(key,
                                    location.Fingerprint, reading.ToString("F6", CultureInfo.InvariantCulture), row.Cg24State));
                        }
                    }
                }
                reviewDecisions.Add(string.Join("\t", row.Id, row.SourceOccurrence, row.TargetOccurrence,
                    Coordinates(point.Source.Center), decision));
            }
            adjacentReviewPoints.Clear();
        }

        private void InspectCircularRim(CheckHoleCg2ExpectedHoleRow row, Edge edge, Body2 owner, double[] midpoint, double[] direction)
        {
            var curve = (Curve)edge.GetCurve();
            var circle = ToDoubleArray(curve.CircleParams);
            var normal = Normalize(circle.Skip(3).Take(3).ToArray());
            var delta = Subtract(circle.Take(3).ToArray(), midpoint);
            var faces = new List<string>();
            foreach (var face in ToObjectArray(edge.GetTwoAdjacentFaces2()).OfType<Face2>())
            {
                var surface = (Surface)face.GetSurface();
                string kind = surface.IsCylinder() ? (face.FaceInSurfaceSense() ? "bore" : "boss") :
                    surface.IsPlane() ? "plane" : surface.IsCone() ? "cone" : "other";
                if (kind == "boss" && Length(InPlane(delta, direction)) <= PositionToleranceM
                    && AxisAngleDeg(direction, normal) <= AngleToleranceDeg && SafeBodyName(owner) == row.IntentHitBody)
                    bossRings.Add(row.Id);
                if (RecordReviewTrace) faces.Add(kind);
            }
            if (!RecordReviewTrace) return;
            rimTrace.Add(string.Join("\t", row.Id, row.TargetOccurrence, SafeBodyName(owner), row.IntentHitBody,
                Millimeters(2 * circle[6]), Millimeters(Length(InPlane(delta, direction))),
                Millimeters(Dot(direction, delta)), AxisAngleDeg(direction, normal).ToString("F3", CultureInfo.InvariantCulture),
                string.Join(";", faces)));
        }

        // A two-dimensional array is not a matched row. Only use it as review
        // evidence at a verified contact, never to extend the Stack or Pattern search.
        private static string ContactArrayGroup(CheckHoleCg2ExpectedHoleRow row, HoleAxis probe,
            List<HoleAxis> holes, Dictionary<string, List<PatternAnchorPair>> matches)
        {
            bool forward = string.Compare(row.SourceOccurrence, row.TargetOccurrence, StringComparison.OrdinalIgnoreCase) < 0;
            string pairKey = forward ? row.SourceOccurrence + " <-> " + row.TargetOccurrence
                : row.TargetOccurrence + " <-> " + row.SourceOccurrence;
            if (!matches.TryGetValue(pairKey, out var pairs) || pairs.Count < 3 ||
                string.IsNullOrEmpty(probe.BodyName) || !IsDirection(probe.Direction)) return null;

            double[] target = Scale(Add(row.Cg23EntryWorldM, row.Cg23ExitWorldM), .5);
            double[] axis = Normalize(probe.Direction);
            if (Dot(Subtract(target, probe.Center), axis) < 0) axis = Scale(axis, -1);
            double depth = Distance(row.Cg23EntryWorldM, row.Cg23ExitWorldM);
            double[] contact = Add(probe.Center, Scale(axis, probe.AxialLength * .5));
            if (Distance(contact, Subtract(target, Scale(axis, depth * .5))) > SameHolePositionToleranceM)
                return null;
            double diameter = 2 * probe.RadiusM;
            bool OnSheet(HoleAxis h, bool source)
            {
                return h != null && h.Source == HoleSource.AnalyticCylinder && !h.IsSlot && !h.IsSlotEnd
                    && h.ComponentOccurrence == (source ? row.SourceOccurrence : row.TargetOccurrence)
                    && h.BodyName == (source ? probe.BodyName : row.IntentHitBody)
                    && IsPoint(h.Center) && IsDirection(h.Direction)
                    && AxisAngleDeg(h.Direction, axis) <= AngleToleranceDeg
                    && Math.Abs(2 * h.RadiusM - diameter) <= SameHolePositionToleranceM
                    && Math.Abs(h.AxialLength - (source ? probe.AxialLength : depth)) <= SameHolePositionToleranceM
                    && Math.Abs(Dot(Subtract(h.Center, source ? probe.Center : target), axis)) <= SameHolePositionToleranceM;
            }
            var usedSources = new HashSet<HoleAxis>();
            var usedTargets = new HashSet<HoleAxis>();
            var centers = new List<double[]>();
            foreach (var pair in pairs)
            {
                HoleAxis first = forward ? pair.First : pair.Second;
                HoleAxis second = forward ? pair.Second : pair.First;
                if (!OnSheet(first, true) || !OnSheet(second, false)
                    || !TryGetClosestMouthPair(first, second, out var a, out var b)
                    || Distance(a, b) > SameHolePositionToleranceM) continue;
                if (!usedSources.Add(first) || !usedTargets.Add(second) || first == probe) return null;
                centers.Add(a);
            }
            // All like-sized target bores must already have a unique counterpart.
            // A displaced opening on the target is evidence against an obstruction.
            if (centers.Count < 3 || centers.Count != holes.Count(h => OnSheet(h, false))
                || 2 * centers.Count <= holes.Count(h => OnSheet(h, true))) return null;

            var origin = centers[0];
            var far = centers.OrderByDescending(p => Distance(origin, p)).First();
            if (Distance(origin, far) < diameter) return null;
            var transverse = Cross(axis, Normalize(Subtract(far, origin)));
            if (centers.Max(p => Math.Abs(Dot(Subtract(p, origin), transverse))) < diameter) return null;
            double spacing = 0;
            for (int i = 0; i < centers.Count; i++)
            {
                double nearest = double.PositiveInfinity;
                for (int j = 0; j < centers.Count; j++)
                {
                    if (i == j) continue;
                    var along = Subtract(centers[j], centers[i]);
                    double length = Length(along);
                    if (length < diameter - SameHolePositionToleranceM) return null;
                    nearest = Math.Min(nearest, length);
                    // Do not extrapolate any existing linear row past its endpoints.
                    double[] delta = Subtract(contact, centers[i]);
                    if (Dot(delta, along) < 0 && Length(Cross(delta, along)) <= PositionToleranceM * length)
                        return null;
                }
                spacing = Math.Max(spacing, nearest);
            }
            if (centers.Min(p => Distance(p, contact)) - diameter > spacing) return null;
            return string.Join("|", "CONTACT", row.SourceOccurrence, row.TargetOccurrence, probe.BodyName,
                row.IntentHitBody, Millimeters(diameter), Coordinates(axis), Millimeters(Dot(axis, contact)));
        }

        private static bool PossibleProductionRow(CheckHoleCg2ExpectedHoleRow row, List<HoleAxis> holes)
        {
            if (row.MatingPath != null || row.IntentHint != null) return true;
            if (!Cg2TryGetSourceIndex(row.SourceHoleLabel, holes.Count, out var index)) return true;
            var hole = holes[index];
            var gap = IntentSlabGapM(hole, row.Cg23EntryWorldM, row.Cg23ExitWorldM);
            return gap.HasValue && gap.Value <= AdjacentFaceGapM + PositionToleranceM
                && IntentHasSolidMatingLayer(row, hole, hole);
        }

        private static string Millimeters(double value)
            => (1000 * value).ToString("F6", CultureInfo.InvariantCulture);

        private static string Coordinates(double[] value)
            => IsPoint(value) ? string.Join(",", value.Select(Millimeters)) : "";

        private void TraceReviewCandidate(CheckHoleCg2ExpectedHoleRow row, HoleAxis probe, List<HoleAxis> holes,
            double[] point, double? gap, bool supported, bool eligible, bool nearOpening, MissingHoleExisting existing,
            Dictionary<string, List<PatternAnchorPair>> pairs)
        {
            string first = row.SourceOccurrence, second = row.TargetOccurrence;
            var key = string.Compare(first, second, StringComparison.OrdinalIgnoreCase) < 0
                ? first + " <-> " + second : second + " <-> " + first;
            int anchorCount = pairs.TryGetValue(key, out var anchors) ? anchors.Count : 0;
            var near = new List<string>();
            if (eligible && probe != null)
            {
                foreach (var other in holes)
                {
                    if (other.ComponentOccurrence != row.TargetOccurrence
                        || AxisAngleDeg(probe.Direction, other.Direction) > SearchAngleToleranceDeg) continue;
                    double offset = TransverseCenterDistance(probe, other);
                    double depth = Math.Abs(Dot(Subtract(other.Center, point), probe.Direction));
                    if (offset > .040 || depth > .020) continue;
                    near.Add(string.Join("/", other.BodyName == row.IntentHitBody ? "same" : "other",
                        other.Source, Millimeters(offset), Millimeters(depth),
                        Millimeters(2 * other.RadiusM), Millimeters(other.AxialLength),
                        AreFarHoleSizesCompatible(probe, other), Coordinates(other.Center)));
                }
            }
            candidateTrace.Add(string.Join("\t", row.Id, first, second, row.IntentHitBody, row.SourceHoleLabel,
                probe?.Source, probe == null ? "" : Millimeters(probe.RadiusM*2), Coordinates(probe?.Center),
                Coordinates(probe?.Direction), Coordinates(point), Coordinates(row.Cg23EntryWorldM),
                Coordinates(row.Cg23ExitWorldM), gap.HasValue ? Millimeters(gap.Value) : "", row.MaterialEvidence,
                row.Cg23State, row.Cg24State, eligible, nearOpening, supported, anchorCount,
                row.MatingPath != null, existing, row.Cg24NearestBoundaryRadialMm.ToString("F3", CultureInfo.InvariantCulture),
                row.Cg24FacesVisited, row.Cg24EdgeSamples, string.Join(";", near)));
        }

        private void ResetReviewEvidence()
        {
            boundaryTrace = null;
            adjacentReviewPoints.Clear();
            sectionTrace.Clear();
            candidateTrace.Clear();
            rimTrace.Clear();
            localInterference.Clear();
            reviewDecisions.Clear();
            bossRings.Clear();
            localInterferenceById.Clear();
        }

        [System.Diagnostics.Conditional("DEBUG")]
        private void SaveReviewTrace()
        {
            if (!RecordReviewTrace) return;
            try
            {
                var header = "id\tsource\ttarget\tbody\thole\tshape\tdiam\torigin\taxis\tpoint\tentry\texit\tgap\tmaterial\tcounterpart\tboundary\teligible\tnear\tspan\tanchors\tmatePath\tprior\tnearest\tfaces\tedges\topenings";
                File.WriteAllText(ReviewTracePrefix + ".time",boundaryTrace ?? "");
                File.WriteAllLines(ReviewTracePrefix + ".sections.tsv",new[] {"id\tsource\ttarget\tcenter\tdiam\tlength\tms\tmeasurement"}.Concat(sectionTrace));
                File.WriteAllLines(ReviewTracePrefix + ".tsv",new[] {header}.Concat(candidateTrace));
                File.WriteAllLines(ReviewTracePrefix + ".loops.tsv",new[] {"id\ttarget\tbody\thit\tdiameter\toffset\tdepth\tangle\tfaces"}.Concat(rimTrace));
                File.WriteAllLines(ReviewTracePrefix + ".decision.tsv",new[] {"id\tsource\ttarget\tposition\tdecision"}.Concat(reviewDecisions));
                File.WriteAllLines(ReviewTracePrefix + ".volume.tsv",new[] {"id\ttarget\tsourceCenter\tsourceDia\tlength\ttargetMm3\toverlapMm3"}.Concat(localInterference));
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[CH_REVIEW] Trace failed: " + ex.Message); }
        }
    }
}
