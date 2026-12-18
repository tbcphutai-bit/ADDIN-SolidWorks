using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands.AutoFrameJoint
{
    /// <summary>
    /// Two-tier acyclic parametric linking
    /// for <see cref="AutoFrameJointLayerSolver"/>:
    /// <list type="bullet">
    ///   <item>
    ///     <description>
    ///       The scrap closure follows the linked seam of its own cut. The transverse strip boundaries
    ///       <c>l0</c>/<c>l2</c> use a longitudinal base-flange edge.
    ///     </description>
    ///   </item>
    ///   <item>
    ///     <description>
    ///       <b>Stage 1 (Master / Winner):</b> Cut seam <c>l1</c> links strictly to Frame 2's immutable
    ///       <c>SMBaseFlange</c> uncut longitudinal edges (<c>COLINEAR -&gt;</c>, <c>COINCIDENT -&gt;</c> two-point
    ///       miter, geometric bisector construction for unequal-width miter, or <c>ATPIERCE -&gt;</c>) — NEVER
    ///       to Frame 2's <c>AFJ_*</c> cut features. Skin-split sibling slices on the same strip link <c>COLINEAR</c>
    ///       to their own exact <c>0.0000 mm</c> sibling cut edge on the same part.
    ///     </description>
    ///   </item>
    ///   <item>
    ///     <description>
    ///       <b>Stage 2 (Slave / Loser):</b> Cut seam <c>l1</c> links strictly one-way (<c>-&gt;</c>) to Frame 1's
    ///       already-committed live solid edges (<c>COLINEAR -&gt;</c>, <c>PARALLEL -&gt; + COINCIDENT -&gt; + gap</c>,
    ///       or <c>ATPIERCE -&gt; + gap</c>).
    ///     </description>
    ///   </item>
    /// </list>
    /// Feature-level dependency chain is strictly acyclic:
    /// <c>Frame 2 (AFJ cuts) -&gt; Frame 1 (AFJ cuts) -&gt; Frame 2 (SMBaseFlange ONLY) -&gt; ∅</c>.
    /// </summary>
    internal static partial class AutoFrameJointLayerSolver
    {
        #region Pure-Math Kernel for Two-Tier Edge Selection (COM-Free)

        internal enum PeerLinkKind
        {
            None = 0,
            ParallelCollinear = 1,
            ParallelOffset = 2,
            PierceCoincident = 3,
            PierceOffset = 4,
            MiterTwoPoint = 5,
            MiterOnePointBisector = 6,
            OwnSketchPointCoincident = 7,
            OwnSketchPointOffset = 8
        }

        internal sealed class PeerEdgeCandidate
        {
            internal int Index;
            internal double[] E0World;
            internal double[] E1World;
            internal double Length;
            internal double BendReach;
        }

        internal sealed class PeerLinkPlan
        {
            internal PeerLinkKind Kind;
            internal int CandidateIndex;
            internal int SecondaryCandidateIndex = -1;
            internal bool BisectorAnchorAtQ0;
            internal bool IsOwnPartEdge;
            internal double Distance;
            internal double SignedDistance;
            internal double OutOfPlaneDistance;
            internal double LongitudinalGap;
            internal double EdgeLength;
            internal double[] PierceWorld;
            internal double OffsetAtQ0;
            internal double OffsetAtQ1;
            internal bool HasMiterEdgeOffset => OffsetAtQ0 > 0 || OffsetAtQ1 > 0;
        }

        internal static class OneWayLinkMath
        {
            internal const double MaxLinkDistance = 0.0020;             // 2.0 mm max gap to qualify as governing peer edge
            internal const double MinEdgeLength = 0.0004;               // 0.4 mm minimum linear edge length
            internal const double MinBaseLongitudinalLength = 0.0040;   // 4.0 mm minimum immutable SMBaseFlange longitudinal edge
            internal const double CollinearTolerance = 1e-6;            // < 0.001 mm treated as exact flush/collinear
            internal const double MiterPointOnEdgeTolerance = 2e-5;     // 0.02 mm exact corner intersection tolerance
            internal const double MaxLongitudinalGap = 0.060;           // 60 mm max along-seam separation (Slave -> Master Cut)
            internal const double MaxMasterLongitudinalGap = 0.250;     // 250 mm max along-seam separation (Master -> Slave BaseFlange)
            internal const double MaxOutOfPlaneDistance = 0.250;        // 250 mm max profile depth separation

            /// <summary>
            /// Stage 2 (Slave -&gt; Master Finished Cut): selects the single most stable straight linear edge
            /// on the committed Master solid to drive Loser's cut seam <c>l1</c> (<paramref name="q0World"/> -&gt;
            /// <paramref name="q1World"/>) on sketch plane (<paramref name="skOriginWorld"/>, <paramref name="skNormalWorld"/>).
            /// </summary>
            internal static PeerLinkPlan SelectBestPeerEdgeLink(
                IList<PeerEdgeCandidate> candidates,
                double[] skOriginWorld, double[] skNormalWorld,
                double[] q0World, double[] q1World,
                double[] axisTowardScrapWorld,
                bool straightCut, double fitGap)
            {
                return SelectParallelOrPierceLink(
                    candidates, skOriginWorld, skNormalWorld, q0World, q1World,
                    axisTowardScrapWorld, straightCut, fitGap, MaxLongitudinalGap, preferZeroDistance: false);
            }

            /// <summary>
            /// Stage 1 (Master -&gt; Slave Immutable <c>SMBaseFlange</c>): selects how Master's cut seam
            /// <c>l1</c> (<paramref name="q0World"/> -&gt; <paramref name="q1World"/>) constrains against
            /// Slave's immutable uncut longitudinal <c>SMBaseFlange</c> edges:
            /// <list type="number">
            ///   <item><description><c>ParallelCollinear</c> / <c>ParallelOffset</c> (bevels, flanges, butt closures).</description></item>
            ///   <item><description><c>MiterTwoPoint</c> (exact 2-edge intersection at <c>Q0</c> and <c>Q1</c>).</description></item>
            ///   <item><description><c>MiterOnePointBisector</c> (unequal-width miter anchored at outer corner <c>Q_far</c> + geometric bisector).</description></item>
            ///   <item><description><c>PierceCoincident</c> / <c>PierceOffset</c> (straight vertical walls pierced by Slave longitudinal edge).</description></item>
            /// </list>
            /// </summary>
            internal static PeerLinkPlan SelectBestMasterBaseEdgeLink(
                IList<PeerEdgeCandidate> slaveBaseEdges,
                double[] skOriginWorld, double[] skNormalWorld,
                double[] q0World, double[] q1World,
                double[] masterAxisTowardScrapWorld,
                bool straightCut)
            {
                if (slaveBaseEdges == null || slaveBaseEdges.Count == 0 ||
                    skOriginWorld == null || skNormalWorld == null ||
                    q0World == null || q1World == null || masterAxisTowardScrapWorld == null)
                {
                    return null;
                }

                double[] nSk = LayerMath.Unit(skNormalWorld);
                double[] l1Vec = LayerMath.Sub(q1World, q0World);
                double l1Len = LayerMath.Norm(l1Vec);
                if (l1Len <= 1e-6) return null;
                double[] dL1 = LayerMath.Mul(l1Vec, 1.0 / l1Len);

                // Priority 1: Parallel to l1 (all bevel flanges, lips, and unequal-width butt closures).
                PeerLinkPlan par = SelectParallelOnlyLink(
                    slaveBaseEdges, skOriginWorld, nSk, q0World, q1World, dL1,
                    masterAxisTowardScrapWorld, 0.0, MaxMasterLongitudinalGap, preferZeroDistance: true);
                if (par != null)
                    return par;

                // Priority 2 & 3: Angled Miter Web (l1 non-parallel to Slave's in-plane longitudinal edges).
                if (!straightCut)
                {
                    PeerLinkPlan miter = SelectMiterBaseEdgeLink(
                        slaveBaseEdges, skOriginWorld, nSk, q0World, q1World, dL1, masterAxisTowardScrapWorld);
                    if (miter != null)
                        return miter;
                }

                // Priority 4: Straight vertical wall pierced by Slave's longitudinal edge.
                if (straightCut)
                {
                    return SelectPierceOnlyLink(
                        slaveBaseEdges, skOriginWorld, nSk, q0World, q1World, dL1,
                        masterAxisTowardScrapWorld, 0.0, MaxMasterLongitudinalGap, preferZeroDistance: true);
                }

                return null;
            }

            /// <summary>
            /// Selects an exact <c>0.0000 mm</c> coplanar collinear edge (for same-strip <c>_LOW</c>/<c>_HIGH</c>
            /// sibling slices) or exact <c>0.0000 mm</c> pierce edge (for miter branch-cap walls) from
            /// Master's OWN already-cut solid edges (zero external references, zero angle drift).
            /// </summary>
            internal static PeerLinkPlan SelectOwnPartExactCutLink(
                IList<PeerEdgeCandidate> ownCutEdges,
                double[] skOriginWorld, double[] skNormalWorld,
                double[] q0World, double[] q1World,
                double[] axisTowardScrapWorld,
                bool straightCut)
            {
                if (!straightCut || ownCutEdges == null || ownCutEdges.Count == 0 ||
                    skOriginWorld == null || skNormalWorld == null ||
                    q0World == null || q1World == null || axisTowardScrapWorld == null)
                {
                    return null;
                }

                double[] nSk = LayerMath.Unit(skNormalWorld);
                double[] l1Vec = LayerMath.Sub(q1World, q0World);
                double l1Len = LayerMath.Norm(l1Vec);
                if (l1Len <= 1e-6) return null;
                double[] dL1 = LayerMath.Mul(l1Vec, 1.0 / l1Len);

                // 1. Exact coplanar COLINEAR edge on the same strip (e.g., _LOW/_HIGH opposite-skin sibling).
                PeerLinkPlan par = SelectParallelOnlyLink(
                    ownCutEdges, skOriginWorld, nSk, q0World, q1World, dL1,
                    axisTowardScrapWorld, 0.0, 0.080, preferZeroDistance: true);
                if (par != null && par.Kind == PeerLinkKind.ParallelCollinear && par.OutOfPlaneDistance <= 2e-5)
                {
                    par.IsOwnPartEdge = true;
                    return par;
                }

                // 2. Exact 0.0000 mm ATPIERCE edge from an earlier cut on this same part (e.g., MITER_WEB branch cap).
                PeerLinkPlan pierce = SelectPierceOnlyLink(
                    ownCutEdges, skOriginWorld, nSk, q0World, q1World, dL1,
                    axisTowardScrapWorld, 0.0, 0.030, preferZeroDistance: true);
                if (pierce != null && pierce.Kind == PeerLinkKind.PierceCoincident)
                {
                    pierce.IsOwnPartEdge = true;
                    return pierce;
                }

                return null;
            }

            private static PeerLinkPlan SelectParallelOrPierceLink(
                IList<PeerEdgeCandidate> candidates,
                double[] skOriginWorld, double[] skNormalWorld,
                double[] q0World, double[] q1World,
                double[] axisTowardScrapWorld,
                bool straightCut, double targetGap, double maxLongGap, bool preferZeroDistance)
            {
                if (candidates == null || candidates.Count == 0 ||
                    skOriginWorld == null || skNormalWorld == null ||
                    q0World == null || q1World == null || axisTowardScrapWorld == null)
                {
                    return null;
                }

                double[] nSk = LayerMath.Unit(skNormalWorld);
                double[] l1Vec = LayerMath.Sub(q1World, q0World);
                double l1Len = LayerMath.Norm(l1Vec);
                if (l1Len <= 1e-6) return null;
                double[] dL1 = LayerMath.Mul(l1Vec, 1.0 / l1Len);

                PeerLinkPlan par = SelectParallelOnlyLink(
                    candidates, skOriginWorld, nSk, q0World, q1World, dL1,
                    axisTowardScrapWorld, targetGap, maxLongGap, preferZeroDistance);
                if (par != null) return par;

                if (!straightCut) return null;

                return SelectPierceOnlyLink(
                    candidates, skOriginWorld, nSk, q0World, q1World, dL1,
                    axisTowardScrapWorld, targetGap, maxLongGap, preferZeroDistance);
            }

            private static PeerLinkPlan SelectParallelOnlyLink(
                IList<PeerEdgeCandidate> candidates,
                double[] skOriginWorld, double[] nSk,
                double[] q0World, double[] q1World, double[] dL1,
                double[] axisTowardScrapWorld,
                double targetGap, double maxLongGap, bool preferZeroDistance)
            {
                double l1Len = LayerMath.Norm(LayerMath.Sub(q1World, q0World));
                double[] mL1 = LayerMath.Unit(LayerMath.Cross(nSk, dL1));
                if (LayerMath.Dot(mL1, axisTowardScrapWorld) < 0.0)
                    mL1 = LayerMath.Mul(mL1, -1.0);

                var parallelHits = new List<PeerLinkPlan>();
                foreach (var c in candidates)
                {
                    if (c == null || c.E0World == null || c.E1World == null) continue;
                    double[] eVec = LayerMath.Sub(c.E1World, c.E0World);
                    double eLen = LayerMath.Norm(eVec);
                    if (eLen < MinEdgeLength) continue;
                    double[] dE = LayerMath.Mul(eVec, 1.0 / eLen);

                    if (Math.Abs(LayerMath.Dot(dE, nSk)) > 1e-4) continue;
                    if (Math.Abs(LayerMath.Dot(dE, dL1)) < 0.99999) continue;

                    double zDist0 = Math.Abs(LayerMath.Dot(LayerMath.Sub(c.E0World, skOriginWorld), nSk));
                    double zDist1 = Math.Abs(LayerMath.Dot(LayerMath.Sub(c.E1World, skOriginWorld), nSk));
                    double zDist = 0.5 * (zDist0 + zDist1);
                    if (zDist > MaxOutOfPlaneDistance) continue;

                    double[] e0Rel = LayerMath.Sub(c.E0World, q0World);
                    double[] e0InPlane = LayerMath.Sub(e0Rel, LayerMath.Mul(nSk, LayerMath.Dot(e0Rel, nSk)));
                    double signedDist = LayerMath.Dot(e0InPlane, mL1);
                    double dist2D = Math.Abs(signedDist);
                    if (dist2D > MaxLinkDistance) continue;

                    double t0 = LayerMath.Dot(LayerMath.Sub(c.E0World, q0World), dL1);
                    double t1 = LayerMath.Dot(LayerMath.Sub(c.E1World, q0World), dL1);
                    double tMin = Math.Min(t0, t1);
                    double tMax = Math.Max(t0, t1);
                    double longGap = 0.0;
                    if (tMax < 0.0) longGap = -tMax;
                    else if (tMin > l1Len) longGap = tMin - l1Len;
                    if (longGap > maxLongGap) continue;

                    parallelHits.Add(new PeerLinkPlan
                    {
                        Kind = dist2D < CollinearTolerance ? PeerLinkKind.ParallelCollinear : PeerLinkKind.ParallelOffset,
                        CandidateIndex = c.Index,
                        Distance = dist2D,
                        SignedDistance = signedDist,
                        OutOfPlaneDistance = zDist,
                        LongitudinalGap = longGap,
                        EdgeLength = eLen
                    });
                }

                if (parallelHits.Count == 0) return null;

                if (preferZeroDistance)
                {
                    return parallelHits
                        .OrderBy(h => h.Kind == PeerLinkKind.ParallelCollinear ? 0 : 1)
                        .ThenBy(h => Math.Round(h.Distance, 6))
                        .ThenBy(h => Math.Round(h.OutOfPlaneDistance, 4))
                        .ThenBy(h => Math.Round(h.LongitudinalGap, 4))
                        .ThenByDescending(h => h.EdgeLength)
                        .First();
                }

                return parallelHits
                    .OrderBy(h => h.SignedDistance >= -1e-5 ? 0 : 1)
                    .ThenBy(h => (h.Kind == PeerLinkKind.ParallelCollinear || Math.Abs(h.Distance - targetGap) <= 5e-5) ? 0 : 1)
                    .ThenBy(h => Math.Round(Math.Abs(h.Distance - targetGap), 5))
                    .ThenBy(h => Math.Round(h.OutOfPlaneDistance, 4))
                    .ThenBy(h => Math.Round(h.LongitudinalGap, 4))
                    .ThenByDescending(h => h.EdgeLength)
                    .First();
            }

            private static PeerLinkPlan SelectPierceOnlyLink(
                IList<PeerEdgeCandidate> candidates,
                double[] skOriginWorld, double[] nSk,
                double[] q0World, double[] q1World, double[] dL1,
                double[] axisTowardScrapWorld,
                double targetGap, double maxLongGap, bool preferZeroDistance)
            {
                double l1Len = LayerMath.Norm(LayerMath.Sub(q1World, q0World));
                double[] mL1 = LayerMath.Unit(LayerMath.Cross(nSk, dL1));
                if (LayerMath.Dot(mL1, axisTowardScrapWorld) < 0.0)
                    mL1 = LayerMath.Mul(mL1, -1.0);

                var pierceHits = new List<PeerLinkPlan>();
                double[] l1Mid = LayerMath.Mul(LayerMath.Add(q0World, q1World), 0.5);
                foreach (var c in candidates)
                {
                    if (c == null || c.E0World == null || c.E1World == null) continue;
                    double[] eVec = LayerMath.Sub(c.E1World, c.E0World);
                    double eLen = LayerMath.Norm(eVec);
                    if (eLen < MinEdgeLength) continue;
                    double[] dE = LayerMath.Mul(eVec, 1.0 / eLen);

                    double denom = LayerMath.Dot(dE, nSk);
                    if (Math.Abs(denom) <= 0.10) continue;

                    double s = LayerMath.Dot(LayerMath.Sub(skOriginWorld, c.E0World), nSk) / denom;
                    if (!LayerMath.Finite(s) || s < -0.005 || s > eLen + 0.005) continue;

                    double[] pWorld = LayerMath.Add(c.E0World, LayerMath.Mul(dE, s));
                    double signedDist = LayerMath.Dot(LayerMath.Sub(pWorld, q0World), mL1);
                    double distAx = Math.Abs(signedDist);
                    if (distAx > MaxLinkDistance) continue;

                    double tAlong = LayerMath.Dot(LayerMath.Sub(pWorld, q0World), dL1);
                    double longGap = 0.0;
                    if (tAlong < 0.0) longGap = -tAlong;
                    else if (tAlong > l1Len) longGap = tAlong - l1Len;
                    if (longGap > maxLongGap) continue;

                    pierceHits.Add(new PeerLinkPlan
                    {
                        Kind = distAx < CollinearTolerance ? PeerLinkKind.PierceCoincident : PeerLinkKind.PierceOffset,
                        CandidateIndex = c.Index,
                        Distance = distAx,
                        SignedDistance = signedDist,
                        OutOfPlaneDistance = LayerMath.Norm(LayerMath.Sub(pWorld, l1Mid)),
                        LongitudinalGap = longGap,
                        EdgeLength = eLen,
                        PierceWorld = pWorld
                    });
                }

                if (pierceHits.Count == 0) return null;

                if (preferZeroDistance)
                {
                    return pierceHits
                        .OrderBy(h => h.Kind == PeerLinkKind.PierceCoincident ? 0 : 1)
                        .ThenBy(h => Math.Round(h.Distance, 6))
                        .ThenBy(h => Math.Round(h.LongitudinalGap, 4))
                        .ThenBy(h => Math.Round(h.OutOfPlaneDistance, 4))
                        .ThenByDescending(h => h.EdgeLength)
                        .First();
                }

                return pierceHits
                    .OrderBy(h => h.SignedDistance >= -1e-5 ? 0 : 1)
                    .ThenBy(h => Math.Round(Math.Abs(h.Distance - targetGap), 5))
                    .ThenBy(h => Math.Round(h.LongitudinalGap, 4))
                    .ThenBy(h => Math.Round(h.OutOfPlaneDistance, 4))
                    .ThenByDescending(h => h.EdgeLength)
                    .First();
            }

            private static PeerLinkPlan SelectMiterBaseEdgeLink(
                IList<PeerEdgeCandidate> slaveBaseEdges,
                double[] skOriginWorld, double[] nSk,
                double[] q0World, double[] q1World, double[] dL1,
                double[] masterAxisTowardScrapWorld)
            {
                var q0Hits = new List<Tuple<PeerEdgeCandidate, double, double, double[]>>(); // cand, dist2D, zDist, dEIn
                var q1Hits = new List<Tuple<PeerEdgeCandidate, double, double, double[]>>();

                foreach (var c in slaveBaseEdges)
                {
                    if (c == null || c.E0World == null || c.E1World == null) continue;
                    double[] eVec = LayerMath.Sub(c.E1World, c.E0World);
                    double eLen = LayerMath.Norm(eVec);
                    if (eLen < MinEdgeLength) continue;
                    double[] dE = LayerMath.Mul(eVec, 1.0 / eLen);

                    // Must be parallel to sketch plane and NOT parallel to l1 (true angled miter).
                    if (Math.Abs(LayerMath.Dot(dE, nSk)) > 1e-4) continue;
                    if (Math.Abs(LayerMath.Dot(dE, dL1)) > 0.999) continue;

                    double zDist = 0.5 * (
                        Math.Abs(LayerMath.Dot(LayerMath.Sub(c.E0World, skOriginWorld), nSk)) +
                        Math.Abs(LayerMath.Dot(LayerMath.Sub(c.E1World, skOriginWorld), nSk)));
                    if (zDist > MaxOutOfPlaneDistance) continue;

                    double[] dEIn = LayerMath.Unit(LayerMath.Sub(dE, LayerMath.Mul(nSk, LayerMath.Dot(dE, nSk))));
                    double[] nEIn = LayerMath.Unit(LayerMath.Cross(nSk, dEIn));

                    double d0 = Math.Abs(LayerMath.Dot(LayerMath.Sub(q0World, c.E0World), nEIn));
                    double d1 = Math.Abs(LayerMath.Dot(LayerMath.Sub(q1World, c.E0World), nEIn));
                    if (d0 <= MiterPointOnEdgeTolerance)
                        q0Hits.Add(Tuple.Create(c, d0, zDist, dEIn));
                    if (d1 <= MiterPointOnEdgeTolerance)
                        q1Hits.Add(Tuple.Create(c, d1, zDist, dEIn));
                }

                var bestQ0 = q0Hits
                    .OrderBy(h => Math.Round(h.Item2, 6))
                    .ThenBy(h => Math.Round(h.Item3, 4))
                    .ThenByDescending(h => h.Item1.Length)
                    .FirstOrDefault();
                var bestQ1 = q1Hits
                    .OrderBy(h => Math.Round(h.Item2, 6))
                    .ThenBy(h => Math.Round(h.Item3, 4))
                    .ThenByDescending(h => h.Item1.Length)
                    .FirstOrDefault();

                // Case A: Exact Two-Point Miter (both Q0 and Q1 lie on two distinct parallel Slave longitudinal lines!).
                if (bestQ0 != null && bestQ1 != null && bestQ0.Item1.Index != bestQ1.Item1.Index)
                {
                    double[] nE = LayerMath.Unit(LayerMath.Cross(nSk, bestQ0.Item4));
                    double lineSep = Math.Abs(LayerMath.Dot(LayerMath.Sub(bestQ1.Item1.E0World, bestQ0.Item1.E0World), nE));
                    if (lineSep >= 1e-4)
                    {
                        return new PeerLinkPlan
                        {
                            Kind = PeerLinkKind.MiterTwoPoint,
                            CandidateIndex = bestQ0.Item1.Index,
                            SecondaryCandidateIndex = bestQ1.Item1.Index,
                            Distance = Math.Max(bestQ0.Item2, bestQ1.Item2),
                            OutOfPlaneDistance = Math.Max(bestQ0.Item3, bestQ1.Item3),
                            EdgeLength = Math.Min(bestQ0.Item1.Length, bestQ1.Item1.Length)
                        };
                    }
                }

                // Case B: One-Point Unequal-Width Miter Bisector (e.g. Winner narrower than Loser, HasButtClosureL).
                var single = bestQ1 ?? bestQ0;
                if (single != null)
                {
                    bool anchorAtQ0 = (bestQ1 == null);
                    double[] dBis = anchorAtQ0 ? dL1 : LayerMath.Mul(dL1, -1.0);
                    double[] uW = LayerMath.Unit(LayerMath.Sub(
                        LayerMath.Mul(masterAxisTowardScrapWorld, -1.0),
                        LayerMath.Mul(nSk, LayerMath.Dot(LayerMath.Mul(masterAxisTowardScrapWorld, -1.0), nSk))));

                    double[] dEPos = single.Item4;
                    double[] dENeg = LayerMath.Mul(dEPos, -1.0);
                    double alignPos = BisectorAlignment(uW, dEPos, dBis);
                    double alignNeg = BisectorAlignment(uW, dENeg, dBis);
                    if (Math.Max(alignPos, alignNeg) > 0.99995)
                    {
                        var bendAnchor = FindProjectedBendEdge(slaveBaseEdges, single.Item1,
                            anchorAtQ0 ? q1World : q0World, nSk);
                        if (bendAnchor != null)
                        {
                            return new PeerLinkPlan
                            {
                                Kind = PeerLinkKind.MiterTwoPoint,
                                CandidateIndex = anchorAtQ0 ? single.Item1.Index : bendAnchor.Item1.Index,
                                SecondaryCandidateIndex = anchorAtQ0 ? bendAnchor.Item1.Index : single.Item1.Index,
                                BisectorAnchorAtQ0 = anchorAtQ0,
                                OffsetAtQ0 = anchorAtQ0 ? 0 : bendAnchor.Item2,
                                OffsetAtQ1 = anchorAtQ0 ? bendAnchor.Item2 : 0,
                                Distance = bendAnchor.Item2
                            };
                        }
                        return new PeerLinkPlan
                        {
                            Kind = PeerLinkKind.MiterOnePointBisector,
                            CandidateIndex = single.Item1.Index,
                            BisectorAnchorAtQ0 = anchorAtQ0,
                            Distance = single.Item2,
                            OutOfPlaneDistance = single.Item3,
                            EdgeLength = single.Item1.Length
                        };
                    }
                }

                return null;
            }

            private static Tuple<PeerEdgeCandidate, double> FindProjectedBendEdge(
                IList<PeerEdgeCandidate> candidates, PeerEdgeCandidate exact, double[] endpoint, double[] normal)
            {
                double[] referenceDirection = LayerMath.Unit(LayerMath.Sub(exact.E1World, exact.E0World));
                Tuple<PeerEdgeCandidate, double> best = null;
                foreach (var candidate in candidates)
                {
                    if (candidate == null || candidate.Index == exact.Index || candidate.BendReach <= Eps) continue;
                    double[] span = LayerMath.Sub(candidate.E1World, candidate.E0World);
                    double extent = LayerMath.Norm(span);
                    if (extent < MinEdgeLength) continue;
                    double[] along = LayerMath.Mul(span, 1.0 / extent);
                    if (Math.Abs(LayerMath.Dot(along, normal)) > 1e-4 ||
                        Math.Abs(LayerMath.Dot(along, referenceDirection)) < 0.99999) continue;
                    double[] delta = LayerMath.Sub(endpoint, candidate.E0World);
                    double station = LayerMath.Dot(delta, along);
                    double offset = Math.Abs(LayerMath.Dot(delta, LayerMath.Unit(LayerMath.Cross(normal, along))));
                    if (station < -Eps || station > extent + Eps || offset <= Eps ||
                        offset > candidate.BendReach || Math.Abs(LayerMath.Dot(delta, normal)) > candidate.BendReach ||
                        (best != null && offset >= best.Item2)) continue;
                    best = Tuple.Create(candidate, offset);
                }
                return best;
            }

            internal static double BisectorAlignment(double[] uW, double[] uL, double[] dBis)
            {
                double[] sum = LayerMath.Add(uW, uL);
                double norm = LayerMath.Norm(sum);
                if (norm <= 1e-6) return 0.0;
                // Reversing a sketch segment does not change the bisector line.
                return Math.Abs(LayerMath.Dot(LayerMath.Mul(sum, 1.0 / norm), dBis));
            }
        }

        #endregion

        #region Own-Part Longitudinal Datum

        private const double WidthDatumTolerance = 5e-7;

        private sealed class StockWidthEdge
        {
            internal Edge Edge;
            internal double V, SkinDistance, Length;
        }

        private sealed class WidthBoundary
        {
            internal StockWidthEdge Near, MidpointOther;
            internal double Coordinate => MidpointOther == null ? Near.V : (Near.V + MidpointOther.V) / 2.0;
        }

        private sealed class SliceWidthReferences
        {
            internal WidthBoundary Low, High;
            internal StockEndReference End;
        }

        private sealed class StockEndReference
        {
            internal object Entity;
            internal double[] NativePoint;
            internal double Station;
        }

        private sealed class StockEndGuide
        {
            internal int SketchId;
            internal string SegmentId;
        }

        private static SliceWidthReferences ResolveSliceWidthReferences(ISldWorks app, OwnedPartMutation mut,
            LayerStrip strip, LayerSliceSpec slice)
        {
            // At a bend the silhouette edge can be on the adjacent skin, outside the selected Face2.
            double outerRadius = Math.Max(strip.DefaultRadius + strip.Thickness,
                Math.Max(strip.BendToPrevious?.OuterRadius ?? 0, strip.BendToNext?.OuterRadius ?? 0));
            double normalOff = slice.UseInnerSkin ? strip.Thickness : 0;
            var edges = new List<StockWidthEdge>();
            StockEndReference end = null;
            double bestEndDistance = double.PositiveInfinity;
            double sliceCenter = 0.5 * (slice.LowV + slice.HighV);
            foreach (Edge edge in ArrayOf(AfjNativeCutCommit.CurrentBody(mut.Part).GetEdges()).OfType<Edge>())
            {
                var curve = edge.GetCurve() as Curve;
                if (curve == null || !curve.IsLine()) continue;
                var v0 = edge.GetStartVertex() as Vertex;
                var v1 = edge.GetEndVertex() as Vertex;
                var p0 = v0?.GetPoint() as double[];
                var p1 = v1?.GetPoint() as double[];
                if (p0 == null || p1 == null || p0.Length < 3 || p1.Length < 3) continue;
                var delta = LayerMath.Sub(p1, p0);
                double length = LayerMath.Norm(delta);
                if (length < 1e-4) continue;

                var local = LayerMath.Sub(p0, strip.A);
                double v = LayerMath.Dot(local, strip.U);
                double distance = Math.Abs(LayerMath.Dot(local, strip.Normal) - normalOff);
                bool widthEdge = LayerMath.Norm(LayerMath.Cross(delta, strip.Axis)) <= WidthDatumTolerance &&
                    distance <= strip.Thickness + outerRadius + WidthDatumTolerance &&
                    v >= strip.PhysicalMinV - outerRadius && v <= strip.PhysicalMaxV + outerRadius;
                double station = LayerMath.Dot(p0, strip.Axis);
                double alongV = LayerMath.Dot(delta, strip.U);
                bool endEdge = Math.Abs(station - strip.High) <= WidthDatumTolerance &&
                    Math.Abs(LayerMath.Dot(p1, strip.Axis) - strip.High) <= WidthDatumTolerance && Math.Abs(alongV) >= 1e-4;
                if (!widthEdge && !endEdge) continue;

                var owners = ArrayOf(edge.GetTwoAdjacentFaces2()).OfType<Face2>().Select(f => f.GetFeature() as Feature).ToArray();
                if (owners.Length != 2 || owners.Any(owner => owner == null || !mut.OriginalFeatureIds.Contains(owner.GetID()) ||
                    (owner.Name ?? "").StartsWith("AFJ_", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (widthEdge)
                    edges.Add(new StockWidthEdge { Edge = edge, V = v, SkinDistance = distance, Length = length });
                if (endEdge)
                {
                    double fraction = LayerMath.Clamp((sliceCenter - v) / alongV, 0, 1);
                    var nearest = LayerMath.Add(p0, LayerMath.Mul(delta, fraction));
                    var centerAtEnd = StripNativePoint(strip, strip.High, sliceCenter, normalOff);
                    double endDistance = LayerMath.Norm(LayerMath.Sub(nearest, centerAtEnd));
                    if (endDistance < bestEndDistance)
                    {
                        end = new StockEndReference { Entity = edge, NativePoint = centerAtEnd, Station = strip.High };
                        bestEndDistance = endDistance;
                    }
                }
            }

            Need(edges.Count > 0, "APPLY: không tìm được cạnh dọc 3D của biên dạng để ràng buộc bề rộng " + slice.EvidenceId);
            if (end != null)
            {
                var edge = (mut.Component.GetCorrespondingEntity(end.Entity) ?? mut.Component.GetCorresponding(end.Entity)) as Edge;
                if (edge != null && app.IsSame(((IEntity)edge).GetComponent(), mut.Component) == (int)swObjectEquality.swObjectSame)
                    end.Entity = edge;
                else
                    end = null;
            }
            return new SliceWidthReferences
            {
                Low = ResolveWidthBoundary(app, mut, edges, strip, slice.LowV, slice.LowAtFlatMidpoint),
                High = ResolveWidthBoundary(app, mut, edges, strip, slice.HighV, slice.HighAtFlatMidpoint),
                End = end
            };
        }

        private static WidthBoundary ResolveWidthBoundary(ISldWorks app, OwnedPartMutation mut, List<StockWidthEdge> edges,
            LayerStrip strip, double target, bool useMidpoint)
        {
            StockWidthEdge near = NearestWidthEdge(edges, useMidpoint ? strip.FlatMinV : target);
            if (useMidpoint)
            {
                var far = NearestWidthEdge(edges, strip.FlatMaxV);
                if (far.V - near.V > 2 * WidthDatumTolerance)
                    return new WidthBoundary { Near = ContextWidthEdge(app, mut, near), MidpointOther = ContextWidthEdge(app, mut, far) };
                near = NearestWidthEdge(edges, target);
            }
            return new WidthBoundary { Near = ContextWidthEdge(app, mut, near) };
        }

        private static StockWidthEdge NearestWidthEdge(IEnumerable<StockWidthEdge> edges, double target)
        {
            return edges.OrderBy(edge => Math.Round(Math.Abs(edge.V - target) / WidthDatumTolerance))
                .ThenBy(edge => edge.SkinDistance).ThenByDescending(edge => edge.Length).First();
        }

        private static StockWidthEdge ContextWidthEdge(ISldWorks app, OwnedPartMutation mut, StockWidthEdge source)
        {
            var edge = (mut.Component.GetCorrespondingEntity(source.Edge) ?? mut.Component.GetCorresponding(source.Edge)) as Edge;
            Need(edge != null && app.IsSame(((IEntity)edge).GetComponent(), mut.Component) == (int)swObjectEquality.swObjectSame,
                "APPLY: không ánh xạ được cạnh 3D dùng ràng buộc bề rộng của Frame");
            return new StockWidthEdge { Edge = edge, V = source.V };
        }

        private static void BindWidthBoundary(ISldWorks app, ModelDoc2 assembly, Sketch sketch, WidthBoundary reference,
            double target, SketchSegment boundary, SketchPoint capPoint, SketchSegment cap,
            Func<double, double[]> atCap, Func<double[], double[]> toWorld, string evidence)
        {
            int collinear = (int)swConstraintType_e.swConstraintType_COLINEAR;
            int coincident = (int)swConstraintType_e.swConstraintType_COINCIDENT;
            int parallel = (int)swConstraintType_e.swConstraintType_PARALLEL;
            int midpoint = (int)swConstraintType_e.swConstraintType_ATMIDDLE;
            int perpendicular = (int)swConstraintType_e.swConstraintType_PERPENDICULAR;
            var stock = reference.Near.Edge;
            double offset = target - reference.Coordinate;
            bool atReference = Math.Abs(offset) <= WidthDatumTolerance;
            if (reference.MidpointOther == null && atReference)
            {
                if (IsRelationAllowed(sketch, collinear, boundary, stock))
                    AddSketchRelation(sketch, collinear, boundary, stock);
                else
                {
                    AddSketchRelation(sketch, parallel, boundary, stock);
                    AddSketchRelation(sketch, coincident, capPoint, stock);
                }
                Trace.WriteLine("[AFJ-WIDTH] EDGE " + evidence);
                return;
            }

            AddSketchRelation(sketch, parallel, boundary, stock);
            SketchSegment span = null;
            if (reference.MidpointOther != null)
            {
                span = CreateConstructionGuide(assembly, sketch, atCap(reference.Near.V), atCap(reference.MidpointOther.V));
                AddSketchRelation(sketch, collinear, span, cap);
                AddSketchRelation(sketch, coincident, SegStart(span), stock);
                AddSketchRelation(sketch, coincident, SegEnd(span), reference.MidpointOther.Edge);
                if (atReference)
                {
                    AddSketchRelation(sketch, midpoint, capPoint, span);
                    Trace.WriteLine("[AFJ-WIDTH] MIDPOINT " + evidence);
                    return;
                }
            }

            // A split overlap or an overrun beyond a bend can be offset from the live geometric datum.
            // Dimension only that offset. Each side still follows its own physical width reference.
            var from = atCap(reference.Coordinate);
            var to = atCap(target);
            var guide = CreateConstructionGuide(assembly, sketch, from, to);
            if (span == null)
            {
                AddSketchRelation(sketch, coincident, SegStart(guide), stock);
                AddSketchRelation(sketch, perpendicular, guide, stock);
            }
            else
            {
                AddSketchRelation(sketch, midpoint, SegStart(guide), span);
            }
            if (app.IsSame(SegEnd(guide), capPoint) != (int)swObjectEquality.swObjectSame)
                AddSketchRelation(sketch, coincident, SegEnd(guide), capPoint);
            var direction = LayerMath.Unit(LayerMath.Sub(to, from));
            var label = LayerMath.Add(LayerMath.Mul(LayerMath.Add(from, to), 0.5),
                new[] { -0.004 * direction[1], 0.004 * direction[0], 0.0 });
            AddAlignedSegmentLengthDimension(assembly, guide, toWorld(label), Math.Abs(offset));
            Trace.WriteLine("[AFJ-WIDTH] " + (span == null ? "EDGE_OFFSET " : "MIDPOINT_OVERLAP ") + evidence +
                " offset_mm=" + (offset * 1000).ToString("F4", CultureInfo.InvariantCulture));
        }

        private static SketchSegment CreateConstructionGuide(ModelDoc2 assembly, Sketch sketch, double[] start, double[] end)
        {
            var manager = assembly.SketchManager;
            bool oldAddToDb = manager.AddToDB;
            SketchSegment guide;
            try
            {
                manager.AddToDB = true;
                guide = manager.CreateLine(start[0], start[1], 0, end[0], end[1], 0);
                Need(guide != null, "APPLY: không tạo được đường gióng trong Sketch cắt");
                guide.ConstructionGeometry = true;
            }
            finally
            {
                manager.AddToDB = oldAddToDb;
            }
            return ReacquireSegmentsById(sketch, new[] { guide })[0];
        }

        private static SketchSegment TryAnchorClosureToStockEnd(ModelDoc2 assembly, Sketch sketch,
            LayerStrip strip, LayerSliceSpec slice, StockEndReference end, double[] partToSketch,
            out double[] start, out double[] finish)
        {
            start = finish = null;
            if (end == null) return null;
            double allowance = slice.CapX - end.Station;
            start = TransformPoint(end.NativePoint, partToSketch);
            finish = TransformPoint(LayerMath.Add(end.NativePoint, LayerMath.Mul(strip.Axis, allowance)), partToSketch);
            // Keep the guide endpoint distinct from a subsequently created contour corner.
            var transverse = LayerMath.Unit(LayerMath.Sub(finish, start));
            var seededFinish = LayerMath.Add(finish, new[] { -transverse[1] * 0.0001, transverse[0] * 0.0001, 0.0 });
            var guide = CreateConstructionGuide(assembly, sketch, start, seededFinish);
            int coincident = (int)swConstraintType_e.swConstraintType_COINCIDENT;
            if (IsRelationAllowed(sketch, coincident, SegStart(guide), end.Entity))
            {
                AddSketchRelation(sketch, coincident, SegStart(guide), end.Entity);
                return guide;
            }

            assembly.ClearSelection2(true);
            Need(guide.Select4(false, null), "APPLY: không chọn lại được đường gióng đầu phôi thử nghiệm");
            assembly.EditDelete();
            Need(!ArrayOf(sketch.GetSketchSegments()).OfType<SketchSegment>().Any(),
                "APPLY: chưa dọn được đường gióng đầu phôi thử nghiệm");
            return null;
        }

        private static StockEndReference ResolveStockEndFromGuide(OwnedPartMutation mut, LayerStrip strip, StockEndGuide guide)
        {
            if (guide == null) return null;
            var feature = FindFeatureById(mut.Part, guide.SketchId);
            var sketch = feature?.GetSpecificFeature2() as Sketch;
            if (sketch == null || !IsHealthySharedMiterSketch(feature)) return null;
            var segment = ArrayOf(sketch.GetSketchSegments()).OfType<SketchSegment>().SingleOrDefault(s =>
                s is SketchLine && s.ConstructionGeometry && SegmentObjectId(s) == guide.SegmentId);
            if (segment == null) return null;
            var point = SegStart(segment);
            var inverse = sketch.ModelToSketchTransform?.Inverse() as MathTransform;
            if (point == null || !(inverse?.ArrayData is double[] matrix)) return null;
            var native = TransformPoint(new[] { point.X, point.Y, point.Z }, matrix);
            double station = LayerMath.Dot(native, strip.Axis);
            if (Math.Abs(station - strip.High) > 2 * WidthDatumTolerance) return null;
            var context = (mut.Component.GetCorrespondingEntity(point) ?? mut.Component.GetCorresponding(point)) as SketchPoint;
            return context == null ? null : new StockEndReference { Entity = context, NativePoint = native, Station = station };
        }

        #endregion

        #region SolidWorks Assembly-Context Two-Tier Link Resolver & Sketch Binder

        private sealed class ResolvedPeerEdgeLink
        {
            internal PeerLinkPlan Plan;
            internal SketchSegment SharedMiterLine;
            internal Edge CtxPeerEdge;
            internal double[] E0World;
            internal double[] E1World;
            internal Edge CtxSecondaryPeerEdge;
            internal double[] E0SecondaryWorld;
            internal double[] E1SecondaryWorld;
            internal SketchPoint CtxOwnSketchPoint;
            internal double[] OwnPointNative;
            internal Edge CtxAuxSetbackEdge;
            internal double[] AuxSetbackPointNative;
        }

        private sealed class SharedMiterSeam
        {
            internal int SketchId;
            internal string SegmentId;
        }

        private static Dictionary<LayerSliceSpec, SharedMiterSeam> CreateSharedMiterSeams(
            ISldWorks app, ModelDoc2 assembly, AssemblyDoc asm, OwnedPartMutation mut,
            LayerStrip[] strips, List<LayerSliceSpec> slices, ImmutableBaseEdgeCache slaveBaseCache)
        {
            var result = new Dictionary<LayerSliceSpec, SharedMiterSeam>();
            foreach (var group in slices.Where(slice => slice.IsMiter).GroupBy(slice => slice.StripIndex))
            {
                var pair = group.OrderBy(slice => slice.LowV).ToArray();
                if (pair.Length != 2 || pair[0].UseInnerSkin == pair[1].UseInnerSkin ||
                    pair[0].HighV < pair[1].LowV - Eps || pair[0].HighV >= pair[1].HighV ||
                    Math.Abs(pair[0].Intercept - pair[1].Intercept) > Eps ||
                    Math.Abs(pair[0].Slope - pair[1].Slope) > Eps)
                    continue;

                var strip = strips[group.Key];
                if (pair.All(slice => EvaluateMasterBasePlan(strip, slice, slaveBaseCache) != null))
                    continue;

                // The split endpoints can lie in the middle of the opposing sheet.
                // Resolve the two governing edges against the full seam before using
                // that seam for the cuts on the inner and outer skins.
                var full = pair.First(slice => !slice.UseInnerSkin).Clone();
                full.EvidenceId = mut.FrameLabel + ":SHARED_MITER:" + group.Key.ToString(CultureInfo.InvariantCulture);
                full.LowV = pair[0].LowV;
                full.HighV = pair[1].HighV;
                full.LowAtFlatMidpoint = full.HighAtFlatMidpoint = false;
                double x0 = full.Intercept + full.Slope * full.LowV;
                double x1 = full.Intercept + full.Slope * full.HighV;
                full.CapX = ComputeSafeCapX(strip, x0, x1);
                full.PolygonNative = new[]
                {
                    StripNativePoint(strip, full.CapX, full.LowV, 0), StripNativePoint(strip, x0, full.LowV, 0),
                    StripNativePoint(strip, x1, full.HighV, 0), StripNativePoint(strip, full.CapX, full.HighV, 0)
                };
                var link = ResolveMasterBaseLinksForWinnerSlice(app, mut, strip, full, slices, slaveBaseCache, null)
                    .SingleOrDefault(candidate => candidate.Plan.Kind == PeerLinkKind.MiterTwoPoint);
                if (link == null)
                    continue;

                EnsureAssemblyRestored(app, assembly, asm);
                var face = ReacquireLiveSupportFace(mut.Part, strip, false, mut.OriginalFeatureIds);
                var width = ResolveSliceWidthReferences(app, mut, strip, full);
                var contextFace = (mut.Component.GetCorrespondingEntity(face) ?? mut.Component.GetCorresponding(face)) as Face2;
                Need(contextFace != null &&
                    app.IsSame(((IEntity)contextFace).GetComponent(), mut.Component) == (int)swObjectEquality.swObjectSame,
                    "APPLY: không ánh xạ được mặt và cạnh gốc cho đường giao chung");
                EnterLayerPartEdit(app, assembly, asm, mut);
                string segmentId = CreateFullyConstrainedLayerSketch(app, assembly, mut, strip, full,
                    contextFace, width, new List<ResolvedPeerEdgeLink> { link }, "SHARED_MITER_ANCHOR",
                    out int sketchId, out _, out _, out _, out _, out _, out _, constructionOnly: true);
                asm.EditAssembly();
                RecordAnyNewPartFeatures(mut);
                var feature = FindFeatureById(mut.Part, sketchId);
                Need(IsHealthySharedMiterSketch(feature), "APPLY: đường giao chung mất tham chiếu khi đóng Sketch");
                feature.Name = mut.Prefix + "_MiterSeam" + group.Key.ToString(CultureInfo.InvariantCulture);
                mut.SharedMiterSketchIds.Add(sketchId);
                var shared = new SharedMiterSeam { SketchId = sketchId, SegmentId = segmentId };
                result.Add(pair[0], shared);
                result.Add(pair[1], shared);
                Trace.WriteLine("[AFJ-LAYER-LINK] SHARED_MITER_GUIDE sketch=" + feature.Name +
                    " segment=" + segmentId + " slices=" + pair[0].EvidenceId + "," + pair[1].EvidenceId);
            }
            return result;
        }

        private static bool IsHealthySharedMiterSketch(Feature feature)
        {
            var sketch = feature?.GetSpecificFeature2() as Sketch;
            if (sketch == null || sketch.Is3D() || feature.GetErrorCode2(out bool warning) != 0 || warning ||
                sketch.GetConstrainedStatus() != (int)swConstrainedStatus_e.swFullyConstrained)
                return false;
            return sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swDangling) == 0 &&
                sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swOverDefining) == 0;
        }

        private static ResolvedPeerEdgeLink ResolveSharedMiterLine(OwnedPartMutation mut, SharedMiterSeam shared)
        {
            var feature = FindFeatureById(mut.Part, shared.SketchId);
            Need(IsHealthySharedMiterSketch(feature), "APPLY: mất tham chiếu đường giao chung");
            var sketch = (Sketch)feature.GetSpecificFeature2();
            var line = ArrayOf(sketch.GetSketchSegments()).OfType<SketchSegment>()
                .SingleOrDefault(s => s is SketchLine && s.ConstructionGeometry && SegmentObjectId(s) == shared.SegmentId);
            Need(line != null, "APPLY: không tìm lại đúng đoạn dựng đường giao chung");
            var context = mut.Component.GetCorresponding(line) as SketchSegment;
            Need(context != null, "APPLY: không ánh xạ được đường giao chung sang Assembly");
            return new ResolvedPeerEdgeLink { SharedMiterLine = context };
        }

        private static ResolvedPeerEdgeLink TryResolveBlockingFaceLink(ISldWorks app, OwnedPartMutation master,
            double[] masterToWorld, LayerStrip strip, LayerSliceSpec slice, ResolvedPeerEdgeLink edgeLink)
        {
            // A projected edge can move across the actual blocking face as
            // the joint rotates. Piercing an original edge on that face
            // keeps the anchor on its physical plane.
            double gap = AfjManufacturingConventions.AssemblyFitGap;
            bool stepWall = slice.FollowsStepBlockingFace;
            if (slice.IsMiter || Math.Abs(slice.Slope) > Eps || slice.HighV - slice.LowV < 3 * strip.Thickness)
                return null;
            if (!stepWall && (edgeLink == null || edgeLink.Plan.Kind != PeerLinkKind.ParallelOffset || edgeLink.Plan.Distance < 2 * gap))
                return null;

            // A wall beside the step can sit back by the local bend envelope. The exact
            // station comes from the checked Cut Plan and the finite face below.
            double maxNormalGap = stepWall ? strip.Thickness + strip.DefaultRadius + gap : 3 * gap;
            double minApproach = stepWall ? Eps : 0.8;
            var q0 = TransformPoint(slice.PolygonNative[1], strip.WorldMatrix);
            var q1 = TransformPoint(slice.PolygonNative[2], strip.WorldMatrix);
            var along = LayerMath.Unit(LayerMath.Sub(q1, q0));
            var mid = LayerMath.Mul(LayerMath.Add(q0, q1), 0.5);
            var inward = TransformVector(slice.CutDirectionNative, strip.WorldMatrix);
            double otherSkinOffset = slice.UseInnerSkin ? -strip.Thickness : strip.Thickness;
            var worldToMaster = ((MathTransform)master.Component.GetTotalTransform(false).Inverse()).ArrayData as double[];
            if (worldToMaster == null) return null;

            ResolvedPeerEdgeLink best = null;
            double bestNormalGap = double.PositiveInfinity;
            double bestReach = double.PositiveInfinity;
            foreach (Face2 face in ArrayOf(AfjNativeCutCommit.CurrentBody(master.Part).GetFaces()).OfType<Face2>())
            {
                var owner = face.GetFeature() as Feature;
                var surface = face.GetSurface() as Surface;
                if (owner == null || owner.GetTypeName2() != "SMBaseFlange" ||
                    !master.OriginalFeatureIds.Contains(owner.GetID()) || surface == null || !surface.IsPlane())
                    continue;

                var plane = surface.PlaneParams as double[];
                if (plane == null || plane.Length < 6) continue;
                var localNormal = LayerMath.ResolveOutwardFaceNormal(plane.Take(3).ToArray(), face.Normal as double[],
                    face.FaceInSurfaceSense());
                var normal = TransformVector(localNormal, masterToWorld);
                double approach = -LayerMath.Dot(normal, strip.WorldAxis);
                if (approach < minApproach || Math.Abs(LayerMath.Dot(normal, along)) > Eps ||
                    LayerMath.Dot(normal, inward) < -Eps)
                    continue;

                var origin = TransformPoint(plane.Skip(3).Take(3).ToArray(), masterToWorld);
                double normalGap = LayerMath.Dot(LayerMath.Sub(mid, origin), normal);
                if (normalGap < gap - Eps || normalGap > maxNormalGap || normalGap > bestNormalGap + Eps)
                    continue;

                var foot = LayerMath.Sub(mid, LayerMath.Mul(normal, normalGap));
                bool reachesFaceOnSketchSkin = IsOnTrimmedFace(face, TransformPoint(foot, worldToMaster));
                if (!reachesFaceOnSketchSkin)
                {
                    // The finite contact can end between the two skins of an oblique sheet.
                    // Confirm it on the opposite skin before using the same line's extension.
                    if (!stepWall) continue;
                    var otherFoot = LayerMath.Add(foot, LayerMath.Mul(strip.WorldNormal, otherSkinOffset));
                    otherFoot = LayerMath.Sub(otherFoot, LayerMath.Mul(normal, LayerMath.Dot(LayerMath.Sub(otherFoot, origin), normal)));
                    if (!IsOnTrimmedFace(face, TransformPoint(otherFoot, worldToMaster))) continue;
                }

                double expectedOffset = normalGap / approach;
                foreach (Edge nativeEdge in ArrayOf(face.GetEdges()).OfType<Edge>())
                {
                    var curve = nativeEdge.GetCurve() as Curve;
                    if (curve == null || !curve.IsLine()) continue;
                    var p0 = (nativeEdge.GetStartVertex() as Vertex)?.GetPoint() as double[];
                    var p1 = (nativeEdge.GetEndVertex() as Vertex)?.GetPoint() as double[];
                    if (p0 == null || p1 == null || p0.Length < 3 || p1.Length < 3) continue;
                    var neighbors = ArrayOf(nativeEdge.GetTwoAdjacentFaces2()).OfType<Face2>()
                        .Select(f => f.GetFeature() as Feature).ToArray();
                    if (neighbors.Length != 2 || neighbors.Any(f => f == null || !master.OriginalFeatureIds.Contains(f.GetID())))
                        continue;

                    var w0 = TransformPoint(p0, masterToWorld);
                    var w1 = TransformPoint(p1, masterToWorld);
                    var delta = LayerMath.Sub(w1, w0);
                    double outOfPlane = LayerMath.Dot(delta, strip.WorldNormal);
                    double length = LayerMath.Norm(delta);
                    if (length < OneWayLinkMath.MinBaseLongitudinalLength || Math.Abs(outOfPlane) < 0.1 * length)
                        continue;

                    double t = LayerMath.Dot(LayerMath.Sub(q0, w0), strip.WorldNormal) / outOfPlane;
                    if (t <= 0 || t >= 1)
                    {
                        double toEdge = (LayerMath.Clamp(t, 0.0, 1.0) - t) * outOfPlane;
                        if (!stepWall || reachesFaceOnSketchSkin || toEdge * otherSkinOffset < 0 ||
                            Math.Abs(toEdge) > strip.Thickness + Eps) continue;
                    }
                    var intersection = LayerMath.Add(w0, LayerMath.Mul(delta, t));
                    var fromSeam = LayerMath.Sub(intersection, mid);
                    double reach = Math.Abs(LayerMath.Dot(fromSeam, along));
                    double distance = LayerMath.Dot(fromSeam, strip.WorldAxis);
                    if (reach > slice.HighV - slice.LowV || Math.Abs(distance - expectedOffset) > Eps ||
                        Math.Abs(normalGap - bestNormalGap) <= Eps && reach >= bestReach)
                        continue;

                    var contextEdge = (master.Component.GetCorrespondingEntity(nativeEdge) ??
                        master.Component.GetCorresponding(nativeEdge)) as Edge;
                    if (contextEdge == null || app.IsSame(((IEntity)contextEdge).GetComponent(), master.Component) !=
                        (int)swObjectEquality.swObjectSame)
                        continue;

                    bestNormalGap = normalGap;
                    bestReach = reach;
                    best = new ResolvedPeerEdgeLink
                    {
                        Plan = new PeerLinkPlan { Kind = PeerLinkKind.PierceOffset, PierceWorld = intersection, Distance = distance },
                        CtxPeerEdge = contextEdge,
                        E0World = w0,
                        E1World = w1
                    };
                }
                Trace.WriteLine("[AFJ-FACE-GAP] FACE_EDGES slice=" + slice.EvidenceId +
                    " normal_mm=" + (normalGap * 1000).ToString("F6", CultureInfo.InvariantCulture) + " pierce=" + (best != null));
            }
            return best;
        }

        private static bool IsOnTrimmedFace(Face2 face, double[] point)
        {
            var nearest = face.GetClosestPointOn(point[0], point[1], point[2]) as double[];
            return nearest != null && nearest.Length >= 3 &&
                LayerMath.Norm(LayerMath.Sub(nearest.Take(3).ToArray(), point)) <= Eps;
        }

        private sealed class OwnSeamSketchPointRecord
        {
            internal int SketchFeatId;
            internal double[] PointNative;
            internal double AxialStation;
            internal string SourceSliceId;
        }

        private sealed class ImmutableBaseEdgeCache
        {
            internal OwnedPartMutation SlaveMut;
            internal List<Edge> NativeEdges;
            internal List<PeerEdgeCandidate> Candidates;
        }

        private static HashSet<int> CollectSheetMetalBaseFeatureIds(ModelDoc2 part)
        {
            var ids = new HashSet<int>();
            foreach (Feature f in AfjNativeFeatureTraversal.Union(part))
            {
                if (f == null) continue;
                string name = f.Name ?? "";
                if (name.StartsWith("AFJ_", StringComparison.OrdinalIgnoreCase)) continue;
                string tn = f.GetTypeName2();
                if (tn == "SMBaseFlange" || tn == "SheetMetal" || tn == "SM3dBend" ||
                    tn == "EdgeFlange" || tn == "SketchedBend" || tn == "BaseFlange")
                {
                    ids.Add(f.GetID());
                }
            }
            return ids;
        }

        /// <summary>
        /// Captures Slave's immutable uncut longitudinal <c>SMBaseFlange</c> edges ONCE before Stage 1 (Master)
        /// runs. Strictly rejects any non-longitudinal edge and any edge touching an <c>AFJ_*</c> cut face.
        /// </summary>
        private static ImmutableBaseEdgeCache CaptureSlaveImmutableBaseEdges(
            OwnedPartMutation slaveMut, double[] slaveWorldMat, LayerStrip[] slaveStrips)
        {
            if (slaveMut == null || slaveWorldMat == null || slaveStrips == null || slaveStrips.Length == 0)
                return null;

            Body2 slaveLive = AfjNativeCutCommit.CurrentBody(slaveMut.Part);
            if (slaveLive == null) return null;

            double[] slaveAxisNative = LayerMath.Unit(slaveStrips[0].Axis);
            HashSet<int> baseIds = CollectSheetMetalBaseFeatureIds(slaveMut.Part);

            var nativeEdges = new List<Edge>();
            var candidates = new List<PeerEdgeCandidate>();
            double thickness = slaveStrips.Max(strip => strip.Thickness);

            foreach (Edge e in ArrayOf(slaveLive.GetEdges()).OfType<Edge>())
            {
                Curve c = e.GetCurve() as Curve;
                if (c == null || !c.IsLine()) continue;
                Vertex v0 = e.GetStartVertex() as Vertex;
                Vertex v1 = e.GetEndVertex() as Vertex;
                if (v0 == null || v1 == null) continue;
                double[] p0 = v0.GetPoint() as double[];
                double[] p1 = v1.GetPoint() as double[];
                if (p0 == null || p1 == null || p0.Length < 3 || p1.Length < 3) continue;

                double[] dNative = LayerMath.Sub(p1, p0);
                double lenNative = LayerMath.Norm(dNative);
                if (lenNative < OneWayLinkMath.MinBaseLongitudinalLength) continue;
                if (Math.Abs(LayerMath.Dot(LayerMath.Mul(dNative, 1.0 / lenNative), slaveAxisNative)) < 0.99999)
                    continue;

                object[] adjFaces = e.GetTwoAdjacentFaces2() as object[];
                if (adjFaces == null || adjFaces.Length == 0) continue;
                bool touchesAfj = false;
                bool hasBaseOwner = false;
                double bendRadius = 0;
                foreach (Face2 f in adjFaces.OfType<Face2>())
                {
                    Feature owner = f.GetFeature() as Feature;
                    if (owner == null) continue;
                    string nm = owner.Name ?? "";
                    if (nm.StartsWith("AFJ_", StringComparison.OrdinalIgnoreCase))
                    {
                        touchesAfj = true;
                        break;
                    }
                    if (baseIds.Count == 0 || baseIds.Contains(owner.GetID()))
                        hasBaseOwner = true;
                    var surface = f.GetSurface() as Surface;
                    if (surface != null && surface.IsCylinder() && surface.CylinderParams is double[] cylinder && cylinder.Length >= 7)
                        bendRadius = Math.Max(bendRadius, cylinder[6]);
                }
                if (touchesAfj || !hasBaseOwner) continue;

                double[] w0 = TransformPoint(p0, slaveWorldMat);
                double[] w1 = TransformPoint(p1, slaveWorldMat);
                double lenWorld = LayerMath.Norm(LayerMath.Sub(w1, w0));
                if (lenWorld < OneWayLinkMath.MinBaseLongitudinalLength) continue;

                int idx = nativeEdges.Count;
                nativeEdges.Add(e);
                candidates.Add(new PeerEdgeCandidate
                {
                    Index = idx,
                    E0World = w0,
                    E1World = w1,
                    Length = lenWorld,
                    BendReach = bendRadius > Eps ? bendRadius + thickness : 0
                });
            }

            Trace.WriteLine("[AFJ-LAYER-LINK] CAPTURED_SLAVE_BASE_EDGES slave=" + slaveMut.FrameLabel +
                " count=" + candidates.Count);

            return new ImmutableBaseEdgeCache
            {
                SlaveMut = slaveMut,
                NativeEdges = nativeEdges,
                Candidates = candidates
            };
        }

        /// <summary>
        /// Orders Master slices so ALL non-straight slices (<c>MITER_WEB</c>, <c>MITER_BUTT_CLOSE</c>,
        /// <c>STEPPED_OUTER_BEVEL</c>, <c>INNER_FLUSH_BEVEL</c> — which link via infinite-line <c>COLINEAR -&gt;</c> /
        /// <c>COINCIDENT -&gt;</c> and NEVER go dangling when Stage 2 shortens Slave) run FIRST, followed by straight
        /// vertical-wall slices (which then anchor <c>COINCIDENT</c> to Master's own earlier seam <c>SketchPoint</c>s
        /// at exact <c>0.0000 mm</c> with zero <c>ATPIERCE</c> and zero angle drift!).
        /// </summary>
        private static List<LayerSliceSpec> OrderMasterSlicesForExactSkinFirst(
            LayerStrip[] masterStrips, List<LayerSliceSpec> slices, ImmutableBaseEdgeCache slaveBaseCache)
        {
            var nonStraight = new List<LayerSliceSpec>();
            var straight = new List<LayerSliceSpec>();
            foreach (var sl in slices)
            {
                bool isStraight = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;
                if (isStraight) straight.Add(sl);
                else nonStraight.Add(sl);
            }

            // Also swap adjacent same-strip skin-split straight pairs so the exact-pierce skin runs first as fallback.
            if (slaveBaseCache != null && slaveBaseCache.Candidates.Count > 0 && straight.Count >= 2)
            {
                for (int i = 0; i < straight.Count - 1; i++)
                {
                    LayerSliceSpec a = straight[i];
                    LayerSliceSpec b = straight[i + 1];
                    if (a.StripIndex != b.StripIndex || a.UseInnerSkin == b.UseInnerSkin) continue;
                    if (Math.Abs(a.Intercept - b.Intercept) > 1e-6) continue;

                    PeerLinkPlan pa = EvaluateMasterBasePlan(masterStrips[a.StripIndex], a, slaveBaseCache);
                    PeerLinkPlan pb = EvaluateMasterBasePlan(masterStrips[b.StripIndex], b, slaveBaseCache);
                    bool aExact = pa != null && (pa.Kind == PeerLinkKind.PierceCoincident || pa.Kind == PeerLinkKind.ParallelCollinear);
                    bool bExact = pb != null && (pb.Kind == PeerLinkKind.PierceCoincident || pb.Kind == PeerLinkKind.ParallelCollinear);
                    if (!aExact && bExact)
                    {
                        straight[i] = b;
                        straight[i + 1] = a;
                        i++;
                    }
                }
            }

            nonStraight.AddRange(straight);
            return nonStraight;
        }

        private static void RecordMasterSeamSketchPoints(
            List<OwnSeamSketchPointRecord> records, LayerStrip strip, LayerSliceSpec sl, int sketchFeatId,
            double[] auxPointNative = null)
        {
            if (records == null || strip == null || sl == null || sl.PolygonNative == null || sl.PolygonNative.Length < 4)
                return;
            bool isStraight = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;
            if (isStraight && !sl.SharesStepStation) return;

            for (int k = 1; k <= 2; k++)
            {
                double[] pt = (double[])sl.PolygonNative[k].Clone();
                records.Add(new OwnSeamSketchPointRecord
                {
                    SketchFeatId = sketchFeatId,
                    PointNative = pt,
                    AxialStation = LayerMath.Dot(pt, strip.Axis),
                    SourceSliceId = sl.EvidenceId + (k == 1 ? ":Q0" : ":Q1")
                });
            }
            if (auxPointNative != null && auxPointNative.Length >= 3)
            {
                double[] pt = (double[])auxPointNative.Clone();
                records.Add(new OwnSeamSketchPointRecord
                {
                    SketchFeatId = sketchFeatId,
                    PointNative = pt,
                    AxialStation = LayerMath.Dot(pt, strip.Axis),
                    SourceSliceId = sl.EvidenceId + ":AUX_SETBACK"
                });
            }
        }

        private static ResolvedPeerEdgeLink TryResolveOwnSketchPointLink(
            OwnedPartMutation ownMut, LayerStrip strip, LayerSliceSpec sl,
            List<OwnSeamSketchPointRecord> ownSeamPoints)
        {
            if (ownMut == null || strip == null || sl == null || ownSeamPoints == null || ownSeamPoints.Count == 0 ||
                sl.PolygonNative == null || sl.PolygonNative.Length < 4)
            {
                return null;
            }

            double[] l1MidNative = LayerMath.Mul(LayerMath.Add(sl.PolygonNative[1], sl.PolygonNative[2]), 0.5);
            var match = ownSeamPoints
                .Where(r => Math.Abs(r.AxialStation - sl.Intercept) <= OneWayLinkMath.MaxLinkDistance)
                .OrderBy(r => Math.Abs(r.AxialStation - sl.Intercept) <= OneWayLinkMath.CollinearTolerance ? 0 : 1)
                .ThenBy(r => Math.Round(Math.Abs(r.AxialStation - sl.Intercept), 6))
                .ThenBy(r => LayerMath.Norm(LayerMath.Sub(r.PointNative, l1MidNative)))
                .FirstOrDefault();
            if (match == null) return null;

            Feature skFeat = FindFeatureById(ownMut.Part, match.SketchFeatId);
            Sketch srcSk = skFeat == null ? null : skFeat.GetSpecificFeature2() as Sketch;
            MathTransform m2s = srcSk == null ? null : srcSk.ModelToSketchTransform;
            double[] p2s = m2s == null ? null : m2s.ArrayData as double[];
            if (p2s == null) return null;

            double[] targetSk = TransformPoint(match.PointNative, p2s);
            var pts = ArrayOf(srcSk.GetSketchPoints2()).OfType<SketchPoint>().ToArray();
            SketchPoint nativePt = pts
                .OrderBy(p => LayerMath.Norm(LayerMath.Sub(new[] { p.X, p.Y, 0.0 }, new[] { targetSk[0], targetSk[1], 0.0 })))
                .FirstOrDefault();
            if (nativePt == null ||
                LayerMath.Norm(LayerMath.Sub(new[] { nativePt.X, nativePt.Y, 0.0 }, new[] { targetSk[0], targetSk[1], 0.0 })) > 2e-5)
            {
                return null;
            }

            SketchPoint ctxPt = (ownMut.Component.GetCorrespondingEntity(nativePt)
                ?? ownMut.Component.GetCorresponding(nativePt)) as SketchPoint;
            if (ctxPt == null) return null;

            // A nearby point can identify a sibling sketch without lying on the
            // planned seam. Resolve its actual position after the preceding cuts.
            var toPart = m2s.Inverse() as MathTransform;
            var skToPart = toPart == null ? null : toPart.ArrayData as double[];
            if (skToPart == null || skToPart.Length < 16) return null;
            double[] livePoint = TransformPoint(new[] { nativePt.X, nativePt.Y, 0.0 }, skToPart);
            double dist = Math.Abs(LayerMath.Dot(LayerMath.Sub(livePoint, l1MidNative), strip.Axis));
            if (!LayerMath.Finite(dist) || dist > OneWayLinkMath.MaxLinkDistance) return null;
            return new ResolvedPeerEdgeLink
            {
                Plan = new PeerLinkPlan
                {
                    Kind = dist <= OneWayLinkMath.CollinearTolerance ? PeerLinkKind.OwnSketchPointCoincident : PeerLinkKind.OwnSketchPointOffset,
                    IsOwnPartEdge = true,
                    Distance = dist
                },
                CtxOwnSketchPoint = ctxPt,
                OwnPointNative = livePoint
            };
        }

        /// <summary>
        /// For unequal-width <c>MiterOnePointBisector</c> webs (where an inner vertical wall like <c>B:S0</c>
        /// sits at a setback station governed by Slave's inner <c>SMBaseFlange</c> longitudinal edge), finds that
        /// Slave edge and its exact 2D intersection point with the web's near longitudinal boundary (<c>l0</c>/<c>l2</c>)
        /// so the web sketch creates an infinite-line <c>COINCIDENT -&gt;</c> auxiliary point (zero <c>ATPIERCE</c>,
        /// zero dangling after Stage 2!).
        /// </summary>
        private static void TryAttachAuxSetbackEdgeForBisectorWeb(
            ISldWorks app, LayerStrip webStrip, LayerSliceSpec webSlice, List<LayerSliceSpec> allMasterSlices,
            ImmutableBaseEdgeCache slaveBaseCache, ResolvedPeerEdgeLink webLink)
        {
            if (webLink == null || webLink.Plan == null || webLink.Plan.Kind != PeerLinkKind.MiterOnePointBisector ||
                slaveBaseCache == null || allMasterSlices == null)
            {
                return;
            }

            // Find any straight vertical Master slice NOT already covered by webSlice's Q0/Q1 (within 2 mm of a Slave base edge intersection along lNear).
            double xQ0 = LayerMath.Dot(webSlice.PolygonNative[1], webStrip.Axis);
            double xQ1 = LayerMath.Dot(webSlice.PolygonNative[2], webStrip.Axis);
            var uncoveredVerts = allMasterSlices.Where(s =>
            {
                bool isStr = Math.Abs((s.Intercept + s.Slope * s.HighV) - (s.Intercept + s.Slope * s.LowV)) <= 1e-7;
                return isStr && Math.Abs(s.Intercept - xQ0) > 0.001 && Math.Abs(s.Intercept - xQ1) > 0.001;
            }).ToList();
            if (uncoveredVerts.Count == 0) return;

            // Near longitudinal boundary line of webSlice: l0 (v = LowV) if bisector anchors at Q1, else l2 (v = HighV).
            double vNear = webLink.Plan.BisectorAnchorAtQ0 ? webSlice.HighV : webSlice.LowV;
            double normalOff = webSlice.UseInnerSkin ? webStrip.Thickness : 0.0;
            double[] lineP0W = TransformPoint(StripNativePoint(webStrip, 0.0, vNear, normalOff), webStrip.WorldMatrix);
            double[] lineDirW = LayerMath.Unit(webStrip.WorldAxis);
            double[] nSk = LayerMath.Unit(webStrip.WorldNormal);

            int bestEdgeIdx = -1;
            double bestErr = OneWayLinkMath.MaxLinkDistance + 1e-9;
            double bestZ = 1e9;
            double[] bestIntersectNative = null;

            foreach (var vert in uncoveredVerts)
            {
                foreach (var c in slaveBaseCache.Candidates)
                {
                    if (c.Index == webLink.Plan.CandidateIndex) continue;
                    double[] dE = LayerMath.Unit(LayerMath.Sub(c.E1World, c.E0World));
                    if (Math.Abs(LayerMath.Dot(dE, nSk)) > 1e-4) continue;

                    // 2D intersection of (lineP0W + x * lineDirW) with projected Slave edge (c.E0World + t * dE) in plane nSk:
                    double[] e0Proj = LayerMath.Sub(c.E0World, LayerMath.Mul(nSk, LayerMath.Dot(LayerMath.Sub(c.E0World, lineP0W), nSk)));
                    double[] dEProj = LayerMath.Unit(LayerMath.Sub(dE, LayerMath.Mul(nSk, LayerMath.Dot(dE, nSk))));
                    double[] nE = LayerMath.Unit(LayerMath.Cross(nSk, dEProj));
                    double denom = LayerMath.Dot(lineDirW, nE);
                    if (Math.Abs(denom) < 0.05) continue;

                    double xInt = LayerMath.Dot(LayerMath.Sub(e0Proj, lineP0W), nE) / denom;
                    double err = Math.Abs(xInt - vert.Intercept);
                    double z = Math.Abs(LayerMath.Dot(LayerMath.Sub(c.E0World, lineP0W), nSk));
                    if (err <= OneWayLinkMath.MaxLinkDistance &&
                        (err < bestErr - 1e-6 || (Math.Abs(err - bestErr) <= 1e-6 && z < bestZ)))
                    {
                        bestErr = err;
                        bestZ = z;
                        bestEdgeIdx = c.Index;
                        bestIntersectNative = StripNativePoint(webStrip, xInt, vNear, normalOff);
                    }
                }
            }

            if (bestEdgeIdx < 0 || bestIntersectNative == null) return;
            Edge nativeAux = slaveBaseCache.NativeEdges[bestEdgeIdx];
            Edge ctxAux = (slaveBaseCache.SlaveMut.Component.GetCorrespondingEntity(nativeAux)
                ?? slaveBaseCache.SlaveMut.Component.GetCorresponding(nativeAux)) as Edge;
            if (ctxAux == null ||
                app.IsSame(((IEntity)ctxAux).GetComponent(), slaveBaseCache.SlaveMut.Component) != (int)swObjectEquality.swObjectSame)
            {
                return;
            }
            webLink.CtxAuxSetbackEdge = ctxAux;
            webLink.AuxSetbackPointNative = bestIntersectNative;
        }

        private static PeerLinkPlan EvaluateMasterBasePlan(
            LayerStrip masterStrip, LayerSliceSpec sl, ImmutableBaseEdgeCache slaveBaseCache)
        {
            if (slaveBaseCache == null || slaveBaseCache.Candidates.Count == 0 ||
                sl.PolygonNative == null || sl.PolygonNative.Length < 4)
            {
                return null;
            }
            double normalOff = sl.UseInnerSkin ? masterStrip.Thickness : 0.0;
            double[] skOriginWorld = TransformPoint(StripNativePoint(masterStrip, sl.CapX, sl.LowV, normalOff), masterStrip.WorldMatrix);
            double[] q0World = TransformPoint(sl.PolygonNative[1], masterStrip.WorldMatrix);
            double[] q1World = TransformPoint(sl.PolygonNative[2], masterStrip.WorldMatrix);
            bool straightCut = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;
            return OneWayLinkMath.SelectBestMasterBaseEdgeLink(
                slaveBaseCache.Candidates, skOriginWorld, masterStrip.WorldNormal,
                q0World, q1World, masterStrip.WorldAxis, straightCut);
        }

        /// <summary>
        /// Resolves ordered Stage-1 Master cut-seam link candidates BEFORE <c>EditPart2</c>:
        /// 1. For straight walls where Slave's base edge has non-zero offset (opposite-skin <c>_LOW</c>/<c>_HIGH</c>
        ///    sibling or miter branch-cap wall), returns Master's OWN already-cut exact <c>0.0000 mm</c> link FIRST
        ///    (zero angle drift, zero extra external ref!), followed by Slave's immutable <c>SMBaseFlange</c> link
        ///    as an automatic backup if SolidWorks declines the own-part relation.
        /// 2. For all other Master slices, returns Slave's immutable <c>SMBaseFlange</c> link directly.
        /// </summary>
        private static List<ResolvedPeerEdgeLink> ResolveMasterBaseLinksForWinnerSlice(
            ISldWorks app, OwnedPartMutation masterMut, LayerStrip masterStrip, LayerSliceSpec sl,
            List<LayerSliceSpec> allMasterSlices,
            ImmutableBaseEdgeCache slaveBaseCache, List<OwnSeamSketchPointRecord> ownSeamPoints)
        {
            var results = new List<ResolvedPeerEdgeLink>();
            if (masterMut == null || masterStrip == null || sl == null ||
                sl.PolygonNative == null || sl.PolygonNative.Length < 4)
            {
                return results;
            }

            try
            {
                double normalOff = sl.UseInnerSkin ? masterStrip.Thickness : 0.0;
                double[] skOriginWorld = TransformPoint(StripNativePoint(masterStrip, sl.CapX, sl.LowV, normalOff), masterStrip.WorldMatrix);
                double[] q0World = TransformPoint(sl.PolygonNative[1], masterStrip.WorldMatrix);
                double[] q1World = TransformPoint(sl.PolygonNative[2], masterStrip.WorldMatrix);
                bool straightCut = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;

                // Priority 0 for straight vertical walls: anchor to Master's OWN earlier non-straight sketch's
                // Q0/Q1 SketchPoint (exact 0.0000 mm, zero ATPIERCE, zero dangling after Stage 2 cuts Slave!).
                if (straightCut && ownSeamPoints != null && ownSeamPoints.Count > 0)
                {
                    ResolvedPeerEdgeLink ownSkPtLink = TryResolveOwnSketchPointLink(masterMut, masterStrip, sl, ownSeamPoints);
                    if (ownSkPtLink != null)
                        results.Add(ownSkPtLink);
                }

                PeerLinkPlan basePlan = EvaluateMasterBasePlan(masterStrip, sl, slaveBaseCache);
                bool baseIsExact = basePlan != null && (
                    basePlan.Kind == PeerLinkKind.ParallelCollinear ||
                    basePlan.Kind == PeerLinkKind.PierceCoincident ||
                    basePlan.Kind == PeerLinkKind.MiterTwoPoint ||
                    basePlan.Kind == PeerLinkKind.MiterOnePointBisector);

                if (straightCut && !baseIsExact && masterMut.CreatedFeatureIds.Count > 0)
                {
                    ResolvedPeerEdgeLink ownLink = TryResolveOwnPartExactCutLink(
                        app, masterMut, masterStrip, skOriginWorld, q0World, q1World);
                    if (ownLink != null)
                        results.Add(ownLink);
                }

                if (basePlan == null || slaveBaseCache == null)
                    return results;

                Edge nativePrimary = slaveBaseCache.NativeEdges[basePlan.CandidateIndex];
                Edge ctxPrimary = (slaveBaseCache.SlaveMut.Component.GetCorrespondingEntity(nativePrimary)
                    ?? slaveBaseCache.SlaveMut.Component.GetCorresponding(nativePrimary)) as Edge;
                if (ctxPrimary == null ||
                    app.IsSame(((IEntity)ctxPrimary).GetComponent(), slaveBaseCache.SlaveMut.Component) != (int)swObjectEquality.swObjectSame)
                {
                    Trace.WriteLine("[AFJ-LAYER-LINK] MASTER_CTX_MAP_FAILED slice=" + sl.EvidenceId + " kind=" + basePlan.Kind);
                    return results;
                }

                var candPrimary = slaveBaseCache.Candidates[basePlan.CandidateIndex];
                Edge ctxSecondary = null;
                double[] e0Sec = null, e1Sec = null;
                if (basePlan.Kind == PeerLinkKind.MiterTwoPoint)
                {
                    if (basePlan.SecondaryCandidateIndex < 0 || basePlan.SecondaryCandidateIndex >= slaveBaseCache.NativeEdges.Count)
                        return results;
                    Edge nativeSec = slaveBaseCache.NativeEdges[basePlan.SecondaryCandidateIndex];
                    ctxSecondary = (slaveBaseCache.SlaveMut.Component.GetCorrespondingEntity(nativeSec)
                        ?? slaveBaseCache.SlaveMut.Component.GetCorresponding(nativeSec)) as Edge;
                    if (ctxSecondary == null ||
                        app.IsSame(((IEntity)ctxSecondary).GetComponent(), slaveBaseCache.SlaveMut.Component) != (int)swObjectEquality.swObjectSame)
                    {
                        Trace.WriteLine("[AFJ-LAYER-LINK] MASTER_SEC_CTX_MAP_FAILED slice=" + sl.EvidenceId);
                        return results;
                    }
                    var candSec = slaveBaseCache.Candidates[basePlan.SecondaryCandidateIndex];
                    e0Sec = candSec.E0World;
                    e1Sec = candSec.E1World;
                }

                var resolved = new ResolvedPeerEdgeLink
                {
                    Plan = basePlan,
                    CtxPeerEdge = ctxPrimary,
                    E0World = candPrimary.E0World,
                    E1World = candPrimary.E1World,
                    CtxSecondaryPeerEdge = ctxSecondary,
                    E0SecondaryWorld = e0Sec,
                    E1SecondaryWorld = e1Sec
                };
                if (basePlan.Kind == PeerLinkKind.MiterOnePointBisector)
                    TryAttachAuxSetbackEdgeForBisectorWeb(app, masterStrip, sl, allMasterSlices, slaveBaseCache, resolved);
                if (baseIsExact && results.Count > 0 && results[0].Plan.Kind == PeerLinkKind.OwnSketchPointOffset)
                    results.Insert(0, resolved);
                else
                    results.Add(resolved);
                return results;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-LAYER-LINK] MASTER_RESOLVE_ERROR slice=" + sl.EvidenceId + " ex=" + ex.Message);
                return results;
            }
        }

        private static ResolvedPeerEdgeLink TryResolveOwnPartExactCutLink(
            ISldWorks app, OwnedPartMutation ownMut, LayerStrip strip,
            double[] skOriginWorld, double[] q0World, double[] q1World)
        {
            Body2 live = AfjNativeCutCommit.CurrentBody(ownMut.Part);
            if (live == null) return null;

            var nativeEdges = new List<Edge>();
            var candidates = new List<PeerEdgeCandidate>();
            foreach (Edge e in ArrayOf(live.GetEdges()).OfType<Edge>())
            {
                Curve c = e.GetCurve() as Curve;
                if (c == null || !c.IsLine()) continue;
                Vertex v0 = e.GetStartVertex() as Vertex;
                Vertex v1 = e.GetEndVertex() as Vertex;
                if (v0 == null || v1 == null) continue;
                double[] p0 = v0.GetPoint() as double[];
                double[] p1 = v1.GetPoint() as double[];
                if (p0 == null || p1 == null || p0.Length < 3 || p1.Length < 3) continue;

                // Only edges created by EARLIER AFJ slices in this SAME run!
                object[] adjFaces = e.GetTwoAdjacentFaces2() as object[];
                bool fromCurrentRunCut = false;
                if (adjFaces != null)
                {
                    foreach (Face2 f in adjFaces.OfType<Face2>())
                    {
                        Feature owner = f.GetFeature() as Feature;
                        if (owner != null && ownMut.CreatedFeatureIds.Contains(owner.GetID()))
                        {
                            fromCurrentRunCut = true;
                            break;
                        }
                    }
                }
                if (!fromCurrentRunCut) continue;

                double[] w0 = TransformPoint(p0, strip.WorldMatrix);
                double[] w1 = TransformPoint(p1, strip.WorldMatrix);
                double len = LayerMath.Norm(LayerMath.Sub(w1, w0));
                if (len < OneWayLinkMath.MinEdgeLength) continue;

                int idx = nativeEdges.Count;
                nativeEdges.Add(e);
                candidates.Add(new PeerEdgeCandidate
                {
                    Index = idx,
                    E0World = w0,
                    E1World = w1,
                    Length = len
                });
            }

            PeerLinkPlan ownPlan = OneWayLinkMath.SelectOwnPartExactCutLink(
                candidates, skOriginWorld, strip.WorldNormal, q0World, q1World, strip.WorldAxis, true);
            if (ownPlan == null) return null;

            Edge nativeChosen = nativeEdges[ownPlan.CandidateIndex];
            Edge ctxEdge = (ownMut.Component.GetCorrespondingEntity(nativeChosen)
                ?? ownMut.Component.GetCorresponding(nativeChosen)) as Edge;
            if (ctxEdge == null ||
                app.IsSame(((IEntity)ctxEdge).GetComponent(), ownMut.Component) != (int)swObjectEquality.swObjectSame)
            {
                return null;
            }

            var cand = candidates[ownPlan.CandidateIndex];
            return new ResolvedPeerEdgeLink
            {
                Plan = ownPlan,
                CtxPeerEdge = ctxEdge,
                E0World = cand.E0World,
                E1World = cand.E1World
            };
        }

        /// <summary>
        /// Stage 2 (Slave only): resolves a strict one-way Assembly-context linear <see cref="Edge"/>
        /// on the ALREADY-COMMITTED Master solid (<paramref name="masterMut"/>) BEFORE entering <c>EditPart2</c>.
        /// </summary>
        private static List<ResolvedPeerEdgeLink> ResolveOneWayPeerLinksForLoserSlice(
            ISldWorks app, OwnedPartMutation masterMut, double[] masterWorldMat,
            LayerStrip loserStrip, LayerSliceSpec sl, double fitGap)
        {
            var links = new List<ResolvedPeerEdgeLink>();
            if (masterMut == null || masterWorldMat == null || loserStrip == null || sl == null ||
                sl.PolygonNative == null || sl.PolygonNative.Length < 4)
            {
                return links;
            }

            try
            {
                Body2 masterLive = AfjNativeCutCommit.CurrentBody(masterMut.Part);
                if (masterLive == null) return links;

                double normalOff = sl.UseInnerSkin ? loserStrip.Thickness : 0.0;
                double[] skOriginNative = StripNativePoint(loserStrip, sl.CapX, sl.LowV, normalOff);
                double[] skOriginWorld = TransformPoint(skOriginNative, loserStrip.WorldMatrix);
                double[] skNormalWorld = loserStrip.WorldNormal;
                double[] q0World = TransformPoint(sl.PolygonNative[1], loserStrip.WorldMatrix);
                double[] q1World = TransformPoint(sl.PolygonNative[2], loserStrip.WorldMatrix);
                bool straightCut = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;

                var nativeEdges = new List<Edge>();
                var candidates = new List<PeerEdgeCandidate>();
                foreach (Edge e in ArrayOf(masterLive.GetEdges()).OfType<Edge>())
                {
                    Curve c = e.GetCurve() as Curve;
                    if (c == null || !c.IsLine()) continue;
                    Vertex v0 = e.GetStartVertex() as Vertex;
                    Vertex v1 = e.GetEndVertex() as Vertex;
                    if (v0 == null || v1 == null) continue;
                    double[] p0 = v0.GetPoint() as double[];
                    double[] p1 = v1.GetPoint() as double[];
                    if (p0 == null || p1 == null || p0.Length < 3 || p1.Length < 3) continue;

                    double[] w0 = TransformPoint(p0, masterWorldMat);
                    double[] w1 = TransformPoint(p1, masterWorldMat);
                    double len = LayerMath.Norm(LayerMath.Sub(w1, w0));
                    if (len < OneWayLinkMath.MinEdgeLength) continue;

                    int idx = nativeEdges.Count;
                    nativeEdges.Add(e);
                    candidates.Add(new PeerEdgeCandidate
                    {
                        Index = idx,
                        E0World = w0,
                        E1World = w1,
                        Length = len
                    });
                }

                // A Pierce relation can be accepted by SOLIDWORKS while leaving its guide free
                // to slide. Resolve a small set of measured alternatives before entering EditPart.
                const int maxLinkAttempts = 4;
                for (int attempt = 0; attempt < maxLinkAttempts && candidates.Count > 0; attempt++)
                {
                    PeerLinkPlan plan = OneWayLinkMath.SelectBestPeerEdgeLink(
                        candidates, skOriginWorld, skNormalWorld, q0World, q1World,
                        loserStrip.WorldAxis, straightCut, fitGap);
                    if (plan == null) break;

                    var cand = candidates.Single(candidate => candidate.Index == plan.CandidateIndex);
                    candidates.Remove(cand);
                    Edge nativeChosen = nativeEdges[plan.CandidateIndex];
                    Edge ctxPeerEdge = (masterMut.Component.GetCorrespondingEntity(nativeChosen)
                        ?? masterMut.Component.GetCorresponding(nativeChosen)) as Edge;
                    if (ctxPeerEdge == null ||
                        app.IsSame(((IEntity)ctxPeerEdge).GetComponent(), masterMut.Component) != (int)swObjectEquality.swObjectSame)
                    {
                        Trace.WriteLine("[AFJ-LAYER-LINK] CTX_MAP_FAILED slice=" + sl.EvidenceId + " kind=" + plan.Kind);
                        continue;
                    }

                    links.Add(new ResolvedPeerEdgeLink
                    {
                        Plan = plan,
                        CtxPeerEdge = ctxPeerEdge,
                        E0World = cand.E0World,
                        E1World = cand.E1World
                    });
                    if (plan.Kind != PeerLinkKind.PierceOffset) break;
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-LAYER-LINK] RESOLVE_ERROR slice=" + sl.EvidenceId + " ex=" + ex.Message);
            }
            return links;
        }

        private static bool IsRelationAllowed(Sketch sketch, int relationType, params object[] entities)
        {
            try
            {
                var wrapped = entities.Select(e => new DispatchWrapper(e)).ToArray();
                var allowed = sketch.RelationManager.GetAllowedRelations(wrapped) as Array;
                if (allowed == null) return false;
                foreach (object v in allowed)
                {
                    if (Convert.ToInt32(v, CultureInfo.InvariantCulture) == relationType)
                        return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static Dimension AddAlignedSegmentLengthDimension(
            ModelDoc2 assembly, SketchSegment seg, double[] textWorld, double expectedLength)
        {
            assembly.ClearSelection2(true);
            if (!seg.Select4(false, null))
                throw new InvalidOperationException("APPLY: không chọn được đoạn thẳng để ghi kích thước liên kết");

            DisplayDimension disp = assembly.AddDimension2(textWorld[0], textWorld[1], textWorld[2]) as DisplayDimension;
            Dimension dim = disp == null ? null : disp.GetDimension2(0) as Dimension;
            if (dim != null && dim.DrivenState == (int)swDimensionDrivenState_e.swDimensionDriving)
            {
                double delta = Math.Abs(Math.Abs(dim.SystemValue) - expectedLength);
                if (delta <= 1e-5)
                {
                    assembly.ClearSelection2(true);
                    return dim;
                }
                if (delta <= 0.001 && expectedLength >= 0.010)
                {
                    // Tiny solver rotation drift (< 1 mm) on a long construction anchor segment: snap to exact expectedLength!
                    dim.SetSystemValue3(expectedLength, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    if (Math.Abs(Math.Abs(dim.SystemValue) - expectedLength) <= 1e-5)
                    {
                        assembly.ClearSelection2(true);
                        return dim;
                    }
                }
            }

            Sketch activeSk = assembly.SketchManager.ActiveSketch;
            int skSt = activeSk == null ? -1 : activeSk.GetConstrainedStatus();
            int skOv = activeSk == null ? -1 : activeSk.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swOverDefining);
            Trace.WriteLine(String.Format(
                CultureInfo.InvariantCulture,
                "[AFJ-LAYER-LINK] ALIGNED_DIM_FIRST_MISMATCH expected={0:F6} disp1={1} driven={2} val1={3} skSt={4} skOv={5}",
                expectedLength,
                disp != null,
                dim == null ? -1 : dim.DrivenState,
                dim == null ? "null" : dim.SystemValue.ToString("F6", CultureInfo.InvariantCulture),
                skSt, skOv));

            // If AddDimension2 snapped to H/V projection on a slanted guide, remove it and force aligned swLinearDimension.
            if (disp != null)
            {
                try
                {
                    Annotation ann = disp.GetAnnotation() as Annotation;
                    if (ann != null && ann.Select3(false, null))
                        assembly.EditDelete();
                }
                catch { }
            }

            assembly.ClearSelection2(true);
            if (!seg.Select4(false, null))
                throw new InvalidOperationException("APPLY: không chọn lại được đoạn thẳng để ghi kích thước liên kết");
            int dimErr = 0;
            disp = assembly.Extension.AddSpecificDimension(
                textWorld[0], textWorld[1], textWorld[2],
                (int)swDimensionType_e.swLinearDimension, ref dimErr) as DisplayDimension;
            dim = disp == null ? null : disp.GetDimension2(0) as Dimension;
            if (dim == null || dim.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving ||
                Math.Abs(Math.Abs(dim.SystemValue) - expectedLength) > 1e-5)
            {
                throw new InvalidOperationException(
                    "APPLY: kích thước liên kết không khớp giá trị tính toán (expected=" +
                    expectedLength.ToString("R", CultureInfo.InvariantCulture) + ", got=" +
                    (dim == null ? "null" : dim.SystemValue.ToString("R", CultureInfo.InvariantCulture)) +
                    ", err=" + dimErr + ", skSt=" + skSt + ", skOv=" + skOv + ")");
            }
            assembly.ClearSelection2(true);
            return dim;
        }

        /// <summary>
        /// Constrains cut seam <paramref name="l1"/> to the resolved target edge(s) (<paramref name="peerLink"/>)
        /// for BOTH Stage 1 (Master -&gt; Slave immutable <c>SMBaseFlange</c> or own-part sibling) and
        /// Stage 2 (Slave -&gt; Master finished cut), using exact 0-DOF geometric relations.
        /// Checks <c>GetAllowedRelations</c> BEFORE mutating so declined links fall back cleanly to local dimensions.
        /// </summary>
        private static bool TryConstrainCutSeamToPeerEdge(
            ISldWorks app, ModelDoc2 assembly, Sketch sketch, int sketchFeatId,
            LayerStrip strip, LayerSliceSpec sl,
            SketchSegment l0, SketchSegment l1, SketchSegment l2, Edge longitudinalEdge, double[][] q,
            double[] partToSkMat, double[] skToPartMat, double[] partToWorldMat,
            ResolvedPeerEdgeLink peerLink, string stageTag)
        {
            if (peerLink == null)
                return false;
            if (peerLink.SharedMiterLine != null)
            {
                int collinear = (int)swConstraintType_e.swConstraintType_COLINEAR;
                int coincident = (int)swConstraintType_e.swConstraintType_COINCIDENT;
                var guide = peerLink.SharedMiterLine;
                if (IsRelationAllowed(sketch, collinear, l1, guide))
                    AddSketchRelation(sketch, collinear, l1, guide);
                else if (IsRelationAllowed(sketch, coincident, SegStart(l1), guide) &&
                    IsRelationAllowed(sketch, coincident, SegEnd(l1), guide))
                {
                    AddSketchRelation(sketch, coincident, SegStart(l1), guide);
                    AddSketchRelation(sketch, coincident, SegEnd(l1), guide);
                }
                else
                    return false;
                Trace.WriteLine("[AFJ-LAYER-LINK] SHARED_MITER_BOUND slice=" + sl.EvidenceId);
                return true;
            }
            if (peerLink.Plan == null)
                return false;

            var plan = peerLink.Plan;
            string tag = plan.IsOwnPartEdge ? "OWN_PART_BOUND" : stageTag;

            // 0. OWN_SKETCH_POINT_COINCIDENT (Master straight vertical wall -> own earlier MITER_WEB/BEVEL Q0/Q1 SketchPoint):
            //    0.0000 mm exact, ZERO ATPIERCE, ZERO extra external ref, NEVER dangles when Stage 2 shortens Slave!
            if (plan.Kind == PeerLinkKind.OwnSketchPointCoincident &&
                peerLink.CtxOwnSketchPoint != null && peerLink.OwnPointNative != null)
            {
                SketchPoint ctxOwnPt = peerLink.CtxOwnSketchPoint;
                if (IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, l1, ctxOwnPt))
                {
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, longitudinalEdge);
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, l1, ctxOwnPt);
                    Trace.WriteLine(String.Format(
                        CultureInfo.InvariantCulture,
                        "[AFJ-LAYER-LINK] OWN_SKETCH_PT_BOUND slice={0} kind=DIRECT_LINE_COINCIDENT dist_mm={1:F4}",
                        sl.EvidenceId, plan.Distance * 1000.0));
                    return true;
                }

                // Fallback via local projected SketchPoint (CreatePoint offset 3 mm away from q[0..3] to prevent auto-merge!):
                double[] ptSk = TransformPoint(peerLink.OwnPointNative, partToSkMat);
                ptSk[2] = 0.0;
                double[] q0Pt = new[] { q[1][0], q[1][1], 0.0 };
                double[] q1Pt = new[] { q[2][0], q[2][1], 0.0 };
                double[] l1Dir = LayerMath.Unit(LayerMath.Sub(q1Pt, q0Pt));
                double[] ptInit = (double[])ptSk.Clone();
                if (q.Any(v => LayerMath.Norm(LayerMath.Sub(new[] { v[0], v[1], 0.0 }, ptInit)) < 0.002))
                    ptInit = LayerMath.Add(ptInit, LayerMath.Mul(l1Dir, 0.003));

                SketchPoint pt;
                bool oldAddToDb = assembly.SketchManager.AddToDB;
                try
                {
                    assembly.SketchManager.AddToDB = true;
                    pt = assembly.SketchManager.CreatePoint(ptInit[0], ptInit[1], 0.0) as SketchPoint;
                    if (pt == null) return false;
                }
                finally
                {
                    assembly.SketchManager.AddToDB = oldAddToDb;
                }

                sketch = assembly.SketchManager.ActiveSketch;
                if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                    throw new InvalidOperationException("APPLY: mất Sketch đang mở khi tạo điểm neo nội bộ");
                var allPts = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>().ToArray();
                SketchPoint livePt = allPts
                    .OrderBy(p => LayerMath.Norm(LayerMath.Sub(new[] { p.X, p.Y, 0.0 }, ptInit)))
                    .FirstOrDefault();
                if (livePt == null ||
                    LayerMath.Norm(LayerMath.Sub(new[] { livePt.X, livePt.Y, 0.0 }, ptInit)) > 1e-5 ||
                    !IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, livePt, ctxOwnPt))
                {
                    try { assembly.ClearSelection2(true); if (livePt != null && livePt.Select4(false, null)) assembly.EditDelete(); } catch { }
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_OWN_SKETCH_PT_NOT_ALLOWED slice=" + sl.EvidenceId);
                    return false;
                }

                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, longitudinalEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, livePt, ctxOwnPt);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, livePt, l1);
                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] OWN_SKETCH_PT_BOUND slice={0} kind=ANCHOR_PT_COINCIDENT dist_mm={1:F4}",
                    sl.EvidenceId, plan.Distance * 1000.0));
                return true;
            }

            // 0B. OWN_SKETCH_POINT_OFFSET (Master straight vertical wall offset <= 2mm from own auxiliary setback point, e.g. 2354_98 B:S0):
            if (plan.Kind == PeerLinkKind.OwnSketchPointOffset &&
                peerLink.CtxOwnSketchPoint != null && peerLink.OwnPointNative != null)
            {
                SketchPoint ctxOwnPt = peerLink.CtxOwnSketchPoint;
                double[] endSk = TransformPoint(peerLink.OwnPointNative, partToSkMat);
                endSk[2] = 0.0;
                double[] q0Pt = new[] { q[1][0], q[1][1], 0.0 };
                double[] q1Pt = new[] { q[2][0], q[2][1], 0.0 };
                double[] l1Dir = LayerMath.Unit(LayerMath.Sub(q1Pt, q0Pt));
                double projT = LayerMath.Dot(LayerMath.Sub(endSk, q0Pt), l1Dir);
                double[] startSk = LayerMath.Add(q0Pt, LayerMath.Mul(l1Dir, projT));
                double actualDist = LayerMath.Norm(LayerMath.Sub(endSk, startSk));
                if (actualDist < 1e-6 || Math.Abs(actualDist - plan.Distance) > 2e-5)
                    return false;

                // Shift CreateLine 5 mm along l1 if startSk/endSk is near Q0/Q1 so SolidWorks never auto-merges SegStart(gOwn) with Q0/Q1!
                double[] startInit = (double[])startSk.Clone();
                double[] endInit = (double[])endSk.Clone();
                if (q.Any(v => LayerMath.Norm(LayerMath.Sub(new[] { v[0], v[1], 0.0 }, startInit)) < 0.002 ||
                               LayerMath.Norm(LayerMath.Sub(new[] { v[0], v[1], 0.0 }, endInit)) < 0.002))
                {
                    double l1Len = LayerMath.Norm(LayerMath.Sub(q1Pt, q0Pt));
                    double shift = Math.Min(0.005, 0.35 * l1Len);
                    double sign = projT <= 0.5 * l1Len ? 1.0 : -1.0;
                    startInit = LayerMath.Add(startInit, LayerMath.Mul(l1Dir, sign * shift));
                    endInit = LayerMath.Add(endInit, LayerMath.Mul(l1Dir, sign * shift));
                }

                SketchSegment gOwn;
                bool oldAddToDb = assembly.SketchManager.AddToDB;
                try
                {
                    assembly.SketchManager.AddToDB = true;
                    gOwn = assembly.SketchManager.CreateLine(startInit[0], startInit[1], 0.0, endInit[0], endInit[1], 0.0);
                    if (gOwn == null) return false;
                    gOwn.ConstructionGeometry = true;
                }
                finally
                {
                    assembly.SketchManager.AddToDB = oldAddToDb;
                }

                sketch = assembly.SketchManager.ActiveSketch;
                if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                    throw new InvalidOperationException("APPLY: mất Sketch đang mở khi tạo đường gióng điểm nội bộ");
                gOwn = ReacquireSegmentsById(sketch, new[] { gOwn })[0];

                if (app.IsSame(SegStart(gOwn), SegEnd(gOwn)) == (int)swObjectEquality.swObjectSame ||
                    !IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(gOwn), ctxOwnPt))
                {
                    try { assembly.ClearSelection2(true); if (gOwn.Select4(false, null)) assembly.EditDelete(); } catch { }
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_OWN_SKETCH_PT_OFFSET_NOT_ALLOWED slice=" + sl.EvidenceId);
                    return false;
                }

                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, longitudinalEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(gOwn), l1);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, gOwn, longitudinalEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(gOwn), ctxOwnPt);

                double[] midSk = LayerMath.Mul(LayerMath.Add(startSk, endSk), 0.5);
                double[] textSk = LayerMath.Add(midSk, LayerMath.Mul(l1Dir, 0.004));
                double[] textWorld = TransformPoint(TransformPoint(textSk, skToPartMat), partToWorldMat);
                AddAlignedSegmentLengthDimension(assembly, gOwn, textWorld, actualDist);

                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] OWN_SKETCH_PT_BOUND slice={0} kind=ANCHOR_PT_OFFSET dist_mm={1:F4}",
                    sl.EvidenceId, actualDist * 1000.0));
                return true;
            }

            if (peerLink.CtxPeerEdge == null)
                return false;

            Edge ctxEdge = peerLink.CtxPeerEdge;

            // Project primary edge into active 2D sketch plane (z = 0).
            double[] e0Sk = TransformPoint(TransformPoint(peerLink.E0World, strip.InverseMatrix), partToSkMat);
            double[] e1Sk = TransformPoint(TransformPoint(peerLink.E1World, strip.InverseMatrix), partToSkMat);
            e0Sk[2] = 0.0;
            e1Sk[2] = 0.0;

            double[] q0 = new[] { q[1][0], q[1][1], 0.0 };
            double[] q1 = new[] { q[2][0], q[2][1], 0.0 };
            double[] l1DirSk = LayerMath.Sub(q1, q0);
            double l1LenSk = LayerMath.Norm(l1DirSk);
            if (l1LenSk <= 1e-5) return false;
            l1DirSk = LayerMath.Mul(l1DirSk, 1.0 / l1LenSk);

            // 1. PARALLEL_COLLINEAR (0 mm exact flush): single COLINEAR relation removes both DOFs of l1!
            if (plan.Kind == PeerLinkKind.ParallelCollinear)
            {
                if (!IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COLINEAR, l1, ctxEdge))
                {
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_NOT_ALLOWED slice=" + sl.EvidenceId + " kind=COLINEAR");
                    return false;
                }
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COLINEAR, l1, ctxEdge);
                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] {0} slice={1} kind=COLINEAR dist_mm=0.000 z_mm={2:F3}",
                    tag, sl.EvidenceId, plan.OutOfPlaneDistance * 1000.0));
                return true;
            }

            // 2. MITER_TWO_POINT (Master MITER_WEB): Q0 COINCIDENT -> E0 and Q1 COINCIDENT -> E1 (0 dims, exact at ALL angles!).
            if (plan.Kind == PeerLinkKind.MiterTwoPoint && peerLink.CtxSecondaryPeerEdge != null)
            {
                Edge ctxEdge2 = peerLink.CtxSecondaryPeerEdge;
                if (plan.HasMiterEdgeOffset)
                {
                    BindMiterEndpointToEdge(assembly, sketch, SegStart(l1), ctxEdge, q0, e0Sk, e1Sk,
                        skToPartMat, partToWorldMat, plan.OffsetAtQ0);
                    var secondStart = TransformPoint(TransformPoint(peerLink.E0SecondaryWorld, strip.InverseMatrix), partToSkMat);
                    var secondEnd = TransformPoint(TransformPoint(peerLink.E1SecondaryWorld, strip.InverseMatrix), partToSkMat);
                    BindMiterEndpointToEdge(assembly, sketch, SegEnd(l1), ctxEdge2, q1, secondStart, secondEnd,
                        skToPartMat, partToWorldMat, plan.OffsetAtQ1);
                    Trace.WriteLine(FormattableString.Invariant($"[AFJ-LAYER-LINK] {tag} slice={sl.EvidenceId} kind=MITER_DIRECT_EDGES offsets_mm={plan.OffsetAtQ0 * 1000:F6},{plan.OffsetAtQ1 * 1000:F6}"));
                    return true;
                }
                if (!IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(l1), ctxEdge) ||
                    !IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(l1), ctxEdge2))
                {
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_NOT_ALLOWED slice=" + sl.EvidenceId + " kind=MITER_TWO_POINT");
                    return false;
                }
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(l1), ctxEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(l1), ctxEdge2);
                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] {0} slice={1} kind=MITER_TWO_POINT dist_mm={2:F4}",
                    tag, sl.EvidenceId, plan.Distance * 1000.0));
                return true;
            }

            // 3. MITER_ONE_POINT_BISECTOR (Master unequal-width MITER_WEB): Q_far COINCIDENT -> E_far + equal-leg bisector rhombus!
            if (plan.Kind == PeerLinkKind.MiterOnePointBisector)
            {
                SketchPoint ptFar = plan.BisectorAnchorAtQ0 ? SegStart(l1) : SegEnd(l1);
                SketchSegment lFar = plan.BisectorAnchorAtQ0 ? l0 : l2;
                double[] qFar = plan.BisectorAnchorAtQ0 ? q0 : q1;
                double[] qNear = plan.BisectorAnchorAtQ0 ? q1 : q0;
                double[] dBisSk = LayerMath.Unit(LayerMath.Sub(qNear, qFar));

                if (!IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, ptFar, ctxEdge))
                {
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_NOT_ALLOWED slice=" + sl.EvidenceId + " kind=MITER_BISECTOR_PT");
                    return false;
                }

                // Unit kept direction along Master (opposite to +strip.Axis toward CapX) in 2D Sketch space:
                double[] pCapFar = plan.BisectorAnchorAtQ0
                    ? new[] { q[0][0], q[0][1], 0.0 }
                    : new[] { q[3][0], q[3][1], 0.0 };
                double[] uWSk = LayerMath.Unit(LayerMath.Sub(qFar, pCapFar));

                // Pick Slave edge direction in Sketch space whose bisector with uWSk aligns with qFar -> qNear:
                double[] eDirPos = LayerMath.Unit(LayerMath.Sub(e1Sk, e0Sk));
                double[] eDirNeg = LayerMath.Mul(eDirPos, -1.0);
                double dotPos = OneWayLinkMath.BisectorAlignment(uWSk, eDirPos, dBisSk);
                double dotNeg = OneWayLinkMath.BisectorAlignment(uWSk, eDirNeg, dBisSk);
                double[] uLSk = dotPos >= dotNeg ? eDirPos : eDirNeg;
                if (Math.Max(dotPos, dotNeg) < 0.9999)
                {
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_BISECTOR_MISMATCH slice=" + sl.EvidenceId);
                    return false;
                }

                const double legLen = 0.020; // 20 mm equal-leg rhombus construction
                double[] pW = LayerMath.Add(qFar, LayerMath.Mul(uWSk, legLen));
                double[] pL = LayerMath.Add(qFar, LayerMath.Mul(uLSk, legLen));

                SketchSegment gW, gL, gChord;
                bool oldAddToDb = assembly.SketchManager.AddToDB;
                try
                {
                    assembly.SketchManager.AddToDB = true;
                    gW = assembly.SketchManager.CreateLine(qFar[0], qFar[1], 0.0, pW[0], pW[1], 0.0);
                    gL = assembly.SketchManager.CreateLine(qFar[0], qFar[1], 0.0, pL[0], pL[1], 0.0);
                    gChord = assembly.SketchManager.CreateLine(pW[0], pW[1], 0.0, pL[0], pL[1], 0.0);
                    if (gW == null || gL == null || gChord == null) return false;
                    gW.ConstructionGeometry = true;
                    gL.ConstructionGeometry = true;
                    gChord.ConstructionGeometry = true;
                }
                finally
                {
                    assembly.SketchManager.AddToDB = oldAddToDb;
                }

                sketch = assembly.SketchManager.ActiveSketch;
                if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                    throw new InvalidOperationException("APPLY: mất Sketch đang mở khi tạo hình thoi phân giác");
                var reB = ReacquireSegmentsById(sketch, new[] { gW, gL, gChord });
                gW = reB[0]; gL = reB[1]; gChord = reB[2];

                if (!IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COLINEAR, gL, ctxEdge))
                {
                    foreach (var seg in new[] { gChord, gL, gW })
                    {
                        try { assembly.ClearSelection2(true); if (seg.Select4(false, null)) assembly.EditDelete(); } catch { }
                    }
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_BISECTOR_COLINEAR_NOT_ALLOWED slice=" + sl.EvidenceId);
                    return false;
                }

                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, ptFar, ctxEdge);
                if (app.IsSame(SegStart(gW), ptFar) != (int)swObjectEquality.swObjectSame)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(gW), ptFar);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COLINEAR, gW, lFar);
                if (app.IsSame(SegStart(gL), ptFar) != (int)swObjectEquality.swObjectSame)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(gL), ptFar);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COLINEAR, gL, ctxEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_SAMELENGTH, gL, gW);
                if (app.IsSame(SegStart(gChord), SegEnd(gW)) != (int)swObjectEquality.swObjectSame)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(gChord), SegEnd(gW));
                if (app.IsSame(SegEnd(gChord), SegEnd(gL)) != (int)swObjectEquality.swObjectSame)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(gChord), SegEnd(gL));
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, gChord);

                double[] perpW = new[] { -uWSk[1], uWSk[0], 0.0 };
                double[] textGW = LayerMath.Add(LayerMath.Mul(LayerMath.Add(qFar, pW), 0.5), LayerMath.Mul(perpW, 0.004));
                double[] textGWWorld = TransformPoint(TransformPoint(textGW, skToPartMat), partToWorldMat);
                AddAlignedSegmentLengthDimension(assembly, gW, textGWWorld, legLen);

                // Optional infinite-line auxiliary setback point (lNear ∩ ctxAuxSetbackEdge) for unequal-width inner vertical walls!
                if (peerLink.CtxAuxSetbackEdge != null && peerLink.AuxSetbackPointNative != null)
                {
                    SketchSegment lNear = plan.BisectorAnchorAtQ0 ? l2 : l0;
                    double[] auxSk = TransformPoint(peerLink.AuxSetbackPointNative, partToSkMat);
                    auxSk[2] = 0.0;
                    double[] auxInit = (double[])auxSk.Clone();
                    if (q.Any(v => LayerMath.Norm(LayerMath.Sub(new[] { v[0], v[1], 0.0 }, auxInit)) < 0.002))
                        auxInit = LayerMath.Add(auxInit, LayerMath.Mul(uWSk, 0.003));

                    bool oldAuxDb = assembly.SketchManager.AddToDB;
                    try
                    {
                        assembly.SketchManager.AddToDB = true;
                        assembly.SketchManager.CreatePoint(auxInit[0], auxInit[1], 0.0);
                    }
                    finally
                    {
                        assembly.SketchManager.AddToDB = oldAuxDb;
                    }
                    sketch = assembly.SketchManager.ActiveSketch;
                    var allAuxPts = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>().ToArray();
                    SketchPoint liveAuxPt = allAuxPts
                        .OrderBy(p => LayerMath.Norm(LayerMath.Sub(new[] { p.X, p.Y, 0.0 }, auxInit)))
                        .FirstOrDefault();
                    if (liveAuxPt != null &&
                        LayerMath.Norm(LayerMath.Sub(new[] { liveAuxPt.X, liveAuxPt.Y, 0.0 }, auxInit)) <= 1e-5 &&
                        IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, liveAuxPt, peerLink.CtxAuxSetbackEdge))
                    {
                        AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, liveAuxPt, lNear);
                        AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, liveAuxPt, peerLink.CtxAuxSetbackEdge);
                        Trace.WriteLine("[AFJ-LAYER-LINK] AUX_SETBACK_POINT_CREATED slice=" + sl.EvidenceId);
                    }
                    else if (liveAuxPt != null)
                    {
                        try { assembly.ClearSelection2(true); if (liveAuxPt.Select4(false, null)) assembly.EditDelete(); } catch { }
                        peerLink.AuxSetbackPointNative = null;
                    }
                }

                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] {0} slice={1} kind=MITER_BISECTOR anchor={2} dist_mm={3:F4}",
                    tag, sl.EvidenceId, plan.BisectorAnchorAtQ0 ? "Q0" : "Q1", plan.Distance * 1000.0));
                return true;
            }

            // 4. PARALLEL_OFFSET (e.g. 0.10 mm gap): l1 PARALLEL -> edge + construction guide gPeer (ATMIDDLE + PERP + COINCIDENT -> edge + length dim).
            if (plan.Kind == PeerLinkKind.ParallelOffset)
            {
                if (!IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, l1, ctxEdge))
                {
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_NOT_ALLOWED slice=" + sl.EvidenceId + " kind=PARALLEL");
                    return false;
                }

                double[] eDirSk = LayerMath.Sub(e1Sk, e0Sk);
                double eLenSk = LayerMath.Norm(eDirSk);
                if (eLenSk <= 1e-6) return false;
                eDirSk = LayerMath.Mul(eDirSk, 1.0 / eLenSk);

                double[] startSk = LayerMath.Mul(LayerMath.Add(q0, q1), 0.5);
                double projT = LayerMath.Dot(LayerMath.Sub(startSk, e0Sk), eDirSk);
                double[] endSk = LayerMath.Add(e0Sk, LayerMath.Mul(eDirSk, projT));
                double actualDist = LayerMath.Norm(LayerMath.Sub(endSk, startSk));
                if (actualDist < 1e-6 || Math.Abs(actualDist - plan.Distance) > 2e-5)
                    return false;

                SketchSegment gPeer;
                bool oldAddToDb = assembly.SketchManager.AddToDB;
                try
                {
                    assembly.SketchManager.AddToDB = true;
                    gPeer = assembly.SketchManager.CreateLine(startSk[0], startSk[1], 0.0, endSk[0], endSk[1], 0.0);
                    if (gPeer == null) return false;
                    gPeer.ConstructionGeometry = true;
                }
                finally
                {
                    assembly.SketchManager.AddToDB = oldAddToDb;
                }

                sketch = assembly.SketchManager.ActiveSketch;
                if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                    throw new InvalidOperationException("APPLY: mất Sketch đang mở khi tạo đường gióng liên kết");
                gPeer = ReacquireSegmentsById(sketch, new[] { gPeer })[0];

                if (app.IsSame(SegStart(gPeer), SegEnd(gPeer)) == (int)swObjectEquality.swObjectSame ||
                    !IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(gPeer), ctxEdge))
                {
                    try { assembly.ClearSelection2(true); if (gPeer.Select4(false, null)) assembly.EditDelete(); } catch { }
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_COINCIDENT_NOT_ALLOWED slice=" + sl.EvidenceId);
                    return false;
                }

                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, l1, ctxEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_ATMIDDLE, SegStart(gPeer), l1);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, gPeer, ctxEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(gPeer), ctxEdge);

                double[] midSk = LayerMath.Mul(LayerMath.Add(startSk, endSk), 0.5);
                double[] textSk = LayerMath.Add(midSk, LayerMath.Mul(l1DirSk, 0.004));
                double[] textWorld = TransformPoint(TransformPoint(textSk, skToPartMat), partToWorldMat);
                AddAlignedSegmentLengthDimension(assembly, gPeer, textWorld, actualDist);

                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] {0} slice={1} kind=PARALLEL_OFFSET dist_mm={2:F4} z_mm={3:F3}",
                    tag, sl.EvidenceId, actualDist * 1000.0, plan.OutOfPlaneDistance * 1000.0));
                return true;
            }

            // 5. PIERCE_OFFSET (straight vertical wall hitting interior of tilted peer edge at small offset):
            if (plan.Kind == PeerLinkKind.PierceOffset && plan.PierceWorld != null)
            {
                double[] endSk = TransformPoint(TransformPoint(plan.PierceWorld, strip.InverseMatrix), partToSkMat);
                endSk[2] = 0.0;
                double projT = LayerMath.Dot(LayerMath.Sub(endSk, q0), l1DirSk);
                double[] startSk = LayerMath.Add(q0, LayerMath.Mul(l1DirSk, projT));
                double actualDist = LayerMath.Norm(LayerMath.Sub(endSk, startSk));
                if (actualDist < 1e-6 || Math.Abs(actualDist - plan.Distance) > 2e-5)
                    return false;

                SketchSegment gPeer;
                bool oldAddToDb = assembly.SketchManager.AddToDB;
                try
                {
                    assembly.SketchManager.AddToDB = true;
                    gPeer = assembly.SketchManager.CreateLine(startSk[0], startSk[1], 0.0, endSk[0], endSk[1], 0.0);
                    if (gPeer == null) return false;
                    gPeer.ConstructionGeometry = true;
                }
                finally
                {
                    assembly.SketchManager.AddToDB = oldAddToDb;
                }

                sketch = assembly.SketchManager.ActiveSketch;
                if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                    throw new InvalidOperationException("APPLY: mất Sketch đang mở khi tạo đường gióng Pierce");
                gPeer = ReacquireSegmentsById(sketch, new[] { gPeer })[0];

                if (app.IsSame(SegStart(gPeer), SegEnd(gPeer)) == (int)swObjectEquality.swObjectSame ||
                    !IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_ATPIERCE, SegEnd(gPeer), ctxEdge))
                {
                    try { assembly.ClearSelection2(true); if (gPeer.Select4(false, null)) assembly.EditDelete(); } catch { }
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_PIERCE_NOT_ALLOWED slice=" + sl.EvidenceId);
                    return false;
                }

                var seamDirection = AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, longitudinalEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(gPeer), l1);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, gPeer, longitudinalEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_ATPIERCE, SegEnd(gPeer), ctxEdge);

                double[] midSk = LayerMath.Mul(LayerMath.Add(startSk, endSk), 0.5);
                double[] textSk = LayerMath.Add(midSk, LayerMath.Mul(l1DirSk, 0.004));
                double[] textWorld = TransformPoint(TransformPoint(textSk, skToPartMat), partToWorldMat);
                AddAlignedSegmentLengthDimension(assembly, gPeer, textWorld, actualDist);

                if (gPeer.Status != (int)swConstrainedStatus_e.swFullyConstrained)
                {
                    string id = SegmentObjectId(gPeer);
                    assembly.ClearSelection2(true);
                    Need(gPeer.Select4(false, null), "APPLY: không chọn lại được đường gióng Pierce bị trượt");
                    assembly.EditDelete();
                    Need(!ArrayOf(sketch.GetSketchSegments()).OfType<SketchSegment>()
                        .Any(segment => SegmentObjectId(segment) == id) &&
                        sketch.RelationManager.DeleteRelation(seamDirection),
                        "APPLY: chưa dọn được liên kết Pierce không ổn định");
                    assembly.ClearSelection2(true);
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_PIERCE_UNDER_DEFINED slice=" + sl.EvidenceId);
                    return false;
                }

                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER-LINK] {0} slice={1} kind=PIERCE_OFFSET dist_mm={2:F4}",
                    tag, sl.EvidenceId, actualDist * 1000.0));
                return true;
            }

            // 6. PIERCE_COINCIDENT (0.0000 mm exact pierce — zero dimensions!):
            if (plan.Kind == PeerLinkKind.PierceCoincident && plan.PierceWorld != null)
            {
                double[] endSk = TransformPoint(TransformPoint(plan.PierceWorld, strip.InverseMatrix), partToSkMat);
                endSk[2] = 0.0;
                SketchPoint pt;
                bool oldAddToDb = assembly.SketchManager.AddToDB;
                try
                {
                    assembly.SketchManager.AddToDB = true;
                    pt = assembly.SketchManager.CreatePoint(endSk[0], endSk[1], 0.0) as SketchPoint;
                    if (pt == null) return false;
                }
                finally
                {
                    assembly.SketchManager.AddToDB = oldAddToDb;
                }

                sketch = assembly.SketchManager.ActiveSketch;
                if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                    throw new InvalidOperationException("APPLY: mất Sketch đang mở khi tạo điểm Pierce");
                var pts = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>().ToArray();
                SketchPoint livePt = pts
                    .OrderBy(p => LayerMath.Norm(LayerMath.Sub(new[] { p.X, p.Y, 0.0 }, endSk)))
                    .FirstOrDefault();
                if (livePt == null ||
                    LayerMath.Norm(LayerMath.Sub(new[] { livePt.X, livePt.Y, 0.0 }, endSk)) > 1e-5 ||
                    !IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_ATPIERCE, livePt, ctxEdge))
                {
                    try { assembly.ClearSelection2(true); if (livePt != null && livePt.Select4(false, null)) assembly.EditDelete(); } catch { }
                    Trace.WriteLine("[AFJ-LAYER-LINK] SKIP_PIERCE_COINCIDENT_NOT_ALLOWED slice=" + sl.EvidenceId);
                    return false;
                }

                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, longitudinalEdge);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, livePt, l1);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_ATPIERCE, livePt, ctxEdge);

                Trace.WriteLine("[AFJ-LAYER-LINK] " + tag + " slice=" + sl.EvidenceId + " kind=PIERCE_COINCIDENT dist_mm=0.0000");
                return true;
            }

            return false;
        }

        private static void BindMiterEndpointToEdge(ModelDoc2 assembly, Sketch sketch, SketchPoint point, Edge edge,
            double[] endpointSk, double[] edgeStartSk, double[] edgeEndSk, double[] skToPartMat, double[] partToWorldMat,
            double offset)
        {
            if (offset <= Eps)
            {
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, point, edge);
                return;
            }

            edgeStartSk[2] = edgeEndSk[2] = 0;
            var along = LayerMath.Unit(LayerMath.Sub(edgeEndSk, edgeStartSk));
            var projection = LayerMath.Add(edgeStartSk, LayerMath.Mul(along,
                LayerMath.Dot(LayerMath.Sub(endpointSk, edgeStartSk), along)));
            var labelSk = LayerMath.Add(LayerMath.Mul(LayerMath.Add(endpointSk, projection), 0.5),
                LayerMath.Mul(along, 0.004));
            var label = TransformPoint(TransformPoint(labelSk, skToPartMat), partToWorldMat);
            assembly.ClearSelection2(true);
            Need(point.Select4(false, null) && ((IEntity)edge).Select4(true, null),
                "APPLY: không chọn được đầu đường cắt và cạnh 3D để ghi độ lệch Bend");
            var display = assembly.AddDimension2(label[0], label[1], label[2]) as DisplayDimension;
            var dimension = display?.GetDimension2(0) as Dimension;
            assembly.ClearSelection2(true);
            Need(dimension != null && dimension.DrivenState == (int)swDimensionDrivenState_e.swDimensionDriving &&
                Math.Abs(Math.Abs(dimension.SystemValue) - offset) <= Eps,
                "APPLY: SOLIDWORKS không tạo được độ lệch đúng giữa đầu đường cắt và cạnh 3D");
        }

        #endregion
    }
}
