// CG2 / PART RELATIONS V1 — READ-ONLY SPATIAL SCREENING.
// C# 7.3 / .NET Framework 4.8 / SOLIDWORKS.
// AABB is broad-phase ONLY: overlap or axis crossing does NOT prove solid
// contact, material removal, intended fastening, or a missing-hole NG.
// No selection, feature edits, Part edits, master decisions, or production NG.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands
{
    internal sealed class CheckHoleCg2RelationRow
    {
        public int Id { get; set; }
        public string FirstOccurrence { get; set; }
        public string SecondOccurrence { get; set; }
        public double BoxSeparationMm { get; set; }
        public string Evidence { get; set; }
        public string Confidence { get; set; }
    }

    internal sealed class CheckHoleCg2ExpectedHoleRow
    {
        public int Id { get; set; }
        public string SourceOccurrence { get; set; }
        public string TargetOccurrence { get; set; }
        public string SourceHoleLabel { get; set; }
        public double BoxSeparationMm { get; set; }
        public double AxisToBoxMm { get; set; }
        // Read-only diagnosis: nearest detected target hole axis, NOT AABB distance.
        public int TargetHoleAxisCount { get; set; }
        public double NearestTargetAxisRadialMm { get; set; } // -1 when unavailable
        public double NearestTargetAxisAngleDeg { get; set; } // -1 when unavailable
        public string Classification { get; set; }
        public string Reason { get; set; }
        // Actual BREP solid-body ray intersection evidence. Not an NG verdict.
        public string MaterialEvidence { get; set; }
        internal string IntentHint { get; set; }
        internal CheckHoleMatingPath MatingPath { get; set; }
        internal string IntentHitBody { get; set; }
        internal bool IntentUniqueAdjacentSlab { get; set; }
        internal int IntentSameSlabProbes { get; set; }
        // CG2.3 — read-only assembly-space slab snapshots, metres.
        // Internal data is not part of production CSV or NG.
        public double[] Cg23EntryWorldM { get; set; }
        public double[] Cg23ExitWorldM { get; set; }
        public string Cg23State { get; set; }
        public string Cg23Reason { get; set; }
        public int Cg23LocalTargetAxisCount { get; set; }
        public double Cg23NearestLocalRadialMm { get; set; }
        public double Cg23NearestLocalAxialGapMm { get; set; }
        public double Cg23NearestLocalAngleDeg { get; set; }
        // CG2.4 read-only topology evidence. NOT production missing-hole results.
        public string Cg24State { get; set; }
        public string Cg24Reason { get; set; }
        public int Cg24TargetDetectedAxesTotal { get; set; }
        public int Cg24NearbyCircularInnerLoops { get; set; }
        public int Cg24NearbyComplexInnerLoops { get; set; }
        public int Cg24NearbyOuterLoops { get; set; }
        public double Cg24NearestBoundaryRadialMm { get; set; }
        public double Cg24NearestBoundaryAxialGapMm { get; set; }
        public int Cg24FacesVisited { get; set; }
        public int Cg24EdgeSamples { get; set; }
        // CG3.1: diagnostic review priority ONLY. Never a production NG verdict.
        public int Cg31ReviewPriority { get; set; }
        public string Cg31State { get; set; }
        public string Cg31Reason { get; set; }
        public string Cg31Verdict { get; set; }
        // CG3.2 read-only link to existing NG. Never a new Missing Hole NG.
        public string Cg32State { get; set; }
        public string Cg32LinkedNg { get; set; }
        public string Cg32LinkedNgLabel { get; set; }
        public double Cg32NearestNgRadialMm { get; set; }
        public string Cg32Reason { get; set; }
        public string Cg32Verdict { get; set; }
        // CG3.3: observed OK paired holes and repeated candidate pitch. REVIEW ONLY.
        public int Cg33ObservedPairCount { get; set; }
        public int Cg33RowCount { get; set; }
        public double Cg33RowPitchMm { get; set; }
        public double Cg33NearestPairedHoleMm { get; set; }
        public string Cg33State { get; set; }
        public string Cg33Reason { get; set; }
        public string Cg33Verdict { get; set; }
        public double MaterialSpanMm { get; set; }
        public int MaterialHitCount { get; set; }
        // CG2.2 diagnostic-only geometry; never used to assign production NG.
        public string Cg22SourceCenterWorldMm { get; set; }
        public string Cg22SourceAxisWorld { get; set; }
        public string Cg22HitEntryWorldMm { get; set; }
        public string Cg22HitExitWorldMm { get; set; }
        public string Cg22EntryNormalWorld { get; set; }
        internal double[] OverlayEntryNormalWorld, OverlayExitNormalWorld;
        public double? Cg22AbsoluteNormalDotAxis { get; set; }
        public double? Cg22IncidenceDeg { get; set; }
        public string Cg22GeometryStatus { get; set; }
        public double Cg22ProbeRadiusMm { get; set; }
        public int Cg22ProbeSolidCount { get; set; }
        public int Cg22ProbeVoidCount { get; set; }
        public int Cg22ProbeUnknownCount { get; set; }
        public string Cg22ProbeStatus { get; set; }
    }

    internal sealed class CheckHoleCg2Report
    {
        internal readonly Dictionary<string, double[]> OverlayBounds = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        public int TotalOccurrenceCount;
        public int EligibleComponentCount;
        public int ComponentsWithBounds;
        public int ComponentsWithoutDetectedHoles;
        public int SkippedOrUnreadableCount;
        public int SubassemblyContainerCount;
        public int UnresolvedLeafOccurrenceCount;
        public int ComparedComponentPairs;
        public int TestedHoleRelations;
        public int RecordedNearbyPairs;
        public int CandidateCount;
        public bool IsPartial;
        public string CoverageStatus;
        public int BrepRayTestedCount;
        public int BrepSolidEvidenceCount;
        public int BrepNoAxisHitCount;
        public int BrepLocalEdgeCount;
        public int BrepUnknownCount;
        public int BrepNotTestedCount;
        public readonly List<CheckHoleCg2RelationRow> NearbyPairs =
            new List<CheckHoleCg2RelationRow>();
        public readonly List<CheckHoleCg2ExpectedHoleRow> ExpectedHoleCandidates =
            new List<CheckHoleCg2ExpectedHoleRow>();
        public readonly List<string> Warnings = new List<string>();
    }

    public sealed partial class CheckAssemblyHole
    {
        // These CG2 diagnostic bounds are NOT position or angle NG tolerances.
        private const double Cg2NearBoxGapM = 0.002;    // broad-phase AABB gap: 2 mm
        private const double Cg2AxisBoxPadM = 0.0005;   // 0.5 mm for broad phase
        private const double Cg2MaxAxisReachM = 0.060;  // 60 mm around source hole
        // Only suppress a counterpart already coaxial within PRODUCTION OK tolerances.
// 4mm / 3deg previously hid misaligned diagnostic candidates.
        private const double Cg2KnownHoleRadialM = PositionToleranceM;
        private const double Cg2KnownHoleAngleDeg = AngleToleranceDeg;
        private const int Cg2MaxBroadPhaseElapsedMs = 60000;
        private const int Cg2MaxPairChecks = 300000;
        private const int Cg2MaxHoleChecks = 500000;
        private const int Cg2MaxStoredPairs = 1500;
        private const int Cg2MaxStoredCandidates = 2000;

        private sealed class Cg2Box
        {
            public string Occurrence;
            public double[] Min;
            public double[] Max;
        }

        /// <summary>
        /// Scans ALL eligible component OCCURRENCES including those with zero
        /// detected holes. Returns low-confidence AABB candidates for CG3/CG4
        /// investigation. Nothing here creates or changes production NG.
        /// </summary>
        private CheckHoleCg2Report BuildCg2PartRelations(
            AssemblyDoc assembly, List<HoleAxis> holes,
            Dictionary<(int HoleNumber, string Target), CheckHoleMatingPath> matingPaths)
        {
            if (assembly == null) throw new ArgumentNullException("assembly");
            if (holes == null) throw new ArgumentNullException("holes");

            CheckHoleCg2Report report = new CheckHoleCg2Report();
            Stopwatch cg2Timer = Stopwatch.StartNew();
            // SOLIDWORKS GetComponents(false) includes nested child occurrences.
            // Classify leaf Parts; never treat a Subassembly container as solid.
            object[] components = ToObjectArray(assembly.GetComponents(false));
            report.TotalOccurrenceCount = components.Length;
            var boxes = new List<Cg2Box>();
            var indexed = new Dictionary<string, Cg2Box>(StringComparer.OrdinalIgnoreCase);
            var byOccurrence = holes.Where(h => h != null)
                .GroupBy(h => h.ComponentOccurrence ?? "", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < components.Length; i++)
            {
                if ((i & 31) == 0)
                {
                    ThrowIfCanceled();
                    if (cg2Timer.ElapsedMilliseconds >= Cg2MaxBroadPhaseElapsedMs)
                    {
                        report.IsPartial = true;
                        Cg2Warn(report, "CG2 AABB time budget reached during component scan.");
                        break;
                    }
                }
                Component2 component = components[i] as Component2;
                if (!IsUsableComponent(component))
                {
                    report.SkippedOrUnreadableCount++;
                    continue;
                }
                bool isSubassembly;
                if (!Cg2IsResolvedPartOccurrence(component, out isSubassembly))
                {
                    if (isSubassembly)
                        report.SubassemblyContainerCount++;
                    else
                    {
                        report.SkippedOrUnreadableCount++;
                        report.UnresolvedLeafOccurrenceCount++;
                        if (report.UnresolvedLeafOccurrenceCount <= 3)
                            Cg2Warn(report, "Unresolved physical Part occurrence: " +
                                SafeComponentName(component));
                    }
                    continue;
                }
                report.EligibleComponentCount++;
                string occurrence = SafeComponentName(component);
                if (string.IsNullOrWhiteSpace(occurrence) || indexed.ContainsKey(occurrence))
                {
                    report.SkippedOrUnreadableCount++;
                    Cg2Warn(report, "Empty or repeated component occurrence identity; skipped.");
                    continue;
                }

                try
                {
                    // Component2.GetBox returns *approximate assembly-space* AABB.
                    // Do not use it as proof of actual material intersection.
                    double[] raw = ToDoubleArray(component.GetBox(false, false));
                    Cg2Box b = Cg2ReadBox(occurrence, raw);
                    if (b == null)
                    {
                        report.SkippedOrUnreadableCount++;
                        Cg2Warn(report, "Invalid bounding box: " + occurrence);
                        continue;
                    }
                    boxes.Add(b);
                    indexed.Add(occurrence, b);
                    report.OverlayBounds[occurrence] = raw;
                    if (!byOccurrence.ContainsKey(occurrence))
                        report.ComponentsWithoutDetectedHoles++;
                }
                catch (Exception ex)
                {
                    report.SkippedOrUnreadableCount++;
                    Cg2Warn(report, "Cannot read bounds for " + occurrence + ": " + ex.GetType().Name);
                }
            }

            boxes.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Occurrence, b.Occurrence));
            var adjacent = new Dictionary<string, List<Tuple<Cg2Box, double>>>(
                StringComparer.OrdinalIgnoreCase);
            bool pairBudgetExhausted = false;
            for (int i = 0; i < boxes.Count && !pairBudgetExhausted; i++)
            {
                if ((i & 31) == 0) ThrowIfCanceled();
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    if ((j & 127) == 0 &&
                        cg2Timer.ElapsedMilliseconds >= Cg2MaxBroadPhaseElapsedMs)
                    {
                        report.IsPartial = true;
                        pairBudgetExhausted = true;
                        Cg2Warn(report, "CG2 AABB time budget reached during pair scan.");
                        break;
                    }
                    if (report.ComparedComponentPairs >= Cg2MaxPairChecks)
                    {
                        report.IsPartial = true;
                        pairBudgetExhausted = true;
                        break;
                    }
                    report.ComparedComponentPairs++;
                    double gap = Cg2BoxGap(boxes[i], boxes[j]);
                    if (gap > Cg2NearBoxGapM) continue;
                    report.RecordedNearbyPairs++;
                    Cg2AddNeighbor(adjacent, boxes[i], boxes[j], gap);
                    Cg2AddNeighbor(adjacent, boxes[j], boxes[i], gap);
                    if (report.NearbyPairs.Count < Cg2MaxStoredPairs)
                    {
                        report.NearbyPairs.Add(new CheckHoleCg2RelationRow
                        {
                            Id = report.NearbyPairs.Count + 1,
                            FirstOccurrence = boxes[i].Occurrence,
                            SecondOccurrence = boxes[j].Occurrence,
                            BoxSeparationMm = gap * 1000.0,
                            Evidence = "AABB_NEAR_ONLY",
                            Confidence = "CANDIDATE_REVIEW"
                        });
                    }
                    else report.IsPartial = true;
                }
            }

            // Reserve BREP coverage for positions with an established mating path.
            var seededPaths = new HashSet<(int HoleNumber, string Target)>();
            foreach (var path in matingPaths)
            {
                if (!indexed.TryGetValue(path.Key.Target, out var target)) continue;
                var hole = holes[path.Key.HoleNumber - 1];
                if (!Cg2AxisCrossesBoxNear(hole.Center, hole.Direction, target, out double distanceOnAxis)
                    || byOccurrence.TryGetValue(path.Key.Target, out var targetHoles)
                        && targetHoles.Any(other => Cg2LikelyKnownCounterpart(hole, other))) continue;
                if (report.ExpectedHoleCandidates.Count >= Cg2MaxStoredCandidates)
                {
                    report.IsPartial = true;
                    Cg2Warn(report, "Mating-path candidate limit reached.");
                    break;
                }
                report.CandidateCount++;
                report.ExpectedHoleCandidates.Add(new CheckHoleCg2ExpectedHoleRow
                {
                    Id = report.ExpectedHoleCandidates.Count + 1,
                    SourceOccurrence = hole.ComponentOccurrence,
                    TargetOccurrence = target.Occurrence,
                    SourceHoleLabel = "Hole#" + path.Key.HoleNumber.ToString(CultureInfo.InvariantCulture),
                    AxisToBoxMm = distanceOnAxis,
                    NearestTargetAxisRadialMm = -1,
                    NearestTargetAxisAngleDeg = -1,
                    Classification = "CHECK_ONLY",
                    Reason = "Đường lắp đã ghép tới mặt mate kế tiếp.",
                    MatingPath = path.Value
                });
                seededPaths.Add((path.Key.HoleNumber, target.Occurrence));
            }

            int sourceHoleId = 0;
            bool holeBudgetExhausted = false;
            foreach (HoleAxis hole in holes)
            {
                if ((sourceHoleId++ & 63) == 0)
                {
                    ThrowIfCanceled();
                    if (cg2Timer.ElapsedMilliseconds >= Cg2MaxBroadPhaseElapsedMs)
                    {
                        report.IsPartial = true;
                        Cg2Warn(report, "CG2 AABB time budget reached during hole scan.");
                        break;
                    }
                }
                if (!Cg2ValidVector(hole == null ? null : hole.Center) ||
                    !Cg2ValidVector(hole.Direction)) continue;

                string source = hole.ComponentOccurrence ?? "";
                List<Tuple<Cg2Box, double>> neighbors;
                if (!adjacent.TryGetValue(source, out neighbors)) continue;

                foreach (Tuple<Cg2Box, double> n in neighbors)
                {
                    if ((report.TestedHoleRelations & 127) == 0 &&
                        cg2Timer.ElapsedMilliseconds >= Cg2MaxBroadPhaseElapsedMs)
                    {
                        report.IsPartial = true;
                        holeBudgetExhausted = true;
                        Cg2Warn(report, "CG2 AABB time budget reached during neighbor scan.");
                        break;
                    }
                    if (report.TestedHoleRelations >= Cg2MaxHoleChecks)
                    {
                        report.IsPartial = true;
                        holeBudgetExhausted = true;
                        break;
                    }
                    report.TestedHoleRelations++;
                    if (seededPaths.Contains((sourceHoleId, n.Item1.Occurrence))) continue;

                    double distanceOnAxis;
                    if (!Cg2AxisCrossesBoxNear(hole.Center, hole.Direction,
                        n.Item1, out distanceOnAxis)) continue;

                    List<HoleAxis> targetHoles;
                    if (byOccurrence.TryGetValue(n.Item1.Occurrence, out targetHoles)
                        && targetHoles.Any(h => Cg2LikelyKnownCounterpart(hole, h)))
                        continue;

                    report.CandidateCount++;
                    if (report.ExpectedHoleCandidates.Count < Cg2MaxStoredCandidates)
                    {
                        // Read-only axis-to-axis measurement. No NG decision change.
                        int validTargetAxes = 0;
                        double nearestRadialMm = -1.0;
                        double nearestAngleDeg = -1.0;
                        if (targetHoles != null)
                        {
                            foreach (HoleAxis targetHole in targetHoles)
                            {
                                double radialMm, angleDeg;
                                if (!Cg2TryMeasureAxisSeparation(hole, targetHole,
                                    out radialMm, out angleDeg))
                                    continue;
                                validTargetAxes++;
                                if (nearestRadialMm < 0 || radialMm < nearestRadialMm)
                                {
                                    nearestRadialMm = radialMm;
                                    nearestAngleDeg = angleDeg;
                                }
                            }
                        }
                        report.ExpectedHoleCandidates.Add(new CheckHoleCg2ExpectedHoleRow
                        {
                            Id = report.ExpectedHoleCandidates.Count + 1,
                            SourceOccurrence = source,
                            TargetOccurrence = n.Item1.Occurrence,
                            SourceHoleLabel = "Hole#" + sourceHoleId.ToString(CultureInfo.InvariantCulture),
                            BoxSeparationMm = n.Item2 * 1000.0,
                            AxisToBoxMm = distanceOnAxis * 1000.0,
                            TargetHoleAxisCount = validTargetAxes,
                            NearestTargetAxisRadialMm = nearestRadialMm,
                            NearestTargetAxisAngleDeg = nearestAngleDeg,
                            Classification = "CHECK_ONLY",
                            Reason = "Axis crosses approximate component bounding box; " +
                                "actual material/contact/fastening intent NOT verified."
                        });
                    }
                    else report.IsPartial = true;
                }
                if (holeBudgetExhausted) break;
            }

            report.ComponentsWithBounds = boxes.Count;
            if (report.SkippedOrUnreadableCount > 0 ||
                report.IsPartial || boxes.Count == 0)
                report.CoverageStatus = "PARTIAL_UNVERIFIED";
            else
                report.CoverageStatus = "BBOX_SCREENED_NOT_MATERIAL_VERIFIED";

            // Explicitly communicate if all boxes are screened but there is
            // still NO proof of contact, mate, solid at axis, or missing hole.
            return report;
        }

        private static void Cg2Warn(CheckHoleCg2Report report, string warning)
        {
            if (report.Warnings.Count < 20)
                report.Warnings.Add(warning);
        }

        // GetComponents(false) already returns descendants of Subassemblies.
        // The assembly occurrence itself is NOT a physical material target.
        // Unresolved/invalid components must remain PARTIAL, not NO_HOLE.
        private static bool Cg2IsResolvedPartOccurrence(
            Component2 component, out bool isSubassembly)
        {
            isSubassembly = false;
            if (component == null) return false;
            try
            {
                ModelDoc2 model = component.GetModelDoc2() as ModelDoc2;
                if (model is PartDoc) return true;
                isSubassembly = model is AssemblyDoc;
            }
            catch { /* fail closed: unknown component type */ }
            return false;
        }

        private static Cg2Box Cg2ReadBox(string occurrence, double[] raw)
        {
            if (raw == null || raw.Length < 6) return null;
            var min = new double[3];
            var max = new double[3];
            for (int k = 0; k < 3; k++)
            {
                if (double.IsNaN(raw[k]) || double.IsInfinity(raw[k]) ||
                    double.IsNaN(raw[k + 3]) || double.IsInfinity(raw[k + 3]))
                    return null;
                min[k] = Math.Min(raw[k], raw[k + 3]);
                max[k] = Math.Max(raw[k], raw[k + 3]);
            }
            return new Cg2Box { Occurrence = occurrence, Min = min, Max = max };
        }

        private static double Cg2BoxGap(Cg2Box a, Cg2Box b)
        {
            double squared = 0;
            for (int k = 0; k < 3; k++)
            {
                double sep = Math.Max(0, Math.Max(a.Min[k] - b.Max[k], b.Min[k] - a.Max[k]));
                squared += sep * sep;
            }
            return Math.Sqrt(squared);
        }

        private static void Cg2AddNeighbor(
            Dictionary<string, List<Tuple<Cg2Box, double>>> neighbors,
            Cg2Box from, Cg2Box to, double gap)
        {
            List<Tuple<Cg2Box, double>> list;
            if (!neighbors.TryGetValue(from.Occurrence, out list))
            {
                list = new List<Tuple<Cg2Box, double>>();
                neighbors.Add(from.Occurrence, list);
            }
            list.Add(Tuple.Create(to, gap));
        }

        private static bool Cg2ValidVector(double[] v)
        {
            return v != null && v.Length >= 3 &&
                !v.Take(3).Any(d => double.IsNaN(d) || double.IsInfinity(d));
        }

        private static bool Cg2AxisCrossesBoxNear(
            double[] center, double[] direction, Cg2Box target, out double minAbsAxialDistance)
        {
            minAbsAxialDistance = double.PositiveInfinity;
            double lengthSq = direction[0]*direction[0] +
                direction[1]*direction[1] + direction[2]*direction[2];
            if (lengthSq < 1e-16) return false;
            double invLen = 1.0 / Math.Sqrt(lengthSq);
            double tmin = -double.MaxValue, tmax = double.MaxValue;
            for (int k = 0; k < 3; k++)
            {
                double d = direction[k] * invLen;
                double lo = target.Min[k] - Cg2AxisBoxPadM;
                double hi = target.Max[k] + Cg2AxisBoxPadM;
                if (Math.Abs(d) < 1e-12)
                {
                    if (center[k] < lo || center[k] > hi) return false;
                    continue;
                }
                double a = (lo - center[k]) / d;
                double b = (hi - center[k]) / d;
                if (a > b) { double swap = a; a = b; b = swap; }
                tmin = Math.Max(tmin, a);
                tmax = Math.Min(tmax, b);
                if (tmin > tmax) return false;
            }
            minAbsAxialDistance = tmin <= 0 && tmax >= 0
                ? 0 : Math.Min(Math.Abs(tmin), Math.Abs(tmax));
            return minAbsAxialDistance <= Cg2MaxAxisReachM;
        }

        // Radial offset between two detected HOLE AXES in assembly coordinates.
        // AABB AxisToBoxMm is axial distance and must not be used as hole offset.
        private static bool Cg2TryMeasureAxisSeparation(
            HoleAxis source, HoleAxis target, out double radialMm, out double angleDeg)
        {
            radialMm = -1.0;
            angleDeg = -1.0;
            if (source == null || target == null ||
                !Cg2ValidVector(source.Center) || !Cg2ValidVector(source.Direction) ||
                !Cg2ValidVector(target.Center) || !Cg2ValidVector(target.Direction))
                return false;

            double aSq = 0, bSq = 0, dot = 0;
            double projection = 0, distanceSq = 0;
            for (int k = 0; k < 3; k++)
            {
                double a = source.Direction[k], b = target.Direction[k];
                double delta = target.Center[k] - source.Center[k];
                aSq += a * a;
                bSq += b * b;
                dot += a * b;
                projection += delta * a;
                distanceSq += delta * delta;
            }
            if (aSq < 1e-16 || bSq < 1e-16) return false;
            double radialSq = Math.Max(0.0,
                distanceSq - projection * projection / aSq);
            double cosine = Math.Max(0.0, Math.Min(1.0,
                Math.Abs(dot) / Math.Sqrt(aSq * bSq)));
            radialMm = Math.Sqrt(radialSq) * 1000.0;
            angleDeg = Math.Acos(cosine) * 180.0 / Math.PI;
            return !(double.IsNaN(radialMm) || double.IsInfinity(radialMm) ||
                double.IsNaN(angleDeg) || double.IsInfinity(angleDeg));
        }

        private static bool Cg2LikelyKnownCounterpart(HoleAxis a, HoleAxis b)
        {
            if (b == null || !Cg2ValidVector(b.Center) ||
                !Cg2ValidVector(b.Direction)) return false;
            double alenSq = a.Direction.Take(3).Sum(d => d*d);
            double blenSq = b.Direction.Take(3).Sum(d => d*d);
            if (alenSq < 1e-16 || blenSq < 1e-16) return false;
            double dot = 0, projection = 0, distanceSq = 0;
            for (int k = 0; k < 3; k++)
            {
                dot += a.Direction[k] * b.Direction[k];
                double delta = b.Center[k] - a.Center[k];
                projection += delta * a.Direction[k];
                distanceSq += delta*delta;
            }
            double cosine = Math.Min(1.0, Math.Abs(dot) / Math.Sqrt(alenSq * blenSq));
            if (Math.Acos(cosine) * 180.0 / Math.PI > Cg2KnownHoleAngleDeg)
                return false;
            double radialSq = Math.Max(0, distanceSq - projection*projection/alenSq);
            return radialSq <= Cg2KnownHoleRadialM * Cg2KnownHoleRadialM;
        }
    }
}
