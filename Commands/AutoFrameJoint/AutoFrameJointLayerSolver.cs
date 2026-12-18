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
    /// Principled Layer-by-Layer Sheet-Metal Frame Joint Solver &amp; Native NormalCut Writer.
    /// Supports arbitrary N-strip profiles (L, U, C, Z, Hat/Omega, stepped channels, angled folds,
    /// Base-Flange polylines as well as Base-Flange + Edge-Flange models) across acute (&lt;90 deg),
    /// right (90 deg), and obtuse (&gt;90 deg) joint angles while preserving 100% of AFJ's native
    /// SolidWorks cutting principles:
    ///   - Cut-Extrude with NormalCut = true, Blind, depth = t + 0.10 mm
    ///   - 2D Sketches directly on existing Part Face2 skins (0 new Reference Planes)
    ///   - swFullyConstrained (status = 3), 0 dangling, 0 overdefining, 0 Fix, 0 Convert Entities
    ///   - 0.10 mm manufacturing fit clearance, 0 B-rep interference, full owned-feature rollback.
    /// </summary>
    internal static partial class AutoFrameJointLayerSolver
    {
        internal const string RuleId = "LAYER_BY_LAYER_NORMAL_BLIND";
        internal const string Policy = "PER_FOLD_NORMAL_BLIND_T_PLUS_OVERRUN";
        private const double Eps = 1e-7;
        private const double Tiny = 1e-10;

        #region Pure-Math Layer Geometry Kernel (Unit-Testable Without COM)

        internal sealed class LayerInterval
        {
            internal double Low;
            internal double High;
            internal double Intercept; // x(v) = Intercept + Slope * v
            internal double Slope;
            internal string SourceTag;

            internal double At(double v) { return Intercept + Slope * v; }

            internal LayerInterval Clone()
            {
                return new LayerInterval
                {
                    Low = Low,
                    High = High,
                    Intercept = Intercept,
                    Slope = Slope,
                    SourceTag = SourceTag
                };
            }
        }

        internal static class LayerMath
        {
            internal static bool Finite(double x)
            {
                return !double.IsNaN(x) && !double.IsInfinity(x);
            }

            internal static double Dot(double[] a, double[] b)
            {
                return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
            }

            internal static double[] Add(double[] a, double[] b)
            {
                return new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] };
            }

            internal static double[] Sub(double[] a, double[] b)
            {
                return new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
            }

            internal static double[] Mul(double[] a, double s)
            {
                return new[] { a[0] * s, a[1] * s, a[2] * s };
            }

            internal static double[] Cross(double[] a, double[] b)
            {
                return new[]
                {
                    a[1] * b[2] - a[2] * b[1],
                    a[2] * b[0] - a[0] * b[2],
                    a[0] * b[1] - a[1] * b[0]
                };
            }

            internal static double Norm(double[] a)
            {
                return Math.Sqrt(Dot(a, a));
            }

            internal static double[] Unit(double[] a)
            {
                double n = Norm(a);
                if (n < 1e-12 || !Finite(n))
                    throw new InvalidOperationException("UNVERIFIED_RULE: zero vector in LayerSolver");
                return Mul(a, 1.0 / n);
            }

            internal static double Clamp(double x, double lo, double hi)
            {
                return x < lo ? lo : (x > hi ? hi : x);
            }

            /// <summary>
            /// Computes true interior corner angle in degrees (0..180) from outgoing joint unit vectors.
            /// Because body vectors from the joint are -outA and -outB, (-outA).(-outB) = outA.outB = cos(theta_interior):
            ///   theta &lt; 90 deg =&gt; ACUTE (goc nhon)
            ///   theta == 90 deg =&gt; RIGHT_90 (goc vuong)
            ///   theta &gt; 90 deg =&gt; OBTUSE (goc tu)
            /// </summary>
            internal static double ComputeInteriorAngleDegrees(double[] outA, double[] outB)
            {
                return Math.Atan2(Norm(Cross(outA, outB)), Dot(outA, outB)) * (180.0 / Math.PI);
            }

            internal static string ClassifyInteriorAngle(double interiorDegrees)
            {
                if (Math.Abs(interiorDegrees - 90.0) <= 0.05) return "RIGHT_90";
                return interiorDegrees < 90.0 ? "ACUTE" : "OBTUSE";
            }

            /// <summary>
            /// Intersects two coplanar lines P1 + t1*D1 and P2 + t2*D2 in 3D (projected onto their shared plane).
            /// </summary>
            internal static bool IntersectCoplanarLines(
                double[] p1, double[] d1, double[] p2, double[] d2, double[] planeNormal,
                out double t1, out double t2, out double[] hit)
            {
                t1 = 0; t2 = 0; hit = null;
                double[] n = Unit(planeNormal);
                double[] c = Cross(d1, d2);
                double det = Dot(c, n);
                if (Math.Abs(det) < 1e-9) return false;
                double[] rhs = Sub(p2, p1);
                t1 = Dot(Cross(rhs, d2), n) / det;
                t2 = Dot(Cross(rhs, d1), n) / det;
                hit = Add(p1, Mul(d1, t1));
                return hit.All(Finite);
            }

            internal sealed class UnequalMiterSolution
            {
                internal double InterceptW, SlopeW;
                internal double InterceptL, SlopeL;
                internal double[] NearWorld, FarWorld;

                internal bool HasButtClosureW;
                internal double SplitVW;
                internal bool FarAtHighW;
                internal double ButtInterceptW, ButtSlopeW;

                internal bool HasButtClosureL;
                internal double SplitVL;
                internal bool FarAtHighL;
                internal double ButtInterceptL, ButtSlopeL;
            }

            /// <summary>
            /// Computes exact coplanar miter equations with automatic unequal-width closed butt transition:
            /// - When |lenW - lenL| &lt;= 0.1 mm: classic single-segment miter from near-near to far-far.
            /// - When widths differ (|lenW - lenL| &gt; 0.1 mm): uses the true angle bisector from the outer
            ///   corner across the narrower strip width, then turns along the narrower strip's inner edge
            ///   line (with exact fitGap clearance) so the wider web closes flush with zero triangular gap.
            /// </summary>
            internal static bool SolveCoplanarMiterUnequalAware(
                double[] baseW, double[] axisW, double[] uW, double lenW,
                double[] baseL, double[] axisL, double[] uL, double lenL,
                double[] commonNormal, double fitGap,
                out UnequalMiterSolution sol,
                double narrowNearInset = 0.0)
            {
                sol = null;
                if (lenW <= 1e-6 || lenL <= 1e-6) return false;

                // Equal widths: preserve exact existing single-segment miter behavior.
                if (Math.Abs(lenW - lenL) <= 1e-4)
                {
                    double eqAW, eqBW, eqAL, eqBL;
                    double[] nearPt, farPt;
                    if (!SolveCoplanarMiter(baseW, axisW, uW, lenW, baseL, axisL, uL, lenL,
                        commonNormal, fitGap, out eqAW, out eqBW, out eqAL, out eqBL, out nearPt, out farPt))
                        return false;
                    sol = new UnequalMiterSolution
                    {
                        InterceptW = eqAW,
                        SlopeW = eqBW,
                        InterceptL = eqAL,
                        SlopeL = eqBL,
                        NearWorld = nearPt,
                        FarWorld = farPt,
                        FarAtHighW = Dot(Mul(axisL, -1.0), uW) < 0,
                        FarAtHighL = Dot(Mul(axisW, -1.0), uL) < 0
                    };
                    return true;
                }

                double[] n = Unit(commonNormal);
                double[] baseLp = Sub(baseL, Mul(n, Dot(Sub(baseL, baseW), n)));

                double sigmaW = Dot(Mul(axisL, -1.0), uW);
                double sigmaL = Dot(Mul(axisW, -1.0), uL);
                if (Math.Abs(sigmaW) < 1e-6 || Math.Abs(sigmaL) < 1e-6) return false;

                double vW_near = sigmaW < 0 ? 0.0 : lenW;
                double vW_far = sigmaW < 0 ? lenW : 0.0;
                double vL_near = sigmaL < 0 ? 0.0 : lenL;
                double vL_far = sigmaL < 0 ? lenL : 0.0;

                double inset = narrowNearInset > 1e-9 ? narrowNearInset : 0.0;
                double vW_nearEff = lenL > lenW + 1e-4 && inset > 0.0 && inset < lenW - 1e-4
                    ? (vW_far > vW_near ? vW_near + inset : vW_near - inset)
                    : vW_near;
                double vL_nearEff = lenW > lenL + 1e-4 && inset > 0.0 && inset < lenL - 1e-4
                    ? (vL_far > vL_near ? vL_near + inset : vL_near - inset)
                    : vL_near;

                double[] pW_near = Add(baseW, Mul(uW, vW_nearEff));
                double[] pW_far = Add(baseW, Mul(uW, vW_far));
                double[] pL_near = Add(baseLp, Mul(uL, vL_nearEff));
                double[] pL_far = Add(baseLp, Mul(uL, vL_far));

                double xW_far, xL_far;
                double[] farWorld;
                if (!IntersectCoplanarLines(pW_far, axisW, pL_far, axisL, n, out xW_far, out xL_far, out farWorld))
                    return false;

                // True interior angle bisector pointing inward from the outer corner farWorld.
                double[] rawBisector = Add(Mul(axisW, -1.0), Mul(axisL, -1.0));
                if (Norm(rawBisector) < 1e-6) return false;
                double[] bisectorDir = Unit(rawBisector);

                // Normal to bisector in common plane pointing into +axisL.
                double[] miterNormal = Unit(Cross(bisectorDir, n));
                if (Dot(miterNormal, axisL) < 0) miterNormal = Mul(miterNormal, -1.0);
                double cosL = Dot(miterNormal, axisL);
                double cosW = Dot(miterNormal, axisW);
                if (Math.Abs(cosL) < 1e-5 || Math.Abs(cosW) < 1e-5) return false;

                double bW = -Dot(miterNormal, uW) / cosW;
                double aW = (Dot(miterNormal, farWorld) - Dot(miterNormal, baseW)) / cosW;

                double bL = -Dot(miterNormal, uL) / cosL;
                double aL = (Dot(miterNormal, farWorld) - Dot(miterNormal, baseLp)) / cosL - fitGap / Math.Abs(cosL);

                if (!Finite(aW) || !Finite(bW) || !Finite(aL) || !Finite(bL))
                    return false;

                var result = new UnequalMiterSolution
                {
                    InterceptW = aW,
                    SlopeW = bW,
                    InterceptL = aL,
                    SlopeL = bL,
                    FarWorld = farWorld,
                    FarAtHighW = vW_far > vW_near,
                    FarAtHighL = vL_far > vL_near
                };

                if (lenL > lenW + 1e-4)
                {
                    // Winner is narrow, Loser is wider: miter ends where bisector meets Winner's inner edge,
                    // then Loser turns along Winner's inner edge (with exact perpendicular fitGap clearance).
                    double tBis, tEdge;
                    double[] innerCorner;
                    if (!IntersectCoplanarLines(farWorld, bisectorDir, pW_near, axisW, n, out tBis, out tEdge, out innerCorner))
                        return false;
                    result.NearWorld = innerCorner;

                    double[] nW_near = Unit(Cross(axisW, n));
                    if (Dot(nW_near, axisL) < 0) nW_near = Mul(nW_near, -1.0);
                    double denL = Dot(axisL, nW_near);
                    if (Math.Abs(denL) < 1e-5) return false;

                    double aL_butt = (Dot(Sub(pW_near, baseLp), nW_near) - fitGap) / denL;
                    double bL_butt = -Dot(uL, nW_near) / denL;
                    double slopeDiff = bL - bL_butt;
                    if (Math.Abs(slopeDiff) < 1e-9) return false;

                    double vSplitL = (aL_butt - aL) / slopeDiff;
                    if (!Finite(aL_butt) || !Finite(bL_butt) || !Finite(vSplitL))
                        return false;
                    if (vSplitL <= 1e-5 || vSplitL >= lenL - 1e-5)
                        return false;

                    result.HasButtClosureL = true;
                    result.SplitVL = vSplitL;
                    result.ButtInterceptL = aL_butt;
                    result.ButtSlopeL = bL_butt;
                }
                else
                {
                    // Loser is narrow, Winner is wider: miter ends where bisector meets Loser's inner edge,
                    // then Winner turns along Loser's inner edge (with fitGap clearance to Loser's intact side edge).
                    double tBis, tEdge;
                    double[] innerCorner;
                    if (!IntersectCoplanarLines(farWorld, bisectorDir, pL_near, axisL, n, out tBis, out tEdge, out innerCorner))
                        return false;
                    result.NearWorld = innerCorner;

                    double[] nL_near = Unit(Cross(axisL, n));
                    if (Dot(nL_near, axisW) < 0) nL_near = Mul(nL_near, -1.0);
                    double denW = Dot(axisW, nL_near);
                    if (Math.Abs(denW) < 1e-5) return false;

                    double aW_butt = (Dot(Sub(pL_near, baseW), nL_near) - fitGap) / denW;
                    double bW_butt = -Dot(uW, nL_near) / denW;
                    double slopeDiff = bW - bW_butt;
                    if (Math.Abs(slopeDiff) < 1e-9) return false;

                    double vSplitW = (aW_butt - aW) / slopeDiff;
                    if (!Finite(aW_butt) || !Finite(bW_butt) || !Finite(vSplitW))
                        return false;
                    if (vSplitW <= 1e-5 || vSplitW >= lenW - 1e-5)
                        return false;

                    result.HasButtClosureW = true;
                    result.SplitVW = vSplitW;
                    result.ButtInterceptW = aW_butt;
                    result.ButtSlopeW = bW_butt;
                }

                sol = result;
                return true;
            }

            /// <summary>
            /// Computes the exact oblique/right/obtuse Miter cut equations for a coplanar internal 2-bend strip pair:
            ///   Winner cut: x_W(v_W) = aW + bW * v_W  (zero gap, passes from near-near to far-far)
            ///   Loser cut:  x_L(v_L) = aL + bL * v_L  (shifted back by perpendicular Euclidean fit gap = 0.10 mm).
            /// </summary>
            internal static bool SolveCoplanarMiter(
                double[] baseW, double[] axisW, double[] uW, double lenW,
                double[] baseL, double[] axisL, double[] uL, double lenL,
                double[] commonNormal, double fitGap,
                out double aW, out double bW, out double aL, out double bL,
                out double[] nearWorld, out double[] farWorld)
            {
                aW = bW = aL = bL = 0;
                nearWorld = farWorld = null;

                // Project baseL onto Winner's plane so small (<1e-7) numerical normal differences vanish.
                double[] n = Unit(commonNormal);
                double[] baseLp = Sub(baseL, Mul(n, Dot(Sub(baseL, baseW), n)));

                // Determine which transverse edge (0 vs len) is the inner ("near") corner facing the peer's body (-peerAxis).
                double sigmaW = Dot(Mul(axisL, -1.0), uW);
                double sigmaL = Dot(Mul(axisW, -1.0), uL);
                if (Math.Abs(sigmaW) < 1e-6 || Math.Abs(sigmaL) < 1e-6) return false;

                double vW_near = sigmaW < 0 ? 0.0 : lenW;
                double vW_far = sigmaW < 0 ? lenW : 0.0;
                double vL_near = sigmaL < 0 ? 0.0 : lenL;
                double vL_far = sigmaL < 0 ? lenL : 0.0;

                double[] pW_near = Add(baseW, Mul(uW, vW_near));
                double[] pW_far = Add(baseW, Mul(uW, vW_far));
                double[] pL_near = Add(baseLp, Mul(uL, vL_near));
                double[] pL_far = Add(baseLp, Mul(uL, vL_far));

                double xW_near, xL_near, xW_far, xL_far;
                if (!IntersectCoplanarLines(pW_near, axisW, pL_near, axisL, n, out xW_near, out xL_near, out nearWorld))
                    return false;
                if (!IntersectCoplanarLines(pW_far, axisW, pL_far, axisL, n, out xW_far, out xL_far, out farWorld))
                    return false;

                double[] miterDir = Sub(farWorld, nearWorld);
                if (Norm(miterDir) < 1e-6) return false;
                miterDir = Unit(miterDir);

                bW = (xW_far - xW_near) / (vW_far - vW_near);
                aW = xW_near - bW * vW_near;

                // Normal to miter line in the common plane pointing into Loser's outgoing direction (+axisL):
                double[] miterNormal = Unit(Cross(miterDir, n));
                if (Dot(miterNormal, axisL) < 0) miterNormal = Mul(miterNormal, -1.0);
                double cosL = Dot(miterNormal, axisL);
                if (cosL < 1e-5) return false;

                double axialShiftL = fitGap / cosL;
                bL = (xL_far - xL_near) / (vL_far - vL_near);
                aL = (xL_near - bL * vL_near) - axialShiftL;
                return Finite(aW) && Finite(bW) &&
                       Finite(aL) && Finite(bL);
            }

            /// <summary>
            /// Computes exact affine cutoff x_L(v) = intercept + slope * v on Loser strip S_L
            /// so that S_L's full [0, t_L] NormalCut end-face clears obstacle plane (obsPoint, obsNormalToLoser)
            /// by exact Euclidean distance fitGap.
            /// obsNormalToLoser MUST be a unit vector pointing from Winner toward Loser's kept body (Dot(obsNormalToLoser, axisL) &lt; 0).
            /// </summary>
            internal static bool SolveLoserPlaneClearance(
                double[] baseL, double[] axisL, double[] uL, double[] normalL, double tL,
                double[] obsPoint, double[] obsNormalToLoser, double fitGap,
                out double intercept, out double slope)
            {
                intercept = slope = 0;
                double[] nW = Unit(obsNormalToLoser);
                if (Dot(nW, axisL) > 0) nW = Mul(nW, -1.0);
                double dL = -Dot(nW, axisL); // > 0
                if (dL < 1e-5) return false;

                double baseTerm = Dot(Sub(baseL, obsPoint), nW);
                double uTerm = Dot(uL, nW);
                double nTerm = Dot(normalL, nW);
                double minThicknessTerm = nTerm < 0 ? tL * nTerm : 0.0;

                intercept = (baseTerm + minThicknessTerm - fitGap) / dL;
                slope = uTerm / dL;
                return Finite(intercept) && Finite(slope);
            }

            /// <summary>
            /// Applies Rule A3:
            /// 1. Partitions [0, stripLength] into elementary sub-intervals and selects the governing (minimum x) active cut line on each.
            /// 2. Extends uncontacted edge/interior gaps along the neighboring active cut line so the strip cuts cleanly across its full width [0, stripLength] with zero leftover slivers.
            /// 3. Merges adjacent intervals whose cut lines are collinear or differ by at most microStepThreshold (flattening sheet/bend micro-steps).
            /// </summary>
            internal static List<LayerInterval> SimplifyIntervalsRuleA3(
                double stripLength, IList<LayerInterval> raw, double microStepThreshold)
            {
                return SimplifyIntervalsRuleA3(0.0, stripLength, raw, microStepThreshold);
            }

            internal static List<LayerInterval> SimplifyIntervalsRuleA3(
                double minBoundV, double maxBoundV, IList<LayerInterval> raw, double microStepThreshold)
            {
                if (maxBoundV - minBoundV <= 1e-6) return new List<LayerInterval>();

                var valid = (raw ?? new LayerInterval[0])
                    .Where(it => it != null && it.High - it.Low > 1e-6 &&
                                 Finite(it.Intercept) && Finite(it.Slope))
                    .Select(it => new LayerInterval
                    {
                        Low = Clamp(it.Low, minBoundV, maxBoundV),
                        High = Clamp(it.High, minBoundV, maxBoundV),
                        Intercept = it.Intercept,
                        Slope = it.Slope,
                        SourceTag = it.SourceTag
                    })
                    .Where(it => it.High - it.Low > 1e-6)
                    .ToList();

                if (valid.Count == 0) return new List<LayerInterval>();

                // Collect knot points including any interior intersections between two affine lines.
                var knots = new List<double> { minBoundV, maxBoundV };
                foreach (var it in valid) { knots.Add(it.Low); knots.Add(it.High); }
                for (int i = 0; i < valid.Count; i++)
                {
                    for (int j = i + 1; j < valid.Count; j++)
                    {
                        double ds = valid[i].Slope - valid[j].Slope;
                        if (Math.Abs(ds) > 1e-9)
                        {
                            double vk = (valid[j].Intercept - valid[i].Intercept) / ds;
                            if (vk > minBoundV && vk < maxBoundV) knots.Add(vk);
                        }
                    }
                }

                knots.Sort();
                var uniqueKnots = new List<double>();
                foreach (double k in knots)
                    if (uniqueKnots.Count == 0 || k - uniqueKnots[uniqueKnots.Count - 1] > 1e-6)
                        uniqueKnots.Add(k);
                if (uniqueKnots.Count < 2) uniqueKnots = new List<double> { minBoundV, maxBoundV };
                else uniqueKnots[uniqueKnots.Count - 1] = maxBoundV;

                // Evaluate lower envelope (smallest x = deepest required cut) on each sub-interval.
                var cells = new List<LayerInterval>();
                for (int k = 0; k + 1 < uniqueKnots.Count; k++)
                {
                    double lo = uniqueKnots[k], hi = uniqueKnots[k + 1];
                    if (hi - lo <= 1e-6) continue;
                    double mid = 0.5 * (lo + hi);
                    LayerInterval best = null;
                    double bestVal = double.PositiveInfinity;
                    foreach (var cand in valid)
                    {
                        if (cand.Low <= mid + 1e-7 && cand.High >= mid - 1e-7)
                        {
                            double val = cand.At(mid);
                            if (val < bestVal - 1e-9)
                            {
                                bestVal = val;
                                best = cand;
                            }
                        }
                    }
                    if (best != null)
                    {
                        cells.Add(new LayerInterval
                        {
                            Low = lo,
                            High = hi,
                            Intercept = best.Intercept,
                            Slope = best.Slope,
                            SourceTag = best.SourceTag
                        });
                    }
                    else
                    {
                        cells.Add(new LayerInterval
                        {
                            Low = lo,
                            High = hi,
                            Intercept = double.NaN,
                            Slope = 0,
                            SourceTag = "UNCONTACTED_GAP"
                        });
                    }
                }

                // The affine plane has authority only where the swept corridor
                // measured contact. Continue square at the measured edge;
                // projecting the slope beyond it leaves long pointed offcuts.
                for (int i = 0; i < cells.Count; i++)
                {
                    if (!double.IsNaN(cells[i].Intercept)) continue;
                    LayerInterval left = i > 0 ? cells[i - 1] : null;
                    int end = i + 1;
                    while (end < cells.Count && double.IsNaN(cells[end].Intercept)) end++;
                    LayerInterval right = end < cells.Count ? cells[end] : null;
                    double leftStation = left == null ? double.PositiveInfinity : left.At(left.High);
                    double rightStation = right == null ? double.PositiveInfinity : right.At(right.Low);
                    double station = Math.Min(leftStation, rightStation);
                    for (; i < end; i++)
                    {
                        cells[i].Intercept = station;
                        cells[i].SourceTag = "STRAIGHT_CONTACT_CONTINUATION";
                    }
                    i--;
                }

                cells.RemoveAll(c => double.IsNaN(c.Intercept));
                if (cells.Count == 0) return cells;

                // Coalesce identical affine segments first.
                var merged = new List<LayerInterval> { cells[0].Clone() };
                for (int i = 1; i < cells.Count; i++)
                {
                    var prev = merged[merged.Count - 1];
                    var cur = cells[i];
                    if (Math.Abs(prev.Slope - cur.Slope) < 1e-7 &&
                        Math.Abs(prev.At(cur.Low) - cur.At(cur.Low)) < 1e-6 &&
                        Math.Abs(cur.Low - prev.High) < 2e-6)
                    {
                        prev.High = cur.High;
                    }
                    else
                    {
                        merged.Add(cur.Clone());
                    }
                }

                // Flatten micro-steps (|dx| <= microStepThreshold) by adopting the deeper collision-safe line.
                if (microStepThreshold > 0 && merged.Count > 1)
                {
                    bool changed = true;
                    while (changed && merged.Count > 1)
                    {
                        changed = false;
                        for (int i = 0; i + 1 < merged.Count; i++)
                        {
                            var a = merged[i];
                            var b = merged[i + 1];
                            if (Math.Abs(a.Slope - b.Slope) < 1e-6)
                            {
                                double diff = Math.Abs(a.At(b.Low) - b.At(b.Low));
                                if (diff <= microStepThreshold)
                                {
                                    bool aDeeper = a.At(b.Low) <= b.At(b.Low);
                                    var pick = aDeeper ? a : b;
                                    merged[i] = new LayerInterval
                                    {
                                        Low = a.Low,
                                        High = b.High,
                                        Intercept = pick.Intercept,
                                        Slope = pick.Slope,
                                        SourceTag = pick.SourceTag + "+FLAT"
                                    };
                                    merged.RemoveAt(i + 1);
                                    changed = true;
                                    break;
                                }
                            }
                        }
                    }
                }

                return merged;
            }

            /// <summary>
            /// Resolves a planar face's true outward unit normal from SolidWorks B-rep data.
            /// Uses Face2.Normal when valid (already oriented outward from the solid), with
            /// Surface.PlaneParams + FaceInSurfaceSense() as deterministic fallback.
            /// </summary>
            internal static double[] ResolveOutwardFaceNormal(
                double[] planeRawNormal, double[] faceNormal, bool faceInSurfaceSense)
            {
                if (faceNormal != null && faceNormal.Length >= 3 && Norm(faceNormal) > 1e-9)
                    return Unit(faceNormal);
                double[] rawUnit = Unit(planeRawNormal ?? new[] { 0.0, 0.0, 0.0 });
                return faceInSurfaceSense ? Mul(rawUnit, -1.0) : rawUnit;
            }

            /// <summary>
            /// Determines whether a Winner planar face blocks Loser's incoming material along +loserAxis.
            /// True iff the face's outward B-rep normal opposes loserAxis (Dot(outwardNormal, loserAxis) &lt; -1e-3),
            /// independent of joint angle and whether the face is recessed behind a protruding flange/lip.
            /// </summary>
            internal static bool IsFrontFacingObstaclePlane(
                double[] outwardNormal, double[] loserAxis, out double[] nTowardLoser)
            {
                nTowardLoser = null;
                if (outwardNormal == null || outwardNormal.Length < 3 ||
                    loserAxis == null || loserAxis.Length < 3)
                    return false;
                double[] nOut = Unit(outwardNormal);
                double[] axis = Unit(loserAxis);
                if (Norm(nOut) < 1e-9 || Norm(axis) < 1e-9)
                    return false;
                if (Dot(nOut, axis) >= -1e-3)
                    return false;
                nTowardLoser = nOut;
                return true;
            }

            private static bool IsBendFaceSourceTag(string tag)
            {
                return !string.IsNullOrEmpty(tag) &&
                       tag.IndexOf("WINNER_BEND_FACE", StringComparison.Ordinal) >= 0;
            }

            /// <summary>
            /// Absorbs sub-millimetre steps (&lt;= bendMicroStepTol) strictly between a curved bend
            /// silhouette (WINNER_BEND_FACE) and an adjacent same-slope interval by adopting the
            /// deeper collision-safe station, while preserving all planar seams and real stepped ledges.
            /// </summary>
            internal static List<LayerInterval> FlattenBendMicroSteps(
                IList<LayerInterval> intervals, double bendMicroStepTol)
            {
                var merged = (intervals ?? new LayerInterval[0])
                    .Where(it => it != null)
                    .Select(it => it.Clone())
                    .ToList();
                if (bendMicroStepTol <= 0 || merged.Count <= 1)
                    return merged;

                bool changed = true;
                while (changed && merged.Count > 1)
                {
                    changed = false;
                    for (int i = 0; i + 1 < merged.Count; i++)
                    {
                        var a = merged[i];
                        var b = merged[i + 1];
                        if (Math.Abs(b.Low - a.High) > 2e-6) continue;
                        if (Math.Abs(a.Slope - b.Slope) >= 1e-6) continue;
                        if (!IsBendFaceSourceTag(a.SourceTag) && !IsBendFaceSourceTag(b.SourceTag)) continue;

                        double diff = Math.Abs(a.At(b.Low) - b.At(b.Low));
                        if (diff <= bendMicroStepTol)
                        {
                            bool aDeeper = a.At(b.Low) <= b.At(b.Low);
                            var pick = aDeeper ? a : b;
                            string tag = pick.SourceTag.EndsWith("+BEND_FLAT", StringComparison.Ordinal)
                                ? pick.SourceTag
                                : (pick.SourceTag + "+BEND_FLAT");
                            merged[i] = new LayerInterval
                            {
                                Low = a.Low,
                                High = b.High,
                                Intercept = pick.Intercept,
                                Slope = pick.Slope,
                                SourceTag = tag
                            };
                            merged.RemoveAt(i + 1);
                            changed = true;
                            break;
                        }
                    }
                }

                return merged;
            }

            internal sealed class UncontactedRunStripInput
            {
                internal int PrevIndex;
                internal int NextIndex;
                internal bool IsUncontacted;
                internal double High;
                internal double OuterStation;
                internal double? AnchorAtLowV;
                internal bool AnchorAtLowVHasSlice;
                internal double? AnchorAtHighV;
                internal bool AnchorAtHighVHasSlice;
            }

            internal sealed class UncontactedRunTrimPlan
            {
                internal int StripIndex;
                internal double Station;
                internal double OuterCap;
                internal bool GovernedByAnchor;
                internal int AnchorStripIndex;
                internal bool AnchorAtHighV;
                internal int SecondaryAnchorStripIndex;
                internal bool SecondaryAnchorAtHighV;
                internal int HopDistance;
                internal bool IsBridge;
                internal int[] RunStripIndices;
            }

            internal sealed class UncontactedRunSolveResult
            {
                internal List<UncontactedRunTrimPlan> Plans;
                internal int[] MissingAnchorRun;
            }

            internal static double ComputeStripOuterEnvelopeStation(
                double[] worldBase, double[] worldAxis, double[] worldU, double[] worldNormal,
                double minV, double maxV, double thickness, double[] d, double limit)
            {
                double denom = Dot(worldAxis, d);
                if (!Finite(denom) || denom <= 1e-6) return double.PositiveInfinity;

                double stripExitMinV = double.PositiveInfinity;
                foreach (double v in new[] { minV, maxV })
                {
                    double maxOverThickness = double.NegativeInfinity;
                    foreach (double h in new[] { 0.0, thickness })
                    {
                        double[] pt = Add(worldBase, Add(Mul(worldU, v), Mul(worldNormal, h)));
                        double xExit = (limit - Dot(pt, d)) / denom;
                        if (xExit > maxOverThickness) maxOverThickness = xExit;
                    }
                    if (maxOverThickness < stripExitMinV) stripExitMinV = maxOverThickness;
                }
                return stripExitMinV;
            }

            internal static UncontactedRunSolveResult PlanUncontactedRuns(
                UncontactedRunStripInput[] nodes, double fitGap, double eps)
            {
                var result = new UncontactedRunSolveResult
                {
                    Plans = new List<UncontactedRunTrimPlan>(),
                    MissingAnchorRun = null
                };
                if (nodes == null || nodes.Length == 0) return result;

                var visited = new bool[nodes.Length];
                for (int i = 0; i < nodes.Length; i++)
                {
                    if (nodes[i] == null || !nodes[i].IsUncontacted || visited[i]) continue;

                    int start = i;
                    var seenBack = new HashSet<int> { start };
                    while (true)
                    {
                        int prev = nodes[start].PrevIndex;
                        if (prev < 0 || prev >= nodes.Length) break;
                        if (nodes[prev] == null || !nodes[prev].IsUncontacted ||
                            nodes[prev].NextIndex != start || visited[prev])
                        {
                            break;
                        }
                        if (!seenBack.Add(prev))
                        {
                            start = i;
                            break;
                        }
                        start = prev;
                    }

                    var run = new List<int>();
                    int cur = start;
                    while (cur >= 0 && cur < nodes.Length && nodes[cur] != null &&
                           nodes[cur].IsUncontacted && !visited[cur])
                    {
                        run.Add(cur);
                        visited[cur] = true;
                        int next = nodes[cur].NextIndex;
                        if (next < 0 || next >= nodes.Length || nodes[next] == null ||
                            !nodes[next].IsUncontacted || nodes[next].PrevIndex != cur)
                        {
                            break;
                        }
                        cur = next;
                    }

                    int first = run[0];
                    int last = run[run.Count - 1];
                    int afterLast = nodes[last].NextIndex;
                    bool isCycle = afterLast == first && nodes[first].PrevIndex == last;

                    int leftIdx = -1;
                    int rightIdx = -1;
                    if (!isCycle)
                    {
                        int candLeft = nodes[first].PrevIndex;
                        if (candLeft >= 0 && candLeft < nodes.Length && nodes[candLeft] != null &&
                            nodes[candLeft].NextIndex == first && !nodes[candLeft].IsUncontacted)
                        {
                            leftIdx = candLeft;
                        }
                        int candRight = nodes[last].NextIndex;
                        if (candRight >= 0 && candRight < nodes.Length && nodes[candRight] != null &&
                            nodes[candRight].PrevIndex == last && !nodes[candRight].IsUncontacted)
                        {
                            rightIdx = candRight;
                        }
                    }

                    bool runOverhangs = run.Any(idx =>
                        Finite(nodes[idx].OuterStation) && nodes[idx].High > nodes[idx].OuterStation + fitGap);
                    if (!runOverhangs) continue;

                    double? leftStation = leftIdx >= 0 ? nodes[leftIdx].AnchorAtHighV : null;
                    bool leftHasSlice = leftIdx >= 0 && nodes[leftIdx].AnchorAtHighVHasSlice;
                    double? rightStation = rightIdx >= 0 ? nodes[rightIdx].AnchorAtLowV : null;
                    bool rightHasSlice = rightIdx >= 0 && nodes[rightIdx].AnchorAtLowVHasSlice;

                    if (!leftStation.HasValue && !rightStation.HasValue)
                    {
                        result.MissingAnchorRun = run.ToArray();
                        return result;
                    }

                    bool isBridge = leftStation.HasValue && rightStation.HasValue;
                    bool useLeft;
                    if (isBridge)
                    {
                        useLeft = leftStation.Value < rightStation.Value - eps
                            ? true
                            : (rightStation.Value < leftStation.Value - eps
                                ? false
                                : (leftHasSlice || !rightHasSlice));
                    }
                    else
                    {
                        useLeft = leftStation.HasValue;
                    }

                    double anchorStation = useLeft ? leftStation.Value : rightStation.Value;
                    bool anchorHasSlice = useLeft ? leftHasSlice : rightHasSlice;
                    int primaryStrip = useLeft ? leftIdx : rightIdx;
                    bool primaryAtHighV = useLeft;

                    int secondaryStrip = -1;
                    bool secondaryAtHighV = false;
                    if (isBridge)
                    {
                        int secIdx = useLeft ? rightIdx : leftIdx;
                        bool secHasSlice = useLeft ? rightHasSlice : leftHasSlice;
                        if (secHasSlice)
                        {
                            secondaryStrip = secIdx;
                            secondaryAtHighV = !useLeft;
                        }
                    }

                    int[] runArray = run.ToArray();
                    int count = run.Count;
                    for (int step = 0; step < count; step++)
                    {
                        int k = useLeft ? step : (count - 1 - step);
                        int hop = step + 1;
                        int idx = run[k];
                        double stripOuter = nodes[idx].OuterStation;
                        double station = Math.Min(stripOuter, anchorStation);
                        if (nodes[idx].High <= station + 1e-6) continue;

                        bool governedByAnchor = anchorHasSlice && anchorStation <= stripOuter + eps;
                        result.Plans.Add(new UncontactedRunTrimPlan
                        {
                            StripIndex = idx,
                            Station = station,
                            OuterCap = stripOuter,
                            GovernedByAnchor = governedByAnchor,
                            AnchorStripIndex = governedByAnchor ? primaryStrip : -1,
                            AnchorAtHighV = primaryAtHighV,
                            SecondaryAnchorStripIndex = governedByAnchor ? secondaryStrip : -1,
                            SecondaryAnchorAtHighV = secondaryAtHighV,
                            HopDistance = governedByAnchor ? hop : 0,
                            IsBridge = isBridge,
                            RunStripIndices = runArray
                        });
                    }
                }

                return result;
            }
        }

        #endregion

        #region Layer Strip & Bend Data Model + B-Rep Extractor

        internal sealed class LayerBend
        {
            internal Face2 InnerFace;
            internal Face2 OuterFace;
            internal double[] CenterNative; // 3D point on cylinder axis
            internal double[] AxisNative;
            internal double InnerRadius;
            internal double OuterRadius;
            internal double[] RadialFirst;  // Unit radial at tangent to FirstStrip
            internal double[] RadialSecond; // Unit radial at tangent to SecondStrip
        }

        internal sealed class LayerStrip
        {
            internal int Index;
            internal double[] A;      // Native start point on Outer (zero) skin plane
            internal double[] B;      // Native end point on Outer (zero) skin plane
            internal double[] U;      // Unit transverse vector (B - A) / Length in native coords
            internal double[] Axis;   // Unit outgoing longitudinal vector toward joint in native coords
            internal double[] Normal; // Unit normal from Outer skin (0) to Inner skin (+t) in native coords
            internal double[] SupportSeedNative;
            internal double Thickness;
            internal double DefaultRadius;
            internal double Length;
            internal double PhysicalMinV; // Exact outer cross-section low v bound (e.g. -Thickness if inner mold line, 0 if outer mold line)
            internal double PhysicalMaxV; // Exact outer cross-section high v bound (e.g. Length + Thickness if inner mold line, Length if outer mold line)
            internal double PhysicalWidth { get { return PhysicalMaxV - PhysicalMinV; } }
            internal double FlatMinV;     // Exact low tangency coordinate on the flat face (free edge or BendToPrevious tangency)
            internal double FlatMaxV;     // Exact high tangency coordinate on the flat face (free edge or BendToNext tangency)
            internal double FlatWidth { get { return Math.Max(0.0, FlatMaxV - FlatMinV); } }
            internal double Low;
            internal double High;
            internal double ProtectedAxialBound;
            internal Face2 Outer; // Skin at w = 0
            internal Face2 Inner; // Skin at w = +Thickness
            internal Body2 SourceBody;
            internal MathTransform Transform;
            internal double[] WorldMatrix;
            internal double[] InverseMatrix;

            internal double[] WorldBase;       // World transform of (A - (A.Axis)*Axis)
            internal double[] WorldU;          // World unit transverse vector
            internal double[] WorldAxis;       // World unit outgoing axis
            internal double[] WorldNormal;     // World unit normal (Outer -> Inner)
            internal double[] WorldPlanePoint; // World transform of A (on Outer skin)

            internal LayerStrip Previous;
            internal LayerStrip Next;
            internal LayerBend BendToPrevious;
            internal LayerBend BendToNext;

            internal bool IsInternalTwoBend { get { return Previous != null && Next != null; } }
            internal bool IsTerminalOneBend { get { return (Previous == null) != (Next == null); } }
        }

        internal sealed class LayerSliceSpec
        {
            internal string EvidenceId;
            internal string FrameLabel; // "A" or "B"
            internal int StripIndex;
            internal bool IsMiter;
            internal bool SharesStepStation;
            internal Component2 CornerSupport;
            internal bool FollowsStepBlockingFace;
            internal bool LowAtFlatMidpoint;
            internal bool HighAtFlatMidpoint;
            internal bool PropagatedFromAnchor;
            internal int PropagatedAnchorStripIndex = -1;
            internal double PropagatedAnchorEdgeV = double.NaN;
            internal int PropagatedSecondaryAnchorStripIndex = -1;
            internal double PropagatedSecondaryAnchorEdgeV = double.NaN;
            internal double PropagatedOuterCap = double.PositiveInfinity;
            internal int PropagatedHopDistance;
            internal bool UseInnerSkin; // false => sketch on Outer (w=0), Direction = +Normal; true => sketch on Inner (w=t), Direction = -Normal
            internal double LowV;
            internal double HighV;
            internal double Intercept; // x(v) = Intercept + Slope * v in native strip coords (x = Dot(p, strip.Axis))
            internal double Slope;
            internal double CapX;      // Outer closure x_cap > max(x(LowV), x(HighV))
            internal double[] SupportPointNative;
            internal double[] CutDirectionNative;
            internal double[][] PolygonNative;
            internal double LastSimulatedRemovedVolume;
            internal double ExpectedPostCutVolume;

            internal LayerSliceSpec Clone()
            {
                return new LayerSliceSpec
                {
                    EvidenceId = EvidenceId,
                    FrameLabel = FrameLabel,
                    StripIndex = StripIndex,
                    IsMiter = IsMiter,
                    SharesStepStation = SharesStepStation,
                    CornerSupport = CornerSupport,
                    FollowsStepBlockingFace = FollowsStepBlockingFace,
                    LowAtFlatMidpoint = LowAtFlatMidpoint,
                    HighAtFlatMidpoint = HighAtFlatMidpoint,
                    PropagatedFromAnchor = PropagatedFromAnchor,
                    PropagatedAnchorStripIndex = PropagatedAnchorStripIndex,
                    PropagatedAnchorEdgeV = PropagatedAnchorEdgeV,
                    PropagatedSecondaryAnchorStripIndex = PropagatedSecondaryAnchorStripIndex,
                    PropagatedSecondaryAnchorEdgeV = PropagatedSecondaryAnchorEdgeV,
                    PropagatedOuterCap = PropagatedOuterCap,
                    PropagatedHopDistance = PropagatedHopDistance,
                    UseInnerSkin = UseInnerSkin,
                    LowV = LowV,
                    HighV = HighV,
                    Intercept = Intercept,
                    Slope = Slope,
                    CapX = CapX,
                    SupportPointNative = SupportPointNative == null ? null : (double[])SupportPointNative.Clone(),
                    CutDirectionNative = CutDirectionNative == null ? null : (double[])CutDirectionNative.Clone(),
                    PolygonNative = PolygonNative == null ? null : PolygonNative.Select(p => (double[])p.Clone()).ToArray(),
                    LastSimulatedRemovedVolume = LastSimulatedRemovedVolume,
                    ExpectedPostCutVolume = ExpectedPostCutVolume
                };
            }
        }

        internal sealed class LayerPlanContext
        {
            internal readonly List<LayerSliceSpec> SlicesA = new List<LayerSliceSpec>();
            internal readonly List<LayerSliceSpec> SlicesB = new List<LayerSliceSpec>();
            internal LayerStrip[] StripsA;
            internal LayerStrip[] StripsB;
            internal double InteriorAngleDegrees;
            internal string AngleClass;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AfjJointPlan, LayerPlanContext> PlanRegistry =
            new System.Runtime.CompilerServices.ConditionalWeakTable<AfjJointPlan, LayerPlanContext>();

        private static void Need(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("UNVERIFIED_RULE: LAYER_SOLVER " + reason);
        }

        private static object[] ArrayOf(object raw)
        {
            var arr = raw as Array;
            return arr == null ? new object[0] : arr.Cast<object>().ToArray();
        }

        private static double[] TransformPoint(double[] p, double[] m)
        {
            return AfjProfileAnalyzer.Transform(p, m);
        }

        private static double[] TransformVector(double[] v, double[] m)
        {
            return LayerMath.Unit(LayerMath.Sub(TransformPoint(v, m), TransformPoint(new double[3], m)));
        }

        private static bool PlaneMatches(Face2 face, double[] unitNormal, double support, double tol = 1e-6)
        {
            Surface s = face.GetSurface() as Surface;
            if (s == null || !s.IsPlane()) return false;
            double[] p = s.PlaneParams as double[];
            if (p == null || p.Length < 6) return false;
            double[] fn = LayerMath.Unit(new[] { p[0], p[1], p[2] });
            if (Math.Abs(LayerMath.Dot(fn, unitNormal)) < 0.99999) return false;
            double d = LayerMath.Dot(new[] { p[3], p[4], p[5] }, unitNormal);
            return Math.Abs(d - support) <= tol && face.GetArea() > 1e-12;
        }

        private static bool FaceContainsPoint(Face2 face, double[] nativePoint, double tol = 1e-6)
        {
            double[] q = face.GetClosestPointOn(nativePoint[0], nativePoint[1], nativePoint[2]) as double[];
            if (q == null || q.Length < 3) return false;
            return LayerMath.Norm(LayerMath.Sub(new[] { q[0], q[1], q[2] }, nativePoint)) <= tol;
        }

        /// <summary>
        /// Extracts world longitudinal unit axis from a Part/Body even when SMBaseFlange polyline is absent
        /// (e.g., Base-Flange Tab + Edge-Flanges).
        /// </summary>
        internal static double[] ExtractWorldAxis(ModelDoc2 part, Body2 body, MathTransform transform)
        {
            double unusedT, unusedR;
            double[] nativeAxis = ExtractNativeAxisAndSheetParams(part, body, out unusedT, out unusedR);
            double[] m = transform.ArrayData as double[];
            return TransformVector(nativeAxis, m);
        }

        private static double[] ExtractNativeAxisAndSheetParams(ModelDoc2 part, Body2 body, out double thickness, out double radius)
        {
            thickness = 0;
            radius = 0;

            // Try AfjProfileAnalyzer first if available.
            try
            {
                AfjProfile prof = AfjProfileAnalyzer.Analyze(part, body);
                thickness = prof.Thickness;
                radius = prof.Radius;
                return LayerMath.Unit(prof.Axis);
            }
            catch
            {
                // Continue to general SheetMetal / B-rep extraction.
            }

            // Read SheetMetal feature thickness & bend radius if present.
            if (part != null)
            {
                foreach (Feature feat in AfjNativeFeatureTraversal.Union(part))
                {
                    if (feat.IsSuppressed()) continue;
                    if (feat.GetTypeName2() == "SheetMetal")
                    {
                        var sm = feat.GetDefinition() as SheetMetalFeatureData;
                        if (sm != null && sm.Thickness > 1e-5 && AfjTemporaryBoolean.Finite(sm.Thickness))
                        {
                            thickness = sm.Thickness;
                            radius = Math.Max(0.0, sm.BendRadius);
                            break;
                        }
                    }
                }
            }

            var faces = ArrayOf(body.GetFaces()).OfType<Face2>().ToArray();
            Need(faces.Length > 0 && faces.Length < 50000, "bounded B-rep face inventory required");

            // 1. Check cylindrical bend faces for uniform longitudinal axis.
            var cylAxes = new List<Tuple<double[], double, double>>();
            foreach (Face2 f in faces)
            {
                Surface s = f.GetSurface() as Surface;
                if (s == null || !s.IsCylinder()) continue;
                double[] cp = s.CylinderParams as double[];
                if (cp == null || cp.Length < 7) continue;
                double r = cp[6];
                if (!AfjTemporaryBoolean.Finite(r) || r <= 1e-6 || r > 0.25) continue;
                double[] ax = LayerMath.Unit(new[] { cp[3], cp[4], cp[5] });
                cylAxes.Add(Tuple.Create(ax, r, f.GetArea()));
            }

            double[] chosenAxis = null;
            if (cylAxes.Count >= 2)
            {
                // Cluster cylinder axes by direction weighted by area.
                double bestWeight = -1;
                foreach (var cand in cylAxes)
                {
                    double w = cylAxes.Where(x => Math.Abs(LayerMath.Dot(cand.Item1, x.Item1)) > 0.9999).Sum(x => x.Item3);
                    if (w > bestWeight) { bestWeight = w; chosenAxis = cand.Item1; }
                }
            }

            // 2. Fallback to longest parallel straight edges if 0 cylindrical bends (single flat bar).
            if (chosenAxis == null)
            {
                var edges = ArrayOf(body.GetEdges()).OfType<Edge>().ToArray();
                var segs = new List<Tuple<double[], double>>();
                foreach (Edge e in edges)
                {
                    Curve c = e.GetCurve() as Curve;
                    if (c == null || !c.IsLine()) continue;
                    Vertex v1 = e.GetStartVertex() as Vertex, v2 = e.GetEndVertex() as Vertex;
                    if (v1 == null || v2 == null) continue;
                    double[] p1 = v1.GetPoint() as double[], p2 = v2.GetPoint() as double[];
                    if (p1 == null || p2 == null || p1.Length < 3 || p2.Length < 3) continue;
                    double[] d = LayerMath.Sub(p2, p1);
                    double len = LayerMath.Norm(d);
                    if (len > 1e-5) segs.Add(Tuple.Create(LayerMath.Mul(d, 1.0 / len), len));
                }
                Need(segs.Count >= 2, "cannot determine frame longitudinal axis from B-rep");
                double maxLen = segs.Max(s => s.Item2);
                double bestScore = -1;
                foreach (var cand in segs.Where(s => s.Item2 >= 0.25 * maxLen))
                {
                    double score = segs.Where(s => Math.Abs(LayerMath.Dot(cand.Item1, s.Item1)) > 0.9999).Sum(s => s.Item2);
                    if (score > bestScore) { bestScore = score; chosenAxis = cand.Item1; }
                }
            }

            Need(chosenAxis != null, "longitudinal axis unavailable");

            // Infer thickness from largest paired parallel planar faces if SheetMetal feature was absent.
            if (thickness <= 1e-6)
            {
                var planar = new List<Tuple<Face2, double[], double, double>>();
                foreach (Face2 f in faces)
                {
                    Surface s = f.GetSurface() as Surface;
                    if (s == null || !s.IsPlane()) continue;
                    double[] pp = s.PlaneParams as double[];
                    if (pp == null || pp.Length < 6) continue;
                    double[] n = LayerMath.Unit(new[] { pp[0], pp[1], pp[2] });
                    if (Math.Abs(LayerMath.Dot(n, chosenAxis)) > 1e-4) continue;
                    planar.Add(Tuple.Create(f, n, LayerMath.Dot(new[] { pp[3], pp[4], pp[5] }, n), f.GetArea()));
                }
                var orderedPlanar = planar.OrderByDescending(x => x.Item4).ToArray();
                for (int i = 0; i < orderedPlanar.Length && thickness <= 1e-6; i++)
                {
                    for (int j = i + 1; j < orderedPlanar.Length; j++)
                    {
                        double dot = LayerMath.Dot(orderedPlanar[i].Item2, orderedPlanar[j].Item2);
                        if (Math.Abs(dot) < 0.99999) continue;
                        double d1 = orderedPlanar[i].Item3;
                        Surface sOther = orderedPlanar[j].Item1.GetSurface() as Surface;
                        double[] pp2 = sOther == null ? null : sOther.PlaneParams as double[];
                        double d2 = LayerMath.Dot(
                            pp2 != null && pp2.Length >= 6 ? new[] { pp2[3], pp2[4], pp2[5] } : new double[3],
                            orderedPlanar[i].Item2);
                        double sep = Math.Abs(d2 - d1);
                        if (sep >= 0.0002 && sep <= 0.025)
                        {
                            thickness = sep;
                            break;
                        }
                    }
                }
                if (radius <= 1e-7 && cylAxes.Count >= 2 && thickness > 1e-6)
                {
                    double minR = cylAxes.Where(c => Math.Abs(LayerMath.Dot(c.Item1, chosenAxis)) > 0.9999).Min(c => c.Item2);
                    radius = minR;
                }
            }

            Need(thickness > 1e-5 && thickness <= 0.05, "sheet thickness could not be verified");
            return chosenAxis;
        }

        private static LayerBend FindSharedBend(Body2 body, LayerStrip first, LayerStrip second)
        {
            var faces = ArrayOf(body.GetFaces()).OfType<Face2>().ToArray();
            var candidates = new List<Tuple<Face2, double[], double[], double>>();
            foreach (Face2 f in faces)
            {
                Surface s = f.GetSurface() as Surface;
                if (s == null || !s.IsCylinder()) continue;
                double[] cp = s.CylinderParams as double[];
                if (cp == null || cp.Length < 7) continue;
                double[] ax = LayerMath.Unit(new[] { cp[3], cp[4], cp[5] });
                if (Math.Abs(LayerMath.Dot(ax, first.Axis)) < 0.9999) continue;

                var adjFaces = ArrayOf(f.GetEdges()).OfType<Edge>()
                    .SelectMany(e => ArrayOf(e.GetTwoAdjacentFaces2()).OfType<Face2>())
                    .ToArray();
                bool touchesFirst = adjFaces.Any(af => SkinMatchesStrip(af, first));
                bool touchesSecond = adjFaces.Any(af => SkinMatchesStrip(af, second));
                if (!touchesFirst || !touchesSecond) continue;

                candidates.Add(Tuple.Create(f, new[] { cp[0], cp[1], cp[2] }, ax, cp[6]));
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                for (int j = 0; j < candidates.Count; j++)
                {
                    if (i == j) continue;
                    var inner = candidates[i];
                    var outer = candidates[j];
                    if (Math.Abs((outer.Item4 - inner.Item4) - first.Thickness) > 5e-6) continue;
                    double[] delta = LayerMath.Sub(inner.Item2, outer.Item2);
                    delta = LayerMath.Sub(delta, LayerMath.Mul(first.Axis, LayerMath.Dot(delta, first.Axis)));
                    if (LayerMath.Norm(delta) > 1e-5) continue;

                    double[] r1 = RadialAtStripTangent(outer.Item1, outer.Item2, first.Axis, outer.Item4, first);
                    double[] r2 = RadialAtStripTangent(outer.Item1, outer.Item2, first.Axis, outer.Item4, second);
                    if (r1 == null || r2 == null) continue;
                    if (LayerMath.Dot(r1, r2) <= -0.9999 || LayerMath.Norm(LayerMath.Cross(r1, r2)) <= 1e-6) continue;

                    return new LayerBend
                    {
                        InnerFace = inner.Item1,
                        OuterFace = outer.Item1,
                        CenterNative = outer.Item2,
                        AxisNative = first.Axis,
                        InnerRadius = inner.Item4,
                        OuterRadius = outer.Item4,
                        RadialFirst = r1,
                        RadialSecond = r2
                    };
                }
            }
            return null;
        }

        private static bool SkinMatchesStrip(Face2 face, LayerStrip strip)
        {
            double s0 = LayerMath.Dot(strip.A, strip.Normal);
            return PlaneMatches(face, strip.Normal, s0, 2e-6) ||
                   PlaneMatches(face, strip.Normal, s0 + strip.Thickness, 2e-6);
        }

        private static double[] RadialAtStripTangent(Face2 cylFace, double[] cylCenter, double[] axis, double radius, LayerStrip strip)
        {
            foreach (Edge edge in ArrayOf(cylFace.GetEdges()).OfType<Edge>())
            {
                Curve c = edge.GetCurve() as Curve;
                if (c == null || !c.IsLine()) continue;
                var adj = ArrayOf(edge.GetTwoAdjacentFaces2()).OfType<Face2>().ToArray();
                if (!adj.Any(f => SkinMatchesStrip(f, strip))) continue;
                Vertex v = edge.GetStartVertex() as Vertex;
                double[] p = v == null ? null : v.GetPoint() as double[];
                if (p == null || p.Length < 3) continue;
                double[] rad = LayerMath.Sub(new[] { p[0], p[1], p[2] }, cylCenter);
                rad = LayerMath.Sub(rad, LayerMath.Mul(axis, LayerMath.Dot(rad, axis)));
                if (Math.Abs(LayerMath.Norm(rad) - radius) <= 1e-5)
                    return LayerMath.Unit(rad);
            }
            return null;
        }

        /// <summary>
        /// Universal layer graph extractor: supports SMBaseFlange polylines AND general sheet-metal B-rep
        /// (Base-Flange + Edge-Flanges, Miter-Flange, Sketch-Bend, L/U/C/Z/Hat/stepped profiles).
        /// </summary>
        internal static LayerStrip[] ExtractLayerGraph(
            ModelDoc2 part, Body2 body, MathTransform transform, double[] outgoingWorld, double[] jointAnchorWorld = null)
        {
            double[] worldMat = (double[])transform.ArrayData;
            MathTransform inv = transform.Inverse() as MathTransform;
            Need(inv != null, "component inverse transform unavailable");
            double[] invMat = (double[])inv.ArrayData;

            double thickness, defaultRadius;
            double[] rawNativeAxis = ExtractNativeAxisAndSheetParams(part, body, out thickness, out defaultRadius);
            double[] nativeOut = TransformVector(outgoingWorld, invMat);
            double[] axis = LayerMath.Dot(rawNativeAxis, nativeOut) >= 0
                ? rawNativeAxis
                : LayerMath.Mul(rawNativeAxis, -1.0);

            double low = -AfjJointSolver.Projection(body, LayerMath.Mul(axis, -1.0));
            double high = AfjJointSolver.Projection(body, axis);
            Need(high - low > 1e-4, "insufficient frame span along axis");

            double sJoint = high;
            if (jointAnchorWorld != null && jointAnchorWorld.Length >= 3)
            {
                double[] anchorNative = TransformPoint(jointAnchorWorld, invMat);
                sJoint = LayerMath.Clamp(LayerMath.Dot(anchorNative, axis), low, high);
            }
            double keptSpan = Math.Max(0.0, sJoint - low);
            double minRearGuard = low + Math.Min(0.015, 0.15 * (high - low));
            double jointBackoff = sJoint - Math.Max(0.15, 0.45 * keptSpan);
            double defaultGuard = low + 0.40 * (high - low);
            double protectedBound = jointAnchorWorld != null
                ? Math.Max(minRearGuard, Math.Min(defaultGuard, jointBackoff))
                : defaultGuard;
            double seedSpanHigh = keptSpan > 0.02 ? sJoint : high;

            var faces = ArrayOf(body.GetFaces()).OfType<Face2>().ToArray();
            var strips = new List<LayerStrip>();

            // Path A: Use exact SMBaseFlange ordered sketch polyline if present AND matches all sheet skins.
            double[][] orderedLines = null;
            try
            {
                AfjProfile prof = AfjProfileAnalyzer.Analyze(part, body);
                orderedLines = AfjFoldedButtRules.Ordered(prof);
            }
            catch
            {
                orderedLines = null;
            }

            if (orderedLines != null && orderedLines.Length >= 1)
            {
                var probeStations = new List<double>();
                foreach (double frac in new[] { 0.45, 0.55, 0.35, 0.65 })
                    probeStations.Add(low + (seedSpanHigh - low) * frac);
                if (Math.Abs(seedSpanHigh - high) > 1e-5)
                {
                    foreach (double frac in new[] { 0.25, 0.35, 0.50, 0.65 })
                        probeStations.Add(low + (high - low) * frac);
                }

                bool allPaired = true;
                for (int k = 0; k < orderedLines.Length; k++)
                {
                    double[] a = orderedLines[k].Take(3).ToArray();
                    double[] b = orderedLines[k].Skip(3).Take(3).ToArray();
                    double[] u = LayerMath.Unit(LayerMath.Sub(b, a));
                    double[] n = LayerMath.Unit(LayerMath.Cross(axis, u));
                    double support = LayerMath.Dot(a, n);

                    Face2 zero = null, opposite = null;
                    double side = 0;
                    double[] seed = null;
                    foreach (double station in probeStations)
                    {
                        double[] mid = LayerMath.Mul(LayerMath.Add(a, b), 0.5);
                        double[] p = LayerMath.Add(mid, LayerMath.Mul(axis, station - LayerMath.Dot(mid, axis)));
                        var zeros = faces.Where(f => PlaneMatches(f, n, support) && FaceContainsPoint(f, p)).ToArray();
                        var plus = faces.Where(f => PlaneMatches(f, n, support + thickness) && FaceContainsPoint(f, LayerMath.Add(p, LayerMath.Mul(n, thickness)))).ToArray();
                        var minus = faces.Where(f => PlaneMatches(f, n, support - thickness) && FaceContainsPoint(f, LayerMath.Add(p, LayerMath.Mul(n, -thickness)))).ToArray();
                        if (zeros.Length == 1 && ((plus.Length == 1 && minus.Length == 0) || (minus.Length == 1 && plus.Length == 0)))
                        {
                            zero = zeros[0];
                            side = plus.Length == 1 ? 1.0 : -1.0;
                            opposite = plus.Length == 1 ? plus[0] : minus[0];
                            seed = p;
                            break;
                        }
                    }
                    if (zero == null || opposite == null) { allPaired = false; strips.Clear(); break; }

                    strips.Add(BuildStripRecord(
                        k, a, b, u, axis, LayerMath.Mul(n, side), seed,
                        thickness, defaultRadius, low, high, protectedBound,
                        zero, opposite, body, transform, worldMat, invMat));
                }

                // Check if the body has MORE paired flat strips than orderedLines (e.g., Base-Flange + Edge-Flange!).
                int totalPlanarSkinFaces = CountSheetSkinFaces(faces, axis, thickness);
                if (!allPaired || totalPlanarSkinFaces > orderedLines.Length * 2 + 2)
                {
                    strips.Clear();
                }
            }

            // Path B: Pure B-Rep sheet-metal strip chain extraction (handles Edge-Flanges, Tabs, Z/Hat/L/custom).
            if (strips.Count == 0)
            {
                double refStation = low + 0.45 * (seedSpanHigh - low);
                strips = ExtractStripsFromBRep(faces, body, axis, thickness, defaultRadius, low, high, protectedBound, refStation, transform, worldMat, invMat);
            }

            Need(strips.Count >= 1 && strips.Count <= 32, "unsupported sheet-metal strip count=" + strips.Count);

            // Wire adjacency & bends along the chain.
            for (int i = 0; i + 1 < strips.Count; i++)
            {
                LayerBend bend = FindSharedBend(body, strips[i], strips[i + 1]);
                if (bend != null)
                {
                    strips[i].Next = strips[i + 1];
                    strips[i + 1].Previous = strips[i];
                    strips[i].BendToNext = bend;
                    strips[i + 1].BendToPrevious = bend;
                }
            }

            PopulatePhysicalTransverseBounds(strips);
            return strips.ToArray();
        }

        private static void PopulatePhysicalTransverseBounds(IList<LayerStrip> strips)
        {
            foreach (var s in strips)
            {
                double baseU = LayerMath.Dot(s.A, s.U);
                double fMin0, fMax0, fMin1, fMax1;
                ProjectFaceRange(s.Outer, s.U, out fMin0, out fMax0);
                ProjectFaceRange(s.Inner, s.U, out fMin1, out fMax1);

                double minV = 0.0;
                double maxV = s.Length;

                if (s.BendToPrevious == null)
                {
                    double rawMin = Math.Min(fMin0, fMin1) - baseU;
                    if (LayerMath.Finite(rawMin)) minV = Math.Min(minV, rawMin);
                }
                else
                {
                    double bLo, bHi;
                    GetBendTransverseSpanOnStrip(s, s.BendToPrevious, out bLo, out bHi);
                    minV = Math.Min(minV, bLo);
                }

                if (s.BendToNext == null)
                {
                    double rawMax = Math.Max(fMax0, fMax1) - baseU;
                    if (LayerMath.Finite(rawMax)) maxV = Math.Max(maxV, rawMax);
                }
                else
                {
                    double bLo, bHi;
                    GetBendTransverseSpanOnStrip(s, s.BendToNext, out bLo, out bHi);
                    maxV = Math.Max(maxV, bHi);
                }

                s.PhysicalMinV = minV;
                s.PhysicalMaxV = Math.Max(minV + 1e-5, maxV);

                // Exact flat-face tangency bounds: for any bend angle (acute, 90 deg, or obtuse),
                // the bend radius vector at tangency is parallel to strip.Normal (orthogonal to strip.U),
                // so Dot(bend.CenterNative - s.A, s.U) is the exact tangency coordinate along strip.U.
                double flatLo = s.PhysicalMinV;
                double flatHi = s.PhysicalMaxV;
                if (s.BendToPrevious != null)
                {
                    double vTanPrev = LayerMath.Dot(LayerMath.Sub(s.BendToPrevious.CenterNative, s.A), s.U);
                    if (LayerMath.Finite(vTanPrev))
                        flatLo = LayerMath.Clamp(vTanPrev, s.PhysicalMinV, s.PhysicalMaxV);
                }
                if (s.BendToNext != null)
                {
                    double vTanNext = LayerMath.Dot(LayerMath.Sub(s.BendToNext.CenterNative, s.A), s.U);
                    if (LayerMath.Finite(vTanNext))
                        flatHi = LayerMath.Clamp(vTanNext, s.PhysicalMinV, s.PhysicalMaxV);
                }
                if (flatHi - flatLo > 1e-5)
                {
                    s.FlatMinV = flatLo;
                    s.FlatMaxV = flatHi;
                }
                else
                {
                    s.FlatMinV = s.PhysicalMinV;
                    s.FlatMaxV = s.PhysicalMaxV;
                }
            }
        }

        private static void GetBendTransverseSpanOnStrip(LayerStrip s, LayerBend bend, out double minV, out double maxV)
        {
            double cv = LayerMath.Dot(LayerMath.Sub(bend.CenterNative, s.A), s.U);
            double cosTotal = LayerMath.Clamp(LayerMath.Dot(bend.RadialFirst, bend.RadialSecond), -1.0, 1.0);
            double totalAngle = Math.Acos(cosTotal);
            minV = cv;
            maxV = cv;
            if (totalAngle <= 1e-7)
            {
                return;
            }

            double[] rStart = bend.RadialFirst;
            double[] rPerp = LayerMath.Unit(LayerMath.Sub(bend.RadialSecond, LayerMath.Mul(rStart, cosTotal)));
            double du = LayerMath.Dot(rStart, s.U);
            double dv = LayerMath.Dot(rPerp, s.U);

            var angles = new List<double> { 0.0, totalAngle };
            double crit = Math.Atan2(dv, du);
            for (int k = -2; k <= 2; k++)
            {
                double th = crit + k * Math.PI;
                if (th > 0.0 && th < totalAngle) angles.Add(th);
            }

            minV = double.PositiveInfinity;
            maxV = double.NegativeInfinity;
            foreach (double th in angles)
            {
                double proj = du * Math.Cos(th) + dv * Math.Sin(th);
                foreach (double rad in new[] { bend.InnerRadius, bend.OuterRadius })
                {
                    double v = cv + rad * proj;
                    if (v < minV) minV = v;
                    if (v > maxV) maxV = v;
                }
            }
        }

        private static int CountSheetSkinFaces(Face2[] faces, double[] axis, double thickness)
        {
            var planar = new List<Tuple<Face2, double[], double>>();
            foreach (Face2 f in faces)
            {
                Surface s = f.GetSurface() as Surface;
                if (s == null || !s.IsPlane()) continue;
                double[] pp = s.PlaneParams as double[];
                if (pp == null || pp.Length < 6) continue;
                double[] n = LayerMath.Unit(new[] { pp[0], pp[1], pp[2] });
                if (Math.Abs(LayerMath.Dot(n, axis)) > 1e-4) continue;
                if (f.GetArea() <= 1e-8) continue;
                planar.Add(Tuple.Create(f, n, LayerMath.Dot(new[] { pp[3], pp[4], pp[5] }, n)));
            }
            int pairedCount = 0;
            var used = new HashSet<int>();
            for (int i = 0; i < planar.Count; i++)
            {
                if (used.Contains(i)) continue;
                for (int j = i + 1; j < planar.Count; j++)
                {
                    if (used.Contains(j)) continue;
                    if (Math.Abs(LayerMath.Dot(planar[i].Item2, planar[j].Item2)) < 0.99999) continue;
                    double[] pj = ((Surface)planar[j].Item1.GetSurface()).PlaneParams as double[];
                    double sep = Math.Abs(LayerMath.Dot(new[] { pj[3], pj[4], pj[5] }, planar[i].Item2) - planar[i].Item3);
                    if (Math.Abs(sep - thickness) <= 5e-6 && TransverseOverlap(planar[i].Item1, planar[j].Item1, axis, planar[i].Item2) > 5e-4)
                    {
                        used.Add(i);
                        used.Add(j);
                        pairedCount += 2;
                        break;
                    }
                }
            }
            return pairedCount;
        }

        private static double TransverseOverlap(Face2 f1, Face2 f2, double[] axis, double[] normal)
        {
            double[] u = LayerMath.Unit(LayerMath.Cross(normal, axis));
            double min1, max1, min2, max2;
            ProjectFaceRange(f1, u, out min1, out max1);
            ProjectFaceRange(f2, u, out min2, out max2);
            return Math.Min(max1, max2) - Math.Max(min1, min2);
        }

        private static void ProjectFaceRange(Face2 face, double[] dir, out double min, out double max)
        {
            min = double.PositiveInfinity;
            max = double.NegativeInfinity;
            foreach (Edge e in ArrayOf(face.GetEdges()).OfType<Edge>())
            {
                foreach (Vertex v in new[] { e.GetStartVertex() as Vertex, e.GetEndVertex() as Vertex })
                {
                    if (v == null) continue;
                    double[] p = v.GetPoint() as double[];
                    if (p == null || p.Length < 3) continue;
                    double d = LayerMath.Dot(p, dir);
                    if (d < min) min = d;
                    if (d > max) max = d;
                }
            }
        }

        private sealed class RawSkinPair
        {
            internal Face2 Face0;
            internal Face2 Face1;
            internal double[] Normal0To1;
            internal double[] U0;
            internal double MinU;
            internal double MaxU;
            internal double Area;
        }

        private static List<LayerStrip> ExtractStripsFromBRep(
            Face2[] faces, Body2 body, double[] axis, double thickness, double defaultRadius,
            double low, double high, double protectedBound, double stationRef,
            MathTransform transform, double[] worldMat, double[] invMat)
        {
            // Collect all planar faces perpendicular to axis with area larger than thickness*length edge slivers.
            var candidates = new List<Tuple<Face2, double[], double[]>>();
            foreach (Face2 f in faces)
            {
                Surface s = f.GetSurface() as Surface;
                if (s == null || !s.IsPlane()) continue;
                double[] pp = s.PlaneParams as double[];
                if (pp == null || pp.Length < 6) continue;
                double[] n = LayerMath.Unit(new[] { pp[0], pp[1], pp[2] });
                if (Math.Abs(LayerMath.Dot(n, axis)) > 1e-4) continue;
                double[] u = LayerMath.Unit(LayerMath.Cross(n, axis));
                double minU, maxU;
                ProjectFaceRange(f, u, out minU, out maxU);
                // Exclude narrow longitudinal free-edge thickness faces (whose width == thickness and lack a parallel t-pair).
                if (maxU - minU <= thickness + 1e-5 && f.GetArea() <= thickness * (high - low) * 1.25)
                {
                    // Still allow narrow lips if they actually pair across thickness; check pairing below.
                }
                candidates.Add(Tuple.Create(f, n, new[] { pp[3], pp[4], pp[5] }));
            }

            var pairs = new List<RawSkinPair>();
            var used = new HashSet<Face2>();
            foreach (var c1 in candidates.OrderByDescending(c => c.Item1.GetArea()))
            {
                if (used.Contains(c1.Item1)) continue;
                Tuple<Face2, double[], double[]> bestMate = null;
                double bestOverlap = -1;
                double signedSep = 0;

                foreach (var c2 in candidates)
                {
                    if (Object.ReferenceEquals(c1.Item1, c2.Item1) || used.Contains(c2.Item1)) continue;
                    if (Math.Abs(LayerMath.Dot(c1.Item2, c2.Item2)) < 0.99999) continue;
                    double d = LayerMath.Dot(LayerMath.Sub(c2.Item3, c1.Item3), c1.Item2);
                    if (Math.Abs(Math.Abs(d) - thickness) > 5e-6) continue;
                    double ov = TransverseOverlap(c1.Item1, c2.Item1, axis, c1.Item2);
                    if (ov <= 1e-4) continue;

                    // Verify interior material exists between c1 and c2 (not air gap between two separate parallel flanges!).
                    double[] uTest = LayerMath.Unit(LayerMath.Cross(c1.Item2, axis));
                    double min1, max1, min2, max2;
                    ProjectFaceRange(c1.Item1, uTest, out min1, out max1);
                    ProjectFaceRange(c2.Item1, uTest, out min2, out max2);
                    double midU = 0.5 * (Math.Max(min1, min2) + Math.Min(max1, max2));
                    double station = stationRef;
                    double[] pTest = LayerMath.Add(
                        LayerMath.Add(
                            LayerMath.Mul(c1.Item2, LayerMath.Dot(c1.Item3, c1.Item2)),
                            LayerMath.Mul(uTest, midU)),
                        LayerMath.Mul(axis, station));
                    if (!FaceContainsPoint(c1.Item1, pTest, 5e-5)) continue;
                    double[] pTest2 = LayerMath.Add(pTest, LayerMath.Mul(c1.Item2, d));
                    if (!FaceContainsPoint(c2.Item1, pTest2, 5e-5)) continue;

                    if (ov > bestOverlap)
                    {
                        bestOverlap = ov;
                        bestMate = c2;
                        signedSep = d;
                    }
                }

                if (bestMate != null)
                {
                    used.Add(c1.Item1);
                    used.Add(bestMate.Item1);
                    double[] n01 = signedSep >= 0 ? c1.Item2 : LayerMath.Mul(c1.Item2, -1.0);
                    double[] u0 = LayerMath.Unit(LayerMath.Cross(axis, n01));
                    double minA, maxA, minB, maxB;
                    ProjectFaceRange(c1.Item1, u0, out minA, out maxA);
                    ProjectFaceRange(bestMate.Item1, u0, out minB, out maxB);
                    pairs.Add(new RawSkinPair
                    {
                        Face0 = c1.Item1,
                        Face1 = bestMate.Item1,
                        Normal0To1 = n01,
                        U0 = u0,
                        MinU = Math.Min(minA, minB),
                        MaxU = Math.Max(maxA, maxB),
                        Area = c1.Item1.GetArea() + bestMate.Item1.GetArea()
                    });
                }
            }

            Need(pairs.Count >= 1, "no paired sheet-metal flat layers found on B-rep");

            // Build adjacency graph between pairs via shared cylindrical bend faces.
            int nPairs = pairs.Count;
            var adj = Enumerable.Range(0, nPairs).Select(_ => new List<int>()).ToArray();
            foreach (Face2 f in faces)
            {
                Surface s = f.GetSurface() as Surface;
                if (s == null || !s.IsCylinder()) continue;
                double[] cp = s.CylinderParams as double[];
                if (cp == null || cp.Length < 7) continue;
                if (Math.Abs(LayerMath.Dot(LayerMath.Unit(new[] { cp[3], cp[4], cp[5] }), axis)) < 0.9999) continue;

                var neighborFaces = ArrayOf(f.GetEdges()).OfType<Edge>()
                    .SelectMany(e => ArrayOf(e.GetTwoAdjacentFaces2()).OfType<Face2>())
                    .Distinct()
                    .ToArray();
                var touchedPairs = new List<int>();
                for (int i = 0; i < nPairs; i++)
                {
                    if (neighborFaces.Any(nf => Object.ReferenceEquals(nf, pairs[i].Face0) || Object.ReferenceEquals(nf, pairs[i].Face1)))
                        touchedPairs.Add(i);
                }
                if (touchedPairs.Count == 2)
                {
                    int p = touchedPairs[0], q = touchedPairs[1];
                    if (!adj[p].Contains(q)) adj[p].Add(q);
                    if (!adj[q].Contains(p)) adj[q].Add(p);
                }
            }

            // Traverse linear open chain from degree-1 (or degree-0) start node.
            Need(adj.All(a => a.Count <= 2), "branched sheet-metal topology is not a single folded strip chain");
            int start = Enumerable.Range(0, nPairs).FirstOrDefault(i => adj[i].Count <= 1);
            var order = new List<int>();
            var visited = new HashSet<int>();
            int cur = start;
            while (cur >= 0 && !visited.Contains(cur))
            {
                visited.Add(cur);
                order.Add(cur);
                int next = adj[cur].FirstOrDefault(nb => !visited.Contains(nb));
                if (visited.Contains(next) || !adj[cur].Contains(next)) break;
                cur = next;
            }
            Need(order.Count == nPairs, "disconnected sheet-metal layers; expected one connected folded profile");

            // Orient Face0 consistently along the chain (if connected by a bend, Face0 and next.Face0 meet on the same side of the sheet!).
            for (int k = 1; k < order.Count; k++)
            {
                var prevP = pairs[order[k - 1]];
                var curP = pairs[order[k]];
                bool zeroTouchesZero = ShareCylinderFace(faces, axis, prevP.Face0, curP.Face0);
                bool zeroTouchesOne = ShareCylinderFace(faces, axis, prevP.Face0, curP.Face1);
                if (zeroTouchesOne && !zeroTouchesZero)
                {
                    var tmp = curP.Face0;
                    curP.Face0 = curP.Face1;
                    curP.Face1 = tmp;
                    curP.Normal0To1 = LayerMath.Mul(curP.Normal0To1, -1.0);
                    curP.U0 = LayerMath.Unit(LayerMath.Cross(axis, curP.Normal0To1));
                }
            }

            // Compute exact virtual profile endpoints A_k -> B_k on Face0 planes along the chain.
            var built = new List<LayerStrip>();
            for (int k = 0; k < order.Count; k++)
            {
                var p = pairs[order[k]];
                double[] p0Plane = PlanePointOn(p.Face0);
                double d0 = LayerMath.Dot(p0Plane, p.Normal0To1);

                double[] ptStart = null, ptEnd = null;
                if (k > 0)
                {
                    var prev = pairs[order[k - 1]];
                    ptStart = IntersectSkinPlanesAtStation(prev.Face0, prev.Normal0To1, p.Face0, p.Normal0To1, axis, stationRef);
                }
                if (k + 1 < order.Count)
                {
                    var next = pairs[order[k + 1]];
                    ptEnd = IntersectSkinPlanesAtStation(p.Face0, p.Normal0To1, next.Face0, next.Normal0To1, axis, stationRef);
                }

                double minU, maxU;
                ProjectFaceRange(p.Face0, p.U0, out minU, out maxU);
                double minU1, maxU1;
                ProjectFaceRange(p.Face1, p.U0, out minU1, out maxU1);
                double loU = Math.Min(minU, minU1), hiU = Math.Max(maxU, maxU1);

                if (ptStart == null && ptEnd == null)
                {
                    ptStart = BuildNativePlanePoint(p.Normal0To1, d0, p.U0, loU, axis, stationRef);
                    ptEnd = BuildNativePlanePoint(p.Normal0To1, d0, p.U0, hiU, axis, stationRef);
                }
                else if (ptStart == null)
                {
                    double uEnd = LayerMath.Dot(ptEnd, p.U0);
                    double uOther = Math.Abs(uEnd - loU) >= Math.Abs(uEnd - hiU) ? loU : hiU;
                    ptStart = BuildNativePlanePoint(p.Normal0To1, d0, p.U0, uOther, axis, stationRef);
                }
                else if (ptEnd == null)
                {
                    double uStart = LayerMath.Dot(ptStart, p.U0);
                    double uOther = Math.Abs(uStart - hiU) >= Math.Abs(uStart - loU) ? hiU : loU;
                    ptEnd = BuildNativePlanePoint(p.Normal0To1, d0, p.U0, uOther, axis, stationRef);
                }

                double[] uVec = LayerMath.Unit(LayerMath.Sub(ptEnd, ptStart));
                double[] mid = LayerMath.Mul(LayerMath.Add(ptStart, ptEnd), 0.5);
                double[] seed = null;
                foreach (double frac in new[] { 0.35, 0.50, 0.25 })
                {
                    double st = low + (high - low) * frac;
                    double[] cand = LayerMath.Add(mid, LayerMath.Mul(axis, st - LayerMath.Dot(mid, axis)));
                    if (FaceContainsPoint(p.Face0, cand, 5e-5)) { seed = cand; break; }
                }
                if (seed == null)
                {
                    // Use closest point on Face0 near mid
                    double[] cp = p.Face0.GetClosestPointOn(mid[0], mid[1], mid[2]) as double[];
                    Need(cp != null && cp.Length >= 3, "strip support seed unavailable on B-rep");
                    seed = new[] { cp[0], cp[1], cp[2] };
                }

                built.Add(BuildStripRecord(
                    k, ptStart, ptEnd, uVec, axis, p.Normal0To1, seed,
                    thickness, defaultRadius, low, high, protectedBound,
                    p.Face0, p.Face1, body, transform, worldMat, invMat));
            }

            return built;
        }

        private static bool ShareCylinderFace(Face2[] faces, double[] axis, Face2 skinA, Face2 skinB)
        {
            foreach (Face2 f in faces)
            {
                Surface s = f.GetSurface() as Surface;
                if (s == null || !s.IsCylinder()) continue;
                double[] cp = s.CylinderParams as double[];
                if (cp == null || cp.Length < 7) continue;
                if (Math.Abs(LayerMath.Dot(LayerMath.Unit(new[] { cp[3], cp[4], cp[5] }), axis)) < 0.9999) continue;
                var adj = ArrayOf(f.GetEdges()).OfType<Edge>()
                    .SelectMany(e => ArrayOf(e.GetTwoAdjacentFaces2()).OfType<Face2>())
                    .ToArray();
                if (adj.Any(x => Object.ReferenceEquals(x, skinA)) && adj.Any(x => Object.ReferenceEquals(x, skinB)))
                    return true;
            }
            return false;
        }

        private static double[] PlanePointOn(Face2 face)
        {
            double[] pp = ((Surface)face.GetSurface()).PlaneParams as double[];
            return new[] { pp[3], pp[4], pp[5] };
        }

        private static double[] BuildNativePlanePoint(double[] n, double dN, double[] u, double dU, double[] axis, double dA)
        {
            // Orthonormal basis (n, u, axis) where n . u = 0, n . axis = 0, u . axis = 0
            return LayerMath.Add(
                LayerMath.Add(LayerMath.Mul(n, dN), LayerMath.Mul(u, dU)),
                LayerMath.Mul(axis, dA));
        }

        private static double[] IntersectSkinPlanesAtStation(
            Face2 f1, double[] n1, Face2 f2, double[] n2, double[] axis, double station)
        {
            double d1 = LayerMath.Dot(PlanePointOn(f1), n1);
            double d2 = LayerMath.Dot(PlanePointOn(f2), n2);
            double[] u1 = LayerMath.Unit(LayerMath.Cross(axis, n1));
            double denom = LayerMath.Dot(u1, n2);
            if (Math.Abs(denom) < 1e-6)
            {
                // Parallel stepped strips (uncommon without intermediate bend): fall back to midpoint.
                return null;
            }
            double[] base1 = LayerMath.Add(LayerMath.Mul(n1, d1), LayerMath.Mul(axis, station));
            double s = (d2 - LayerMath.Dot(base1, n2)) / denom;
            return LayerMath.Add(base1, LayerMath.Mul(u1, s));
        }

        private static LayerStrip BuildStripRecord(
            int index, double[] a, double[] b, double[] u, double[] axis, double[] normal, double[] seed,
            double thickness, double radius, double low, double high, double protectedBound,
            Face2 outer, Face2 inner, Body2 body, MathTransform transform, double[] worldMat, double[] invMat)
        {
            double[] baseNative = LayerMath.Sub(a, LayerMath.Mul(axis, LayerMath.Dot(a, axis)));
            return new LayerStrip
            {
                Index = index,
                A = a,
                B = b,
                U = u,
                Axis = axis,
                Normal = normal,
                SupportSeedNative = seed,
                Thickness = thickness,
                DefaultRadius = radius,
                Length = LayerMath.Norm(LayerMath.Sub(b, a)),
                PhysicalMinV = 0.0,
                PhysicalMaxV = LayerMath.Norm(LayerMath.Sub(b, a)),
                Low = low,
                High = high,
                ProtectedAxialBound = protectedBound,
                Outer = outer,
                Inner = inner,
                SourceBody = body,
                Transform = transform,
                WorldMatrix = worldMat,
                InverseMatrix = invMat,
                WorldBase = TransformPoint(baseNative, worldMat),
                WorldU = TransformVector(u, worldMat),
                WorldAxis = TransformVector(axis, worldMat),
                WorldNormal = TransformVector(normal, worldMat),
                WorldPlanePoint = TransformPoint(a, worldMat)
            };
        }

        #endregion

        #region 3D Joint-Centroid Orientation & Two-Pass Layer Planner

        private static void ResolveJointEnds(
            ISldWorks sw, ModelDoc2 assembly,
            Component2 ca, Body2 bodyA, MathTransform ta, double[] rawAxisAWorld,
            Component2 cb, Body2 bodyB, MathTransform tb, double[] rawAxisBWorld,
            out double[] outAWorld, out double[] outBWorld, out double[] jointAnchorWorld)
        {
            var worldA = AfjJointSolver.World(new[] { bodyA }, ta)[0];
            var worldB = AfjJointSolver.World(new[] { bodyB }, tb)[0];

            int code;
            var overlapPieces = AfjTemporaryBoolean.Boolean(
                worldA, worldB, (int)swBodyOperationType_e.SWBODYINTERSECT, out code, "LAYER_JOINT_ANCHOR");

            if (overlapPieces.Count > 0 && AfjTemporaryBoolean.Total(overlapPieces) > 1e-13)
            {
                double totalVol = 0;
                double cx = 0, cy = 0, cz = 0;
                foreach (Body2 frag in overlapPieces)
                {
                    double[] mp = frag.GetMassProperties(1) as double[];
                    if (mp != null && mp.Length >= 4 && mp[3] > 0)
                    {
                        cx += mp[0] * mp[3];
                        cy += mp[1] * mp[3];
                        cz += mp[2] * mp[3];
                        totalVol += mp[3];
                    }
                }
                Need(totalVol > 1e-13, "joint overlap centroid unavailable");
                jointAnchorWorld = new[] { cx / totalVol, cy / totalVol, cz / totalVol };
            }
            else
            {
                object pA, pB;
                double dist = assembly.ClosestDistance(worldA, worldB, out pA, out pB);
                double[] qa = pA as double[], qb = pB as double[];
                Need(AfjTemporaryBoolean.Finite(dist) && dist < 0.05 && qa != null && qb != null && qa.Length >= 3 && qb.Length >= 3,
                    "selected Frames are too far apart to form a joint (gap=" + (dist * 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " mm)");
                jointAnchorWorld = LayerMath.Mul(LayerMath.Add(qa.Take(3).ToArray(), qb.Take(3).ToArray()), 0.5);
            }

            outAWorld = SelectEndTowardAnchor(sw, assembly, ca, cb, bodyA, worldA, ta, rawAxisAWorld, jointAnchorWorld, overlapPieces, "A");
            outBWorld = SelectEndTowardAnchor(sw, assembly, cb, ca, bodyB, worldB, tb, rawAxisBWorld, jointAnchorWorld, overlapPieces, "B");
        }

        private static double[] SelectEndTowardAnchor(
            ISldWorks sw, ModelDoc2 assembly, Component2 selfComp, Component2 peerComp,
            Body2 nativeBody, Body2 worldBody, MathTransform transform,
            double[] axisWorld, double[] anchorWorld, List<Body2> jointPieces, string label)
        {
            double[] e = LayerMath.Unit(axisWorld);
            double lo = -AfjJointSolver.Projection(worldBody, LayerMath.Mul(e, -1.0));
            double hi = AfjJointSolver.Projection(worldBody, e);
            double span = hi - lo;
            Need(span > 1e-4, "Frame " + label + " has insufficient longitudinal span");
            double sAnchor = LayerMath.Dot(anchorWorld, e);

            bool negWorked, posWorked;
            DetectWorkedEnds(nativeBody, transform, e, lo, hi, sAnchor, out negWorked, out posWorked);

            int negPeers, posPeers;
            double jointLo = sAnchor, jointHi = sAnchor;
            double[] back = LayerMath.Mul(e, -1.0);
            foreach (Body2 hit in jointPieces)
            {
                jointLo = Math.Min(jointLo, -AfjJointSolver.Projection(hit, back));
                jointHi = Math.Max(jointHi, AfjJointSolver.Projection(hit, e));
            }
            CountConnectedPeersPerSide(sw, assembly, selfComp, peerComp, worldBody, e, jointLo, jointHi, out negPeers, out posPeers);

            int sign = ChooseOutgoingDirectionSign(lo, hi, sAnchor, negWorked, posWorked, negPeers, posPeers, label);
            Trace.WriteLine("[AFJ-LAYER] END_SELECT frame=" + label +
                " lo=" + lo.ToString("0.####", CultureInfo.InvariantCulture) +
                " hi=" + hi.ToString("0.####", CultureInfo.InvariantCulture) +
                " anchor=" + sAnchor.ToString("0.####", CultureInfo.InvariantCulture) +
                " negWorked=" + negWorked + " posWorked=" + posWorked +
                " negPeers=" + negPeers + " posPeers=" + posPeers +
                " sign=" + sign);
            return sign >= 0 ? e : LayerMath.Mul(e, -1.0);
        }

        /// <summary>
        /// Pure deterministic end selector supporting second-end cuts (where End #1 already has AFJ/planar end cuts)
        /// and long raw-stock overhangs (>40-70% of bar length) while rejecting genuine mid-span T-joints.
        /// </summary>
        internal static int ChooseOutgoingDirectionSign(
            double lo, double hi, double sAnchor,
            bool negEndWorked, bool posEndWorked,
            int negPeers, int posPeers, string label)
        {
            double span = hi - lo;
            Need(span > 1e-4, "Frame " + label + " has insufficient longitudinal span");
            double mid = 0.5 * (lo + hi);
            double lenNeg = Math.Max(0.0, sAnchor - lo);
            double lenPos = Math.Max(0.0, hi - sAnchor);

            // 1. If one end already has a finished joint cut (e.g., End #1 was already cut by AFJ or Cut-Extrude)
            //    and the opposite end is raw stock, keep the finished end and cut the raw overhang!
            if (posEndWorked && !negEndWorked && lenPos > 1e-3)
                return -1;
            if (negEndWorked && !posEndWorked && lenNeg > 1e-3)
                return +1;
            if (negEndWorked && posEndWorked)
            {
                if (lenNeg <= 0.08 * span && lenPos > 0.20 * span) return -1;
                if (lenPos <= 0.08 * span && lenNeg > 0.20 * span) return +1;
                Need(false, "Frame " + label + " contacts near mid-span between two already-cut ends (T-joint)");
            }

            // 2. If neither end is worked yet, check Assembly structural connectivity:
            //    if one side connects to other Assembly components while the other side overhangs into free air,
            //    keep the connected structural span and trim the free stock overhang!
            if (posPeers > 0 && negPeers == 0 && lenPos > 0.015)
                return -1;
            if (negPeers > 0 && posPeers == 0 && lenNeg > 0.015)
                return +1;


            // 3. Fallback to end proximity when contacts do not distinguish the sides.
            Need(Math.Abs(sAnchor - mid) > 0.10 * span,
                "Frame " + label + " contacts near mid-span (T-joint), not at a member end");
            return sAnchor >= mid ? +1 : -1;
        }

        private static void DetectWorkedEnds(
            Body2 nativeBody, MathTransform transform, double[] axisWorld,
            double lo, double hi, double sAnchor,
            out bool negEndWorked, out bool posEndWorked)
        {
            negEndWorked = false;
            posEndWorked = false;
            if (nativeBody == null || transform == null) return;

            double[] worldMat = transform.ArrayData as double[];
            if (worldMat == null || worldMat.Length < 16) return;

            double span = hi - lo;
            double negBandMax = Math.Min(sAnchor - 0.015, lo + Math.Max(0.08, 0.25 * span));
            double posBandMin = Math.Max(sAnchor + 0.015, hi - Math.Max(0.08, 0.25 * span));

            foreach (Face2 f in ArrayOf(nativeBody.GetFaces()).OfType<Face2>())
            {
                Feature owner = null;
                try { owner = f.GetFeature() as Feature; } catch { }
                if (owner == null) continue;

                string featName = owner.Name ?? "";
                string type2 = owner.GetTypeName2() ?? "";
                bool isAfjCut = featName.StartsWith("AFJ_", StringComparison.OrdinalIgnoreCase);
                bool isPlanarEndCut = false;
                if (!isAfjCut && (type2 == "Cut" || (type2 == "ICE" && owner.GetTypeName() == "Cut")))
                {
                    Surface surf = f.GetSurface() as Surface;
                    isPlanarEndCut = surf != null && surf.IsPlane();
                }
                if (!isAfjCut && !isPlanarEndCut) continue;

                double[] fBox = f.GetBox() as double[];
                double[] sampleNative = null;
                if (fBox != null && fBox.Length >= 6)
                {
                    sampleNative = new[]
                    {
                        0.5 * (fBox[0] + fBox[3]),
                        0.5 * (fBox[1] + fBox[4]),
                        0.5 * (fBox[2] + fBox[5])
                    };
                }
                else
                {
                    Edge e0 = ArrayOf(f.GetEdges()).OfType<Edge>().FirstOrDefault();
                    Vertex v0 = e0 == null ? null : e0.GetStartVertex() as Vertex;
                    sampleNative = v0 == null ? null : v0.GetPoint() as double[];
                }
                if (sampleNative == null || sampleNative.Length < 3) continue;

                double sFace = LayerMath.Dot(TransformPoint(sampleNative, worldMat), axisWorld);
                if (isAfjCut)
                {
                    if (sFace < sAnchor - 0.02) negEndWorked = true;
                    else if (sFace > sAnchor + 0.02) posEndWorked = true;
                }
                else
                {
                    if (sFace <= negBandMax) negEndWorked = true;
                    else if (sFace >= posBandMin) posEndWorked = true;
                }
            }
        }

        private static void CountConnectedPeersPerSide(
            ISldWorks sw, ModelDoc2 assembly, Component2 selfComp, Component2 peerComp,
            Body2 worldBody, double[] axisWorld, double jointLo, double jointHi,
            out int negPeers, out int posPeers)
        {
            negPeers = 0;
            posPeers = 0;
            AssemblyDoc asm = assembly as AssemblyDoc;
            if (sw == null || asm == null || worldBody == null) return;

            double[] selfBox = worldBody.GetBodyBox() as double[];
            if (selfBox == null || selfBox.Length < 6) return;

            const double tol = 0.005; // 5 mm proximity envelope
            double guard = AfjManufacturingConventions.AssemblyFitGap + 1e-6;
            var opposite = LayerMath.Mul(axisWorld, -1.0);

            Array comps = asm.GetComponents(true) as Array;
            if (comps == null) return;

            foreach (Component2 c in comps.Cast<object>().OfType<Component2>())
            {
                try
                {
                    if (c.IsSuppressed() || c.IsHidden(false)) continue;
                    if (selfComp != null && sw.IsSame(c, selfComp) == (int)swObjectEquality.swObjectSame) continue;
                    if (peerComp != null && sw.IsSame(c, peerComp) == (int)swObjectEquality.swObjectSame) continue;
                    ModelDoc2 cDoc = c.GetModelDoc2() as ModelDoc2;
                    if (cDoc == null || cDoc.GetType() != (int)swDocumentTypes_e.swDocPART) continue;

                    double[] box = c.GetBox(false, false) as double[];
                    if (box == null || box.Length < 6) continue;
                    if (box[3] < selfBox[0] - tol || box[0] > selfBox[3] + tol ||
                        box[4] < selfBox[1] - tol || box[1] > selfBox[4] + tol ||
                        box[5] < selfBox[2] - tol || box[2] > selfBox[5] + tol)
                    {
                        continue;
                    }

                    // A box only rejects distant occurrences. A support must be a real
                    // contact lying entirely outside the selected pair's own corner.
                    var tr = c.GetTotalTransform(false);
                    if (tr == null) continue;
                    bool neg = false, pos = false;
                    foreach (Body2 body in ArrayOf(((PartDoc)cDoc).GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<Body2>())
                    {
                        var peer = AfjJointSolver.World(new[] { body }, tr)[0];
                        object p, q;
                        double gap = assembly.ClosestDistance(worldBody, peer, out p, out q);
                        if (AfjTemporaryBoolean.Finite(gap) && gap > guard) continue;
                        int code;
                        var hits = AfjTemporaryBoolean.Boolean(worldBody, peer, (int)swBodyOperationType_e.SWBODYINTERSECT, out code, "END_SUPPORT");
                        double near, far;
                        if (hits.Count != 0)
                        {
                            near = hits.Min(h => -AfjJointSolver.Projection(h, opposite));
                            far = hits.Max(h => AfjJointSolver.Projection(h, axisWorld));
                        }
                        else
                        {
                            if (!AfjTemporaryBoolean.Finite(gap) || gap < 0 || !(p is double[]) || !(q is double[])) continue;
                            near = -AfjJointSolver.Projection(peer, opposite);
                            far = AfjJointSolver.Projection(peer, axisWorld);
                        }
                        int side = far < jointLo - guard ? -1 : near > jointHi + guard ? 1 : 0;
                        neg |= side < 0;
                        pos |= side > 0;
                        Trace.WriteLine("[AFJ-LAYER] END_SUPPORT side=" + side +
                            " contact_mm=" + (near * 1000).ToString("F3", CultureInfo.InvariantCulture) + ".." +
                            (far * 1000).ToString("F3", CultureInfo.InvariantCulture) +
                            " joint_mm=" + (jointLo * 1000).ToString("F3", CultureInfo.InvariantCulture) + ".." +
                            (jointHi * 1000).ToString("F3", CultureInfo.InvariantCulture));
                    }
                    if (neg) negPeers++;
                    if (pos) posPeers++;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("[AFJ-LAYER] END_SUPPORT_UNRESOLVED " + ex.Message);
                    // An unrelated, unmeasurable body provides no directional evidence.
                }
            }
        }

        private static bool BendIsOuterOnZeroSkin(LayerStrip strip, LayerBend bend)
        {
            if (bend == null) return true;
            double d = Math.Abs(LayerMath.Dot(LayerMath.Sub(bend.CenterNative, strip.A), strip.Normal));
            return Math.Abs(d - bend.OuterRadius) <= Math.Abs(d - bend.InnerRadius);
        }

        /// <summary>
        /// Chooses whether a slice on [vLow, vHigh] of strip should be sketched on Inner skin (true) vs Outer skin (false)
        /// so adjacent bends always receive outer-arc radial coverage without intruding into neighboring flat walls.
        /// Uses exact bend tangency bounds [FlatMinV, FlatMaxV] (valid for any cross-section bend angle and thickness).
        /// If a strip has TWO bends on OPPOSITE sides (e.g., Z-section web) and [vLow, vHigh] enters both bend zones,
        /// splits at the geometric center of the flat face with a small lossless overlap so the two NormalCut features
        /// never meet on an exact zero-thickness coplanar vertical wall.
        /// </summary>
        internal static IEnumerable<LayerSliceSpec> EmitSkinAwareSlices(
            LayerStrip strip, string frameLabel, string roleTag, bool isMiter,
            double vLow, double vHigh, double intercept, double slope)
        {
            const double bendTouchEps = 1e-5;
            double flatMin = strip.FlatWidth > 1e-5 ? strip.FlatMinV : Math.Max(0.0, strip.PhysicalMinV);
            double flatMax = strip.FlatWidth > 1e-5 ? strip.FlatMaxV : Math.Min(strip.Length, strip.PhysicalMaxV);

            bool touchesLowBend = strip.BendToPrevious != null && vLow < flatMin - bendTouchEps;
            bool touchesHighBend = strip.BendToNext != null && vHigh > flatMax + bendTouchEps;

            bool lowUsesInner = touchesLowBend && !BendIsOuterOnZeroSkin(strip, strip.BendToPrevious);
            bool highUsesInner = touchesHighBend && !BendIsOuterOnZeroSkin(strip, strip.BendToNext);

            if (touchesLowBend && touchesHighBend && lowUsesInner != highUsesInner && (vHigh - vLow) > 2e-4)
            {
                double flatLo = Math.Max(vLow, flatMin);
                double flatHi = Math.Min(vHigh, flatMax);
                double vMid;
                double seamOverlap = 0.0;
                bool splitUsesFlatMidpoint = flatHi - flatLo > 4e-4;
                if (splitUsesFlatMidpoint)
                {
                    vMid = 0.5 * (flatLo + flatHi);
                    // Lossless overlap strictly inside the flat face: both slices share the exact same
                    // straight/sloped cut line x(v) across the flat region, so extending _LOW by up to
                    // 0.5 mm eliminates any zero-thickness coplanar wall at vMid without touching BendToNext.
                    seamOverlap = Math.Min(0.0005, 0.25 * (flatHi - flatLo));
                }
                else
                {
                    vMid = 0.5 * (vLow + vHigh);
                }

                if (vMid > vLow + 1e-4 && vMid < vHigh - 1e-4)
                {
                    double lowEnd = Math.Min(vHigh - 1e-4, vMid + seamOverlap);
                    foreach (var s1 in EmitSingleSlice(strip, frameLabel, roleTag + "_LOW", isMiter, vLow, lowEnd, intercept, slope, lowUsesInner))
                    {
                        s1.HighAtFlatMidpoint = splitUsesFlatMidpoint;
                        yield return s1;
                    }
                    foreach (var s2 in EmitSingleSlice(strip, frameLabel, roleTag + "_HIGH", isMiter, vMid, vHigh, intercept, slope, highUsesInner))
                    {
                        s2.LowAtFlatMidpoint = splitUsesFlatMidpoint;
                        yield return s2;
                    }
                    yield break;
                }
            }

            bool useInner = touchesLowBend ? lowUsesInner : (touchesHighBend ? highUsesInner : false);
            foreach (var s in EmitSingleSlice(strip, frameLabel, roleTag, isMiter, vLow, vHigh, intercept, slope, useInner))
                yield return s;
        }

        private static bool HasValidPolygonEdges(double[][] poly, double minEdgeMetres = 1e-6)
        {
            if (poly == null || poly.Length < 3) return false;
            for (int i = 0; i < poly.Length; i++)
            {
                double[] p = poly[i];
                double[] q = poly[(i + 1) % poly.Length];
                if (p == null || q == null || p.Length != 3 || q.Length != 3) return false;
                if (!p.All(LayerMath.Finite) || !q.All(LayerMath.Finite)) return false;
                if (LayerMath.Norm(LayerMath.Sub(q, p)) < minEdgeMetres) return false;
            }
            return true;
        }

        private static double ComputeSafeCapX(LayerStrip strip, double x0, double x1)
        {
            double capMargin = Math.Max(0.020, strip.Thickness + strip.DefaultRadius);
            double capX = Math.Max(strip.High + capMargin, Math.Max(x0, x1) + 0.005);
            // Guarantee gCap from Part Origin (x = 0) to CapX is never degenerate even if Origin lies near strip.High.
            if (Math.Abs(capX) < 0.010)
                capX += 0.020;
            return capX;
        }

        private static IEnumerable<LayerSliceSpec> EmitSingleSlice(
            LayerStrip strip, string frameLabel, string roleTag, bool isMiter,
            double vLow, double vHigh, double intercept, double slope, bool useInner)
        {
            if (vHigh - vLow <= 1e-5) yield break;
            double x0 = intercept + slope * vLow;
            double x1 = intercept + slope * vHigh;
            // Skip if the entire cut line is already beyond the strip's raw stock high extreme.
            if (Math.Min(x0, x1) >= strip.High - 1e-6) yield break;
            Need(Math.Min(x0, x1) > strip.ProtectedAxialBound,
                "planned cut on Frame " + frameLabel + " strip " + strip.Index + " crosses protected member body bound");

            double capX = ComputeSafeCapX(strip, x0, x1);
            double normalOffset = useInner ? strip.Thickness : 0.0;
            double[] dirNative = useInner ? LayerMath.Mul(strip.Normal, -1.0) : strip.Normal;
            double[] supportPt = LayerMath.Add(strip.SupportSeedNative, LayerMath.Mul(strip.Normal, normalOffset));

            double[][] poly = new[]
            {
                StripNativePoint(strip, capX, vLow, normalOffset),
                StripNativePoint(strip, x0,   vLow, normalOffset),
                StripNativePoint(strip, x1,   vHigh, normalOffset),
                StripNativePoint(strip, capX, vHigh, normalOffset)
            };
            if (!HasValidPolygonEdges(poly, 1e-6)) yield break;

            yield return new LayerSliceSpec
            {
                EvidenceId = "LAYER_SLICE:" + frameLabel + ":S" + strip.Index + ":" + roleTag,
                FrameLabel = frameLabel,
                StripIndex = strip.Index,
                IsMiter = isMiter,
                UseInnerSkin = useInner,
                LowV = vLow,
                HighV = vHigh,
                Intercept = intercept,
                Slope = slope,
                CapX = capX,
                SupportPointNative = supportPt,
                CutDirectionNative = dirNative,
                PolygonNative = poly
            };
        }

        private static double[] StripNativePoint(LayerStrip strip, double x, double v, double normalOffset)
        {
            double[] baseZero = LayerMath.Sub(strip.A, LayerMath.Mul(strip.Axis, LayerMath.Dot(strip.A, strip.Axis)));
            return LayerMath.Add(
                LayerMath.Add(baseZero, LayerMath.Mul(strip.Axis, x)),
                LayerMath.Add(LayerMath.Mul(strip.U, v), LayerMath.Mul(strip.Normal, normalOffset)));
        }

        private sealed class CoplanarMiterPair
        {
            internal LayerStrip WinnerStrip;
            internal LayerStrip LoserStrip;
            internal double InterceptW, SlopeW;
            internal double InterceptL, SlopeL;
            internal bool ProjectedSeam;
            internal bool HasButtClosureW, FarAtHighW;
            internal double SplitVW, ButtInterceptW, ButtSlopeW;
            internal bool HasButtClosureL, FarAtHighL;
            internal double SplitVL, ButtInterceptL, ButtSlopeL;
            internal double XWinnerAtPhysicalMin, XWinnerAtPhysicalMax;
            internal double[] NearWorld, FarWorld;
        }

        // A pair of matching pitched folds can share a seam even though the two
        // sheet normals differ. Compare both end elevations in the frame plane.
        // Intersect their projected longitudinal boundaries, then account for
        // both Normal Cut skins when offsetting the non-covering sheet.
        private static bool TryPitchedSeam(LayerStrip w, LayerStrip l, double gap, out CoplanarMiterPair pair)
        {
            pair = null;
            var n = LayerMath.Unit(LayerMath.Cross(w.WorldAxis, l.WorldAxis));
            double nw = LayerMath.Dot(n, w.WorldNormal), nl = LayerMath.Dot(n, l.WorldNormal);
            // Require a shallow pair of matching shelves. A wall with a different
            // rise, or a shelf of unequal width, remains on the existing path.
            if (Math.Abs(nw) < 0.9 || Math.Abs(nl) < 0.9 ||
                Math.Abs(w.PhysicalWidth - l.PhysicalWidth) > gap) return false;
            var uw = LayerMath.Sub(w.WorldU, LayerMath.Mul(n, LayerMath.Dot(w.WorldU, n)));
            var ul = LayerMath.Sub(l.WorldU, LayerMath.Mul(n, LayerMath.Dot(l.WorldU, n)));
            bool highW = LayerMath.Dot(uw, l.WorldAxis) > 0;
            bool highL = LayerMath.Dot(ul, w.WorldAxis) > 0;
            foreach (bool far in new[] { false, true })
            {
                var pw = StripWorldPoint(w, 0, far == highW ? w.PhysicalMaxV : w.PhysicalMinV, w.Thickness * .5);
                var pl = StripWorldPoint(l, 0, far == highL ? l.PhysicalMaxV : l.PhysicalMinV, l.Thickness * .5);
                if (Math.Abs(LayerMath.Dot(n, LayerMath.Sub(pw, pl))) > gap) return false;
            }
            var bw = StripWorldPoint(w, 0, w.PhysicalMinV, 0);
            var bl = StripWorldPoint(l, 0, l.PhysicalMinV, 0);
            double aw, sw, al, sl;
            double[] near, farPoint;
            if (!LayerMath.SolveCoplanarMiter(bw,w.WorldAxis,uw,w.PhysicalWidth,
                bl,l.WorldAxis,ul,l.PhysicalWidth,n,gap,out aw,out sw,out al,out sl,out near,out farPoint)) return false;
            var m = LayerMath.Unit(LayerMath.Cross(LayerMath.Sub(farPoint, near), n));
            if (LayerMath.Dot(m,l.WorldAxis)<0) m = LayerMath.Mul(m,-1);
            double extra = Math.Max(0, LayerMath.Dot(m,l.WorldNormal)*l.Thickness)
                         - Math.Min(0, LayerMath.Dot(m,w.WorldNormal)*w.Thickness);
            al -= extra / LayerMath.Dot(m,l.WorldAxis);
            double ew = aw + sw * w.PhysicalWidth, el = al + sl * l.PhysicalWidth;
            if (Math.Min(aw,ew)<=w.ProtectedAxialBound || Math.Min(al,el)<=l.ProtectedAxialBound ||
                Math.Max(aw,ew)>w.High+gap || Math.Max(al,el)>l.High+gap) return false;
            pair=new CoplanarMiterPair {
                ProjectedSeam=true, WinnerStrip=w, LoserStrip=l, InterceptW=aw-sw*w.PhysicalMinV, SlopeW=sw,
                InterceptL=al-sl*l.PhysicalMinV, SlopeL=sl, FarAtHighW=highW, FarAtHighL=highL,
                XWinnerAtPhysicalMin=aw, XWinnerAtPhysicalMax=ew, NearWorld=near, FarWorld=farPoint
            };
            Trace.WriteLine("[AFJ-LAYER] PITCHED_SEAM W="+w.Index+" L="+l.Index+" extra_mm="+extra*1000);
            return true;
        }

        private static bool IsMatchingReturn(LayerStrip w, LayerStrip l, List<CoplanarMiterPair> pairs, double gap)
        {
            var parentW = w.Previous == null ? w.Next.Next : w.Previous.Previous;
            var parentL = l.Previous == null ? l.Next.Next : l.Previous.Previous;
            if (!pairs.Any(p => p.WinnerStrip == parentW && p.LoserStrip == parentL) ||
                Math.Abs(w.PhysicalWidth - l.PhysicalWidth) > gap ||
                Math.Abs(LayerMath.Dot(w.WorldNormal,l.WorldNormal)) < 0.99995) return false;
            var dw = w.Previous == null ? LayerMath.Mul(w.WorldU,-1) : w.WorldU;
            var dl = l.Previous == null ? LayerMath.Mul(l.WorldU,-1) : l.WorldU;
            // A continuation turns back vertically, then resumes the same inward
            // direction. Ordinary return lips doubling back still finish square.
            return LayerMath.Dot(dw,l.WorldAxis) < -1e-5 && LayerMath.Dot(dl,w.WorldAxis) < -1e-5 &&
                LayerMath.Dot(dw,parentW.WorldU)*(w.Previous==null?-1:1) > 0.99995 &&
                LayerMath.Dot(dl,parentL.WorldU)*(l.Previous==null?-1:1) > 0.99995;
        }

        // At a three-member corner an upright can occupy the entire end of
        // both narrow shelves. Keep their outer webs on the normal miter path.
        private static bool TrySupportStops(ISldWorks app, Body2 post, Face2[] faces,
            LayerStrip shelf, double miterLow, double miterHigh, double gap,
            out Dictionary<int,double> stops)
        {
            stops = new Dictionary<int,double>();
            var lip = shelf.Previous != null && shelf.Previous.IsTerminalOneBend ? shelf.Previous : shelf.Next;
            if (lip == null || !lip.IsTerminalOneBend || shelf.FlatWidth < 2*shelf.Thickness) return false;
            foreach (var s in new[]{shelf,lip})
            {
                var raw = CollectLoserStripObstacles(app,s,post,faces,gap);
                Trace.WriteLine("[AFJ-LAYER] SUPPORT_CONTACT S"+s.Index+" "+String.Join(",",raw.Select(DescribeInterval)));
                var flat = raw.Where(i=>i.SourceTag=="WINNER_PLANE" && Math.Abs(i.Slope)<1e-7 &&
                    i.Low <= s.FlatMinV+gap && i.High >= s.FlatMaxV-gap)
                    .OrderBy(i=>i.Intercept).FirstOrDefault();
                if (flat==null || flat.Intercept<=s.ProtectedAxialBound ||
                    flat.Intercept>=Math.Min(miterLow,miterHigh)-gap) return false;
                stops.Add(s.Index,flat.Intercept);
            }
            return stops[lip.Index] < stops[shelf.Index] - gap;
        }

        private sealed class CornerSeat
        {
            internal Component2 Component;
            internal Body2 World;
            internal Dictionary<int,double> Cover, Recess;
        }

        private static CornerSeat FindCornerSeat(ISldWorks app, ModelDoc2 assembly,
            Component2 a, Component2 b, List<CoplanarMiterPair> pairs, double gap)
        {
            if (pairs.Count < 2) return null;
            CornerSeat seat=null;
            foreach(var pair in pairs.Where(p=> !p.ProjectedSeam && !p.HasButtClosureW && !p.HasButtClosureL &&
                p.WinnerStrip.IsInternalTwoBend && p.LoserStrip.IsInternalTwoBend &&
                (p.WinnerStrip.Previous.IsTerminalOneBend || p.WinnerStrip.Next.IsTerminalOneBend) &&
                (p.LoserStrip.Previous.IsTerminalOneBend || p.LoserStrip.Next.IsTerminalOneBend)))
            {
                var s=pair.WinnerStrip;
                var other=pair.LoserStrip;
                var n=LayerMath.Unit(LayerMath.Cross(s.WorldAxis,other.WorldAxis));
                double[] center=LayerMath.Mul(LayerMath.Add(pair.NearWorld,pair.FarWorld),.5);
                foreach(var c in ArrayOf(((AssemblyDoc)assembly).GetComponents(true)).OfType<Component2>())
                {
                    if(c.IsSuppressed() || c.IsHidden(false) ||
                        app.IsSame(a,c)==(int)swObjectEquality.swObjectSame ||
                        app.IsSame(b,c)==(int)swObjectEquality.swObjectSame) continue;
                    var part=c.GetModelDoc2() as PartDoc;
                    if(part==null) continue;
                    var box=c.GetBox(false,false) as double[];
                    double reach=Math.Max(s.PhysicalWidth,other.PhysicalWidth);
                    if(box==null || box.Length<6 || Enumerable.Range(0,3).Any(i=>
                        box[i]>center[i]+reach || box[i+3]<center[i]-reach)) continue;
                    var bodies=ArrayOf(part.GetBodies2((int)swBodyType_e.swSolidBody,false)).OfType<Body2>().ToArray();
                    if(bodies.Length!=1) continue;
                    var pose=c.GetTotalTransform(false);
                    if(pose==null) continue;
                    var body=(Body2)bodies[0].Copy();
                    if(body==null || !body.IsTemporaryBody() || !body.ApplyTransform(pose)) continue;
                    double lo=-AfjJointSolver.Projection(body,LayerMath.Mul(n,-1));
                    double hi=AfjJointSolver.Projection(body,n);
                    double level=LayerMath.Dot(center,n);
                    if(hi-lo<=Math.Max(AfjJointSolver.Length(body,s.WorldAxis),AfjJointSolver.Length(body,other.WorldAxis)) ||
                        Math.Min(Math.Abs(hi-level),Math.Abs(lo-level))>Math.Max(s.Thickness,other.Thickness)+gap)
                        continue;
                    var faces=ArrayOf(body.GetFaces()).OfType<Face2>().ToArray();
                    Dictionary<int,double> w,l;
                    if(!TrySupportStops(app,body,faces,s,pair.XWinnerAtPhysicalMin,pair.XWinnerAtPhysicalMax,gap,out w) ||
                        !TrySupportStops(app,body,faces,other,pair.InterceptL+pair.SlopeL*other.PhysicalMinV,
                            pair.InterceptL+pair.SlopeL*other.PhysicalMaxV,gap,out l)) continue;
                    Need(seat==null,"ambiguous corner supports");
                    seat=new CornerSeat { Component=c,World=body,Cover=w,Recess=l };
                }
            }
            return seat;
        }

        private static void ReplaceWithSeatCuts(LayerStrip[] strips, List<LayerSliceSpec> cuts,
            Dictionary<int,double> stops, Component2 component, string label)
        {
            cuts.RemoveAll(s=>stops.ContainsKey(s.StripIndex));
            foreach(var entry in stops)
            {
                var strip=strips[entry.Key];
                foreach(var slice in EmitSkinAwareSlices(strip,label,"SUPPORT_END",false,
                    strip.PhysicalMinV,strip.PhysicalMaxV,entry.Value,0))
                {
                    slice.CornerSupport=component;
                    cuts.Add(slice);
                }
            }
            Trace.WriteLine("[AFJ-LAYER] SUPPORT_END "+label+" stops="+stops.Count);
        }

        private static List<CoplanarMiterPair> FindInternalCoplanarMiterPairs(
            LayerStrip[] winnerStrips, LayerStrip[] loserStrips, double fitGap)
        {
            var pairs = new List<CoplanarMiterPair>();
            var usedL = new HashSet<int>();

            // Pair internal sheets first. A terminal return may continue a seam only
            // across the same pair of matching webs and toward the retained material.
            foreach (var w in winnerStrips.OrderBy(s => s.IsTerminalOneBend))
            {
                if (!w.IsInternalTwoBend && !w.IsTerminalOneBend) continue;

                foreach (var l in loserStrips)
                {
                    if (usedL.Contains(l.Index)) continue;
                    if (w.IsTerminalOneBend)
                    {
                        if (!l.IsTerminalOneBend || !IsMatchingReturn(w, l, pairs, fitGap)) continue;
                    }
                    else if (!l.IsInternalTwoBend) continue;
                    double align = Math.Abs(LayerMath.Dot(w.WorldNormal, l.WorldNormal));
                    if (align < 0.99995)
                    {
                        CoplanarMiterPair pitched;
                        if (!TryPitchedSeam(w, l, fitGap, out pitched)) continue;
                        usedL.Add(l.Index);
                        pairs.Add(pitched);
                        break;
                    }

                    // Verify [0, t] thickness bands actually overlap in world normal coordinate!
                    double w0 = LayerMath.Dot(w.WorldPlanePoint, w.WorldNormal);
                    double w1 = w0 + w.Thickness;
                    double l0 = LayerMath.Dot(l.WorldPlanePoint, w.WorldNormal);
                    double l1 = l0 + l.Thickness * LayerMath.Dot(l.WorldNormal, w.WorldNormal);
                    double bandOverlap = Math.Min(Math.Max(w0, w1), Math.Max(l0, l1)) -
                                         Math.Max(Math.Min(w0, w1), Math.Min(l0, l1));
                    if (bandOverlap <= 1e-5) continue;

                    // Use physical outer bounds [PhysicalMinV, PhysicalMaxV] so inner vs outer mold-line sketches produce identical true miter seams!
                    double[] baseWPhys = LayerMath.Add(w.WorldBase, LayerMath.Mul(w.WorldU, w.PhysicalMinV));
                    double[] baseLPhys = LayerMath.Add(l.WorldBase, LayerMath.Mul(l.WorldU, l.PhysicalMinV));
                    // When unequal widths meet, the narrower frame's inner flange is cut off at the wider frame's inner wall,
                    // removing its t+R bend sector so its surviving flat edge sits at narrowNearInset = t + R from its outer corner.
                    double narrowNearInset = 0.0;
                    if (l.PhysicalWidth > w.PhysicalWidth + 1e-4)
                        narrowNearInset = ResolveNarrowNearInsetForUnequalMiter(winnerStrips, w, l, fitGap);
                    else if (w.PhysicalWidth > l.PhysicalWidth + 1e-4)
                        narrowNearInset = l.Thickness + l.DefaultRadius;
                    LayerMath.UnequalMiterSolution sol;
                    if (!LayerMath.SolveCoplanarMiterUnequalAware(
                        baseWPhys, w.WorldAxis, w.WorldU, w.PhysicalWidth,
                        baseLPhys, l.WorldAxis, l.WorldU, l.PhysicalWidth,
                        w.WorldNormal, fitGap, out sol, narrowNearInset))
                        continue;

                    double aW = sol.InterceptW - sol.SlopeW * w.PhysicalMinV;
                    double bW = sol.SlopeW;
                    double aL = sol.InterceptL - sol.SlopeL * l.PhysicalMinV;
                    double bL = sol.SlopeL;

                    double splitVW = sol.HasButtClosureW ? (w.PhysicalMinV + sol.SplitVW) : 0.0;
                    double buttAW = sol.HasButtClosureW ? (sol.ButtInterceptW - sol.ButtSlopeW * w.PhysicalMinV) : 0.0;
                    double buttBW = sol.ButtSlopeW;

                    double splitVL = sol.HasButtClosureL ? (l.PhysicalMinV + sol.SplitVL) : 0.0;
                    double buttAL = sol.HasButtClosureL ? (sol.ButtInterceptL - sol.ButtSlopeL * l.PhysicalMinV) : 0.0;
                    double buttBL = sol.ButtSlopeL;

                    double xWMin = sol.HasButtClosureW && sol.FarAtHighW
                        ? (buttAW + buttBW * w.PhysicalMinV)
                        : (aW + bW * w.PhysicalMinV);
                    double xWMax = sol.HasButtClosureW && !sol.FarAtHighW
                        ? (buttAW + buttBW * w.PhysicalMaxV)
                        : (aW + bW * w.PhysicalMaxV);
                    double xWMinCut = sol.HasButtClosureW
                        ? Math.Min(Math.Min(xWMin, xWMax), aW + bW * splitVW)
                        : Math.Min(xWMin, xWMax);

                    double xLMin = sol.HasButtClosureL && sol.FarAtHighL
                        ? (buttAL + buttBL * l.PhysicalMinV)
                        : (aL + bL * l.PhysicalMinV);
                    double xLMax = sol.HasButtClosureL && !sol.FarAtHighL
                        ? (buttAL + buttBL * l.PhysicalMaxV)
                        : (aL + bL * l.PhysicalMaxV);
                    double xLMinCut = sol.HasButtClosureL
                        ? Math.Min(Math.Min(xLMin, xLMax), aL + bL * splitVL)
                        : Math.Min(xLMin, xLMax);

                    // Verify miter (+ optional unequal-width butt closure) stays inside the joint end half of both strips.
                    if (xWMinCut <= w.ProtectedAxialBound || xLMinCut <= l.ProtectedAxialBound)
                        continue;

                    if (sol.HasButtClosureW || sol.HasButtClosureL)
                    {
                        Trace.WriteLine("[AFJ-LAYER] UNEQUAL_WIDTH_MITER_CLOSED winner_strip=" + w.Index +
                            " winner_w_mm=" + (w.PhysicalWidth * 1000.0).ToString("F2", CultureInfo.InvariantCulture) +
                            " loser_strip=" + l.Index +
                            " loser_w_mm=" + (l.PhysicalWidth * 1000.0).ToString("F2", CultureInfo.InvariantCulture) +
                            " close_winner=" + sol.HasButtClosureW + " splitW_mm=" + (splitVW * 1000.0).ToString("F3", CultureInfo.InvariantCulture) +
                            " close_loser=" + sol.HasButtClosureL + " splitL_mm=" + (splitVL * 1000.0).ToString("F3", CultureInfo.InvariantCulture));
                    }

                    usedL.Add(l.Index);
                    pairs.Add(new CoplanarMiterPair
                    {
                        WinnerStrip = w,
                        LoserStrip = l,
                        InterceptW = aW,
                        SlopeW = bW,
                        InterceptL = aL,
                        SlopeL = bL,
                        HasButtClosureW = sol.HasButtClosureW,
                        FarAtHighW = sol.FarAtHighW,
                        SplitVW = splitVW,
                        ButtInterceptW = buttAW,
                        ButtSlopeW = buttBW,
                        HasButtClosureL = sol.HasButtClosureL,
                        FarAtHighL = sol.FarAtHighL,
                        SplitVL = splitVL,
                        ButtInterceptL = buttAL,
                        ButtSlopeL = buttBL,
                        XWinnerAtPhysicalMin = xWMin,
                        XWinnerAtPhysicalMax = xWMax,
                        NearWorld = sol.NearWorld,
                        FarWorld = sol.FarWorld
                    });
                    break;
                }
            }
            return pairs;
        }

        private static Dictionary<int, double> ComputeMiterBranchCaps(
            LayerStrip[] winnerStrips, List<CoplanarMiterPair> miterPairs, HashSet<int> miterWinnerIndices)
        {
            var caps = new Dictionary<int, double>();
            foreach (var mp in miterPairs)
            {
                var wM = mp.WinnerStrip;
                // Propagate low-end miter endpoint (v = PhysicalMinV) backward along connected Previous chain:
                for (int i = wM.Index - 1; i >= 0; i--)
                {
                    if (winnerStrips[i].Next == null || miterWinnerIndices.Contains(i)) break;
                    double prev;
                    caps[i] = caps.TryGetValue(i, out prev) ? Math.Min(prev, mp.XWinnerAtPhysicalMin) : mp.XWinnerAtPhysicalMin;
                }
                // Propagate high-end miter endpoint (v = PhysicalMaxV) forward along connected Next chain:
                for (int i = wM.Index + 1; i < winnerStrips.Length; i++)
                {
                    if (winnerStrips[i].Previous == null || miterWinnerIndices.Contains(i)) break;
                    double prev;
                    caps[i] = caps.TryGetValue(i, out prev) ? Math.Min(prev, mp.XWinnerAtPhysicalMax) : mp.XWinnerAtPhysicalMax;
                }
            }
            return caps;
        }

        private sealed class SecondStepButt
        {
            internal CoplanarMiterPair ShelfPair;
            internal LayerStrip ReturnWall, EndWall, OpposingEndWall;
            internal LayerInterval ReturnCut, EndCut;
            internal double SplitV, ReturnWallStation, EndWallStation;
        }

        private static SecondStepButt FindSecondStepButt(List<CoplanarMiterPair> pairs, double fitGap)
        {
            if (pairs.Count != 2)
                return null;
            if (pairs.Any(pair => pair.HasButtClosureW || pair.HasButtClosureL ||
                Math.Abs(pair.WinnerStrip.PhysicalWidth - pair.LoserStrip.PhysicalWidth) > fitGap))
                return null;

            var primary = pairs.OrderByDescending(pair => pair.WinnerStrip.PhysicalWidth).First();
            var secondary = pairs.Single(pair => pair != primary);
            var shelf = secondary.WinnerStrip;
            var opposingShelf = secondary.LoserStrip;
            if (primary.WinnerStrip.PhysicalWidth <= shelf.PhysicalWidth + 2 * shelf.Thickness ||
                primary.LoserStrip.PhysicalWidth <= opposingShelf.PhysicalWidth + 2 * opposingShelf.Thickness ||
                Math.Abs(LayerMath.Dot(primary.WinnerStrip.WorldNormal, shelf.WorldNormal)) < 0.99995 ||
                Math.Abs(LayerMath.Dot(LayerMath.Sub(primary.WinnerStrip.WorldPlanePoint, shelf.WorldPlanePoint),
                    shelf.WorldNormal)) <= shelf.Thickness + fitGap)
                return null;

            bool nearAtLow = shelf.Previous?.Previous == primary.WinnerStrip;
            var nearWinner = nearAtLow ? shelf.Previous : shelf.Next;
            var farWinner = nearAtLow ? shelf.Next : shelf.Previous;
            if (nearWinner == null || farWinner == null ||
                (!nearAtLow && nearWinner.Next != primary.WinnerStrip) ||
                Math.Abs(LayerMath.Dot(nearWinner.WorldNormal, shelf.WorldU)) < 0.99995 ||
                Math.Abs(LayerMath.Dot(farWinner.WorldNormal, shelf.WorldU)) < 0.99995)
                return null;

            bool opposingNearAtLow = opposingShelf.Previous?.Previous == primary.LoserStrip;
            var nearOpposing = opposingNearAtLow ? opposingShelf.Previous : opposingShelf.Next;
            var farOpposing = opposingNearAtLow ? opposingShelf.Next : opposingShelf.Previous;
            if (nearOpposing == null || farOpposing == null ||
                (!opposingNearAtLow && nearOpposing.Next != primary.LoserStrip) ||
                Math.Abs(LayerMath.Dot(nearOpposing.WorldNormal, opposingShelf.WorldU)) < 0.99995 ||
                Math.Abs(LayerMath.Dot(farOpposing.WorldNormal, opposingShelf.WorldU)) < 0.99995)
                return null;

            double firstSkin = LayerMath.Dot(LayerMath.Sub(nearWinner.WorldPlanePoint, shelf.WorldBase), shelf.WorldU);
            double secondSkin = firstSkin + nearWinner.Thickness * LayerMath.Dot(nearWinner.WorldNormal, shelf.WorldU);
            double wallV = nearAtLow ? Math.Max(firstSkin, secondSkin) : Math.Min(firstSkin, secondSkin);
            double splitV = nearAtLow ? wallV + fitGap : wallV - fitGap;
            if (splitV <= shelf.PhysicalMinV + Eps || splitV >= shelf.PhysicalMaxV - Eps)
                return null;

            var returnCut = ProjectOuterWallToShelf(shelf, nearOpposing,
                nearAtLow ? shelf.PhysicalMinV : splitV, nearAtLow ? splitV : shelf.PhysicalMaxV);
            var endCut = ProjectOuterWallToShelf(shelf, farOpposing,
                nearAtLow ? splitV : shelf.PhysicalMinV, nearAtLow ? shelf.PhysicalMaxV : splitV);
            if (returnCut == null || endCut == null || endCut.At(splitV) - returnCut.At(splitV) <= shelf.Thickness + fitGap)
                return null;

            return new SecondStepButt
            {
                ShelfPair = secondary,
                ReturnWall = nearWinner,
                EndWall = farWinner,
                OpposingEndWall = farOpposing,
                ReturnCut = returnCut,
                EndCut = endCut,
                SplitV = splitV,
                ReturnWallStation = returnCut.At(wallV),
                EndWallStation = endCut.At(nearAtLow ? shelf.PhysicalMaxV : shelf.PhysicalMinV)
            };
        }

        private static LayerInterval ProjectOuterWallToShelf(LayerStrip shelf, LayerStrip wall, double lowV, double highV)
        {
            // Intersect the selected 3D wall skin with the shelf: x(v) = intercept + slope * v.
            // The farther skin is the cover's limit. The joint's gap is cut in the opposing part.
            double along = LayerMath.Dot(wall.WorldNormal, shelf.WorldAxis);
            if (Math.Abs(along) <= Eps) return null;
            double intercept = LayerMath.Dot(wall.WorldNormal, LayerMath.Sub(wall.WorldPlanePoint, shelf.WorldBase)) / along
                + Math.Max(0.0, wall.Thickness / along);
            double slope = -LayerMath.Dot(wall.WorldNormal, shelf.WorldU) / along;
            if (Math.Abs(slope) <= Eps) slope = 0.0;
            double a = intercept + slope * lowV;
            double b = intercept + slope * highV;
            if (!LayerMath.Finite(a) || !LayerMath.Finite(b) ||
                Math.Min(a, b) <= shelf.ProtectedAxialBound || Math.Max(a, b) >= shelf.High - Eps)
                return null;
            return new LayerInterval { Low = lowV, High = highV, Intercept = intercept, Slope = slope };
        }

        /// <summary>
        /// Rule A1 &amp; A2 for Winner's non-miter strips (walls, angled folds, 1-bend terminal lips):
        /// Winner keeps its straight 90 deg end perpendicular to Winner's axis (slope == 0).
        /// Caps at connected miter endpoint (so inner walls meet the inner miter apex seamlessly without crossing into Loser's web)
        /// and trims perpendicular to Winner's axis if raw stock protrudes outside Loser's outer cross-section envelope.
        /// </summary>
        private static double? ComputeWinnerOverhangTrimStation(
            LayerStrip wStrip, LayerStrip[] loserStrips, double? miterBranchCap)
        {
            double[] axisL = loserStrips[0].WorldAxis;
            var candidateDirs = new List<double[]>();
            foreach (var ls in loserStrips)
            {
                candidateDirs.Add(ls.WorldNormal);
                candidateDirs.Add(LayerMath.Mul(ls.WorldNormal, -1.0));
                candidateDirs.Add(ls.WorldU);
                candidateDirs.Add(LayerMath.Mul(ls.WorldU, -1.0));
            }
            double[] crossLA = LayerMath.Cross(axisL, LayerMath.Cross(wStrip.WorldAxis, axisL));
            if (LayerMath.Norm(crossLA) > 1e-8) candidateDirs.Add(LayerMath.Unit(crossLA));

            double minExitX = miterBranchCap ?? double.PositiveInfinity;
            foreach (var rawDir in candidateDirs)
            {
                double[] perp = LayerMath.Sub(rawDir, LayerMath.Mul(axisL, LayerMath.Dot(rawDir, axisL)));
                if (LayerMath.Norm(perp) < 1e-6) continue;
                double[] d = LayerMath.Unit(perp);
                double denom = LayerMath.Dot(d, wStrip.WorldAxis);
                if (denom <= 1e-4) continue;

                // Maximum support of Loser's entire physical cross-section along d:
                double maxLoserSupport = double.NegativeInfinity;
                foreach (var ls in loserStrips)
                {
                    foreach (double v in new[] { ls.PhysicalMinV, ls.PhysicalMaxV })
                    {
                        foreach (double w in new[] { 0.0, ls.Thickness })
                        {
                            double[] pt = LayerMath.Add(ls.WorldBase, LayerMath.Add(LayerMath.Mul(ls.WorldU, v), LayerMath.Mul(ls.WorldNormal, w)));
                            double proj = LayerMath.Dot(pt, d);
                            if (proj > maxLoserSupport) maxLoserSupport = proj;
                        }
                    }
                }

                // Across thickness [0, t], Max_w puts Winner's outer face flush with Loser's outer apex (exact xW_far on outer walls);
                // across width [PhysicalMinV, PhysicalMaxV], Min_v prevents inward/horizontal flanges from poking out the back of Loser at acute angles.
                double stripExitMinV = double.PositiveInfinity;
                foreach (double v in new[] { wStrip.PhysicalMinV, wStrip.PhysicalMaxV })
                {
                    double maxOverThickness = double.NegativeInfinity;
                    foreach (double w in new[] { 0.0, wStrip.Thickness })
                    {
                        double[] basePt = LayerMath.Add(wStrip.WorldBase, LayerMath.Add(LayerMath.Mul(wStrip.WorldU, v), LayerMath.Mul(wStrip.WorldNormal, w)));
                        double xExit = (maxLoserSupport - LayerMath.Dot(basePt, d)) / denom;
                        if (xExit > maxOverThickness) maxOverThickness = xExit;
                    }
                    if (maxOverThickness < stripExitMinV) stripExitMinV = maxOverThickness;
                }

                if (stripExitMinV < minExitX) minExitX = stripExitMinV;
            }

            if (!AfjTemporaryBoolean.Finite(minExitX)) return null;
            if (wStrip.High - minExitX > 5e-6 && minExitX > wStrip.ProtectedAxialBound)
                return minExitX;
            return null;
        }

        /// <summary>
        /// Builds an AfjCutPlan from LayerSliceSpecs, attaching exact radial NormalCut bend maps and
        /// adjacent-flat preservation masks so temporary Modeler Boolean matches SolidWorks FeatureCut4(NormalCut=true).
        /// </summary>
        private static AfjCutPlan BuildCutPlanWithNormalMaps(
            ISldWorks app, LayerStrip[] strips, IList<LayerSliceSpec> slices)
        {
            var plan = new AfjCutPlan();
            if (slices == null || slices.Count == 0) return plan;

            // Precompute adjacent flat masks for each strip (between actual bend tangency lines) to prevent chordal prism overrun!
            var flatMasks = BuildPureFlatStripMasks(app, strips);

            foreach (var sl in slices)
            {
                LayerStrip own = strips[sl.StripIndex];
                var meta = new AfjSheetSliceMetadata
                {
                    SliceId = sl.EvidenceId,
                    Side = "SHEET",
                    Role = sl.IsMiter ? "RETURN_MITER" : "LOCAL_WALL_INTERSECTION",
                    StripIndex = sl.StripIndex,
                    ApiThickness = own.Thickness,
                    ContactLow = sl.LowV,
                    ContactHigh = sl.HighV,
                    ConstantAxialCutoff = Math.Abs(sl.Slope) < 1e-8 ? (double?)sl.Intercept : null,
                    SegmentStartNative = own.A,
                    SegmentEndNative = own.B,
                    UnitAxisNative = own.Axis,
                    InwardNormalNative = own.Normal,
                    EntryPointNative = sl.SupportPointNative,
                    EntryNormalNative = sl.CutDirectionNative,
                    SupportPointNative = sl.SupportPointNative,
                    OppositeEntrySkin = sl.UseInnerSkin,
                    MeasuredContactAuthority = true,
                    PolygonNative = sl.PolygonNative
                };

                var tool = new AfjToolDefinition
                {
                    Polygon = sl.PolygonNative,
                    Direction = sl.CutDirectionNative,
                    Length = own.Thickness + AfjManufacturingConventions.SheetCutOverrun,
                    ApiSheetThickness = own.Thickness,
                    NominalSheetDepth = own.Thickness + AfjManufacturingConventions.SheetCutOverrun,
                    DepthPolicy = Policy,
                    SheetSlice = meta
                };

                // Attach exact adjacent-bend preservation & NURBS radial removal maps at v=0 (BendToPrevious) and v=Length (BendToNext).
                AttachBendNormalMaps(app, own, sl, tool, meta, slices);

                // Protect neighboring flat strips from tangential overrun of the flat prism.
                foreach (var nb in new[] { own.Previous, own.Next }.Where(x => x != null))
                {
                    Body2 mask;
                    if (flatMasks.TryGetValue(nb.Index, out mask) && mask != null)
                    {
                        meta.NormalAdjacentFlatPreserveMasks.Add(AfjTemporaryBoolean.Copy(mask));
                        meta.NormalAdjacentFlatPreserveStripIndices.Add(nb.Index);
                    }
                }
                if (meta.NormalAdjacentFlatPreserveMasks.Count > 0)
                    meta.NormalAdjacentFlatMasksGeometryVerified = true;

                var op = new AfjCutOperation
                {
                    EvidenceId = sl.EvidenceId,
                    Kind = AfjOperationKind.Cut,
                    NormalCutIntent = true,
                    OptimizeGeometryIntent = false,
                    RegionEvidence = "LAYER_BY_LAYER_NORMAL_BLIND: exact existing Face2 + radial NormalCut bend map"
                };
                op.Tools.Add(tool);
                plan.Operations.Add(op);
            }
            return plan;
        }

        private static Dictionary<int, Body2> BuildPureFlatStripMasks(ISldWorks app, LayerStrip[] strips)
        {
            var dict = new Dictionary<int, Body2>();
            foreach (var s in strips)
            {
                double vLo = 0.0, vHi = s.Length;
                if (s.BendToPrevious != null)
                {
                    double vTan = LayerMath.Dot(LayerMath.Sub(s.BendToPrevious.CenterNative, s.A), s.U);
                    vLo = Math.Max(0.0, vTan);
                }
                if (s.BendToNext != null)
                {
                    double vTan = LayerMath.Dot(LayerMath.Sub(s.BendToNext.CenterNative, s.A), s.U);
                    vHi = Math.Min(s.Length, vTan);
                }
                if (vHi - vLo <= 1e-5) continue;

                double xLo = s.Low - 0.001, xHi = s.High + 0.001;
                var poly = new[]
                {
                    StripNativePoint(s, xLo, vLo, -1e-5),
                    StripNativePoint(s, xHi, vLo, -1e-5),
                    StripNativePoint(s, xHi, vHi, -1e-5),
                    StripNativePoint(s, xLo, vHi, -1e-5)
                };
                var box = AfjTemporaryBoolean.CreatePrism(app, new AfjToolDefinition
                {
                    Polygon = poly,
                    Direction = s.Normal,
                    Length = s.Thickness + 2e-5
                });
                int code;
                var inter = AfjTemporaryBoolean.Boolean(
                    s.SourceBody, box, (int)swBodyOperationType_e.SWBODYINTERSECT, out code, "LAYER_PURE_FLAT_MASK");
                if (inter.Count == 1)
                    dict[s.Index] = inter[0];
            }
            return dict;
        }

        private sealed class AngularBendCell
        {
            internal double LowA;
            internal double HighA;
            internal double A;
            internal double B;
            internal double C;
        }

        private static void AttachBendNormalMaps(
            ISldWorks app, LayerStrip own, LayerSliceSpec sl, AfjToolDefinition tool,
            AfjSheetSliceMetadata meta, IList<LayerSliceSpec> allSlices)
        {
            var modeler = app.GetModeler() as Modeler;
            var math = app.GetMathUtility() as MathUtility;
            if (modeler == null || math == null) return;

            foreach (bool isNext in new[] { false, true })
            {
                LayerBend bend = isNext ? own.BendToNext : own.BendToPrevious;
                LayerStrip adj = isNext ? own.Next : own.Previous;
                if (bend == null || adj == null) continue;
                if (bend.OuterRadius <= 1e-6) continue;

                // Check if the slice reaches the tangency neighborhood of this bend.
                double vTan = LayerMath.Dot(LayerMath.Sub(bend.CenterNative, own.A), own.U);
                if (!isNext && sl.LowV > Math.Max(0.0, vTan) + bend.OuterRadius + Eps) continue;
                if (isNext && sl.HighV < Math.Min(own.Length, vTan) - bend.OuterRadius - Eps) continue;

                double minX = Math.Min(sl.Intercept + sl.Slope * sl.LowV, sl.Intercept + sl.Slope * sl.HighV) - bend.OuterRadius - 0.001;
                minX = Math.Max(own.ProtectedAxialBound, minX);
                double maxCapX = Math.Max(own.High + 0.001, sl.CapX);
                if (maxCapX - minX <= 1e-5) continue;

                // Parameterize bend from own's tangent radial rStart -> adj's tangent radial rEnd.
                bool ownIsFirst = own.Index < adj.Index;
                double[] rStart = ownIsFirst ? bend.RadialFirst : bend.RadialSecond;
                double[] rEnd = ownIsFirst ? bend.RadialSecond : bend.RadialFirst;
                double cosTotal = LayerMath.Clamp(LayerMath.Dot(rStart, rEnd), -1.0, 1.0);
                double totalAngle = Math.Acos(cosTotal);
                if (totalAngle <= 1e-4 || totalAngle >= Math.PI - 1e-4) continue;
                if (bend.OuterRadius * totalAngle < 5e-6) continue;

                // Full annular sector covering the bend from minX to maxCapX (carves tangential chord out of the flat prism).
                AfjToolDefinition preserveSector = BuildBendAnnulusTool(bend, minX, maxCapX);
                if (preserveSector == null) continue;
                meta.NormalBendPreserveMaps.Add(preserveSector);

                double[] rPerp = LayerMath.Unit(LayerMath.Sub(rEnd, LayerMath.Mul(rStart, cosTotal)));

                double[] baseCenter = LayerMath.Sub(bend.CenterNative, LayerMath.Mul(own.Axis, LayerMath.Dot(bend.CenterNative, own.Axis)));
                double cv = LayerMath.Dot(LayerMath.Sub(baseCenter, own.A), own.U);
                double du = LayerMath.Dot(rStart, own.U), dv = LayerMath.Dot(rPerp, own.U);
                double nCenter = LayerMath.Dot(LayerMath.Sub(baseCenter, sl.PolygonNative[0]), sl.CutDirectionNative);
                double nCos = LayerMath.Dot(rStart, sl.CutDirectionNative), nSin = LayerMath.Dot(rPerp, sl.CutDirectionNative);

                // Collect angular boundary & crossing roots in [0, totalAngle]:
                var events = new List<double> { 0.0, totalAngle };
                foreach (double rad in new[] { bend.InnerRadius, bend.OuterRadius })
                {
                    if (rad <= 1e-7) continue;
                    AddTrigRoots(events, rad * du, rad * dv, sl.LowV - cv, 0.0, totalAngle);
                    AddTrigRoots(events, rad * du, rad * dv, sl.HighV - cv, 0.0, totalAngle);
                    AddTrigRoots(events, rad * nCos, rad * nSin, 0.0 - nCenter, 0.0, totalAngle);
                    AddTrigRoots(events, rad * nCos, rad * nSin, tool.Length - nCenter, 0.0, totalAngle);
                }
                AddTrigRoots(events, du, dv, 0.0, 0.0, totalAngle);

                var knots = DeduplicateAngularKnots(events, totalAngle, 1e-5);
                var rawCells = new List<AngularBendCell>();

                for (int k = 0; k + 1 < knots.Count; k++)
                {
                    double loA = knots[k], hiA = knots[k + 1], midA = 0.5 * (loA + hiA);
                    if (hiA - loA <= 1e-5) continue;

                    double bestRadius = -1;
                    double bestZ = double.PositiveInfinity;
                    foreach (double rad in new[] { bend.InnerRadius, bend.OuterRadius })
                    {
                        double vAt = cv + rad * (du * Math.Cos(midA) + dv * Math.Sin(midA));
                        double wAt = nCenter + rad * (nCos * Math.Cos(midA) + nSin * Math.Sin(midA));
                        if (vAt >= sl.LowV - 1e-7 && vAt <= sl.HighV + 1e-7 &&
                            wAt >= -1e-7 && wAt <= tool.Length + 1e-7)
                        {
                            double zAt = sl.Intercept + sl.Slope * vAt;
                            if (zAt < bestZ) { bestZ = zAt; bestRadius = rad; }
                        }
                    }
                    if (bestRadius < 0) continue;

                    rawCells.Add(new AngularBendCell
                    {
                        LowA = loA,
                        HighA = hiA,
                        A = sl.Intercept + sl.Slope * cv,
                        B = sl.Slope * bestRadius * du,
                        C = sl.Slope * bestRadius * dv
                    });
                }

                // Merge contiguous angular cells that share the same governing radial equation so micro-knot intervals never fragment!
                var mergedCells = MergeContiguousAngularCells(rawCells, Math.Abs(sl.Slope) < 1e-8);

                foreach (var cell in mergedCells)
                {
                    double span = cell.HighA - cell.LowA;
                    // The sector builder checks the actual contour edges. A fixed arc window
                    // can discard an otherwise valid cut at the flat-to-bend tangency.

                    if (Math.Abs(sl.Slope) < 1e-8)
                    {
                        if (maxCapX - sl.Intercept <= 1e-5) continue;
                        AfjToolDefinition wedge = BuildBendAnnulusSubWedge(
                            bend, baseCenter, own.Axis, rStart, rPerp, cell.LowA, cell.HighA, sl.Intercept, maxCapX);
                        if (wedge != null) meta.NormalBendRemovalMaps.Add(wedge);
                    }
                    else
                    {
                        // Subdivide only if span > 60 deg so quadratic rational weight cos(dTheta/2) > 0.866.
                        int subSteps = Math.Max(1, (int)Math.Ceiling(span / (Math.PI / 3.0)));
                        for (int sIdx = 0; sIdx < subSteps; sIdx++)
                        {
                            double subLo = cell.LowA + span * sIdx / subSteps;
                            double subHi = cell.LowA + span * (sIdx + 1) / subSteps;
                            AfjToolDefinition ruled = BuildExactRadialNurbsRemoval(
                                modeler, math, bend, baseCenter, own, rStart, rPerp,
                                cell.A, cell.B, cell.C, subLo, subHi, maxCapX);
                            if (ruled != null) meta.NormalBendRemovalMaps.Add(ruled);
                        }
                    }
                }
            }
        }

        internal static List<double> DeduplicateAngularKnots(List<double> rawEvents, double totalAngle, double minSpacingRad = 1e-5)
        {
            var snapped = new List<double> { 0.0, totalAngle };
            if (rawEvents != null)
            {
                foreach (double raw in rawEvents)
                {
                    if (!LayerMath.Finite(raw)) continue;
                    double t = LayerMath.Clamp(raw, 0.0, totalAngle);
                    if (t <= minSpacingRad) t = 0.0;
                    else if (totalAngle - t <= minSpacingRad) t = totalAngle;
                    snapped.Add(t);
                }
            }
            snapped.Sort();
            var knots = new List<double>();
            foreach (double t in snapped)
            {
                if (knots.Count == 0 || t - knots[knots.Count - 1] > minSpacingRad)
                    knots.Add(t);
            }
            if (knots.Count < 2) return new List<double> { 0.0, totalAngle };
            knots[knots.Count - 1] = totalAngle;
            return knots;
        }

        private static List<AngularBendCell> MergeContiguousAngularCells(List<AngularBendCell> cells, bool constantCutoff)
        {
            var merged = new List<AngularBendCell>();
            if (cells == null || cells.Count == 0) return merged;

            foreach (var cur in cells)
            {
                if (merged.Count > 0)
                {
                    var prev = merged[merged.Count - 1];
                    bool contiguous = cur.LowA - prev.HighA <= 2e-5;
                    bool sameEquation = constantCutoff ||
                        (Math.Abs(prev.A - cur.A) <= 1e-8 &&
                         Math.Abs(prev.B - cur.B) <= 1e-8 &&
                         Math.Abs(prev.C - cur.C) <= 1e-8);
                    if (contiguous && sameEquation)
                    {
                        prev.HighA = cur.HighA;
                        continue;
                    }
                }
                merged.Add(new AngularBendCell
                {
                    LowA = cur.LowA,
                    HighA = cur.HighA,
                    A = cur.A,
                    B = cur.B,
                    C = cur.C
                });
            }
            return merged;
        }

        private static AfjToolDefinition BuildBendAnnulusTool(LayerBend bend, double xStart, double xEnd)
        {
            if (xEnd - xStart <= 1e-6 || bend.OuterRadius <= 1e-6) return null;
            double[] c = LayerMath.Add(
                LayerMath.Sub(bend.CenterNative, LayerMath.Mul(bend.AxisNative, LayerMath.Dot(bend.CenterNative, bend.AxisNative))),
                LayerMath.Mul(bend.AxisNative, xStart));
            double ri = bend.InnerRadius, ro = bend.OuterRadius;
            double[] u = bend.RadialFirst, v = bend.RadialSecond;
            double cosA = LayerMath.Clamp(LayerMath.Dot(u, v), -1.0, 1.0);
            double angle = Math.Acos(cosA);
            if (angle <= 1e-4 || ro * angle < 5e-6) return null;

            double innerChord = 2.0 * ri * Math.Sin(0.5 * angle);
            double[][] poly;
            double[][] arcCenters;
            if (ri <= 1e-5 || innerChord < 2e-6)
            {
                // Sharp / micro inner bend radius: use non-degenerate 3-vertex circular pie sector!
                poly = new[]
                {
                    LayerMath.Add(c, LayerMath.Mul(u, ro)),
                    LayerMath.Add(c, LayerMath.Mul(v, ro)),
                    c
                };
                arcCenters = new[] { c, null, null };
            }
            else
            {
                poly = new[]
                {
                    LayerMath.Add(c, LayerMath.Mul(u, ro)),
                    LayerMath.Add(c, LayerMath.Mul(v, ro)),
                    LayerMath.Add(c, LayerMath.Mul(v, ri)),
                    LayerMath.Add(c, LayerMath.Mul(u, ri))
                };
                arcCenters = new[] { c, null, c, null };
            }

            if (!HasValidPolygonEdges(poly, 1e-6)) return null;
            return new AfjToolDefinition
            {
                Polygon = poly,
                ArcCenters = arcCenters,
                Direction = bend.AxisNative,
                Length = xEnd - xStart,
                DepthPolicy = "NORMAL_CUT_EXACT_ADJACENT_BEND_MAP_NOT_A_NATIVE_EXTRUDE_CUT"
            };
        }

        internal static AfjToolDefinition BuildBendAnnulusSubWedge(
            LayerBend bend, double[] baseCenter, double[] axis, double[] rStart, double[] rPerp,
            double loAngle, double hiAngle, double xStart, double xEnd)
        {
            double span = hiAngle - loAngle;
            if (span <= 0 || xEnd - xStart <= 1e-6 || bend.OuterRadius <= 1e-6) return null;

            double[] c = LayerMath.Add(baseCenter, LayerMath.Mul(axis, xStart));
            double[] a = LayerMath.Add(LayerMath.Mul(rStart, Math.Cos(loAngle)), LayerMath.Mul(rPerp, Math.Sin(loAngle)));
            double[] b = LayerMath.Add(LayerMath.Mul(rStart, Math.Cos(hiAngle)), LayerMath.Mul(rPerp, Math.Sin(hiAngle)));
            double ri = bend.InnerRadius, ro = bend.OuterRadius;
            double innerChord = 2.0 * ri * Math.Sin(0.5 * span);

            double[][] poly;
            double[][] arcCenters;
            if (ri <= 1e-5 || innerChord < 2e-6)
            {
                poly = new[]
                {
                    LayerMath.Add(c, LayerMath.Mul(a, ro)),
                    LayerMath.Add(c, LayerMath.Mul(b, ro)),
                    c
                };
                arcCenters = new[] { c, null, null };
            }
            else
            {
                poly = new[]
                {
                    LayerMath.Add(c, LayerMath.Mul(a, ro)),
                    LayerMath.Add(c, LayerMath.Mul(b, ro)),
                    LayerMath.Add(c, LayerMath.Mul(b, ri)),
                    LayerMath.Add(c, LayerMath.Mul(a, ri))
                };
                arcCenters = new[] { c, null, c, null };
            }

            if (!HasValidPolygonEdges(poly, 1e-6)) return null;
            return new AfjToolDefinition
            {
                Polygon = poly,
                ArcCenters = arcCenters,
                Direction = axis,
                Length = xEnd - xStart,
                DepthPolicy = "NORMAL_CUT_EXACT_ADJACENT_BEND_MAP_NOT_A_NATIVE_EXTRUDE_CUT"
            };
        }

        private static AfjToolDefinition BuildExactRadialNurbsRemoval(
            Modeler modeler, MathUtility math, LayerBend bend, double[] baseCenter, LayerStrip own,
            double[] rStart, double[] rPerp, double A, double B, double C, double loAngle, double hiAngle, double maxCapX)
        {
            if (hiAngle - loAngle <= 1e-4) return null;
            double[] aRad = LayerMath.Add(LayerMath.Mul(rStart, Math.Cos(loAngle)), LayerMath.Mul(rPerp, Math.Sin(loAngle)));
            double[] bRad = LayerMath.Add(LayerMath.Mul(rStart, Math.Cos(hiAngle)), LayerMath.Mul(rPerp, Math.Sin(hiAngle)));
            double weight = Math.Cos(0.5 * (hiAngle - loAngle));
            if (weight <= 0.5) return null;
            double[] midRad = LayerMath.Mul(LayerMath.Add(aRad, bRad), 1.0 / (2.0 * weight * weight));
            double[][] circle = new[] { aRad, midRad, bRad };

            double ri = Math.Max(1e-6, bend.InnerRadius), ro = bend.OuterRadius;
            if (ro - ri <= 1e-6) return null;
            var coords = new List<double>();
            foreach (double radius in new[] { ri, ro })
            {
                for (int j = 0; j < 3; j++)
                {
                    double z = A + B * LayerMath.Dot(circle[j], rStart) + C * LayerMath.Dot(circle[j], rPerp);
                    double[] pt = LayerMath.Add(LayerMath.Add(baseCenter, LayerMath.Mul(circle[j], radius)), LayerMath.Mul(own.Axis, z));
                    coords.AddRange(pt);
                    coords.Add(j == 1 ? weight : 1.0);
                }
            }

            Surface surf = modeler.CreateBsplineSurface(
                PackedSurfaceProperties(3, 2, 2, 3, 0, 0, 4, 0),
                new[] { 0d, 0d, 0d, 1d, 1d, 1d },
                new[] { 0d, 0d, 1d, 1d },
                coords.ToArray()) as Surface;
            if (surf == null) return null;

            Body2 patch = modeler.CreateSheetFromSurface(surf, new[] { 0d, 1d, 0d, 1d }) as Body2;
            if (patch == null || !patch.IsTemporaryBody()) return null;

            double zLo = A + B * Math.Cos(loAngle) + C * Math.Sin(loAngle);
            double zHi = A + B * Math.Cos(hiAngle) + C * Math.Sin(hiAngle);
            double minZ = Math.Min(zLo, zHi);
            double crit = Math.Atan2(C, B);
            for (int k = -2; k <= 2; k++)
            {
                double th = crit + k * Math.PI;
                if (th > loAngle && th < hiAngle)
                    minZ = Math.Min(minZ, A + B * Math.Cos(th) + C * Math.Sin(th));
            }
            double len = maxCapX - minZ;
            if (len <= 1e-5) return null;

            var dummySector = BuildBendAnnulusSubWedge(bend, baseCenter, own.Axis, rStart, rPerp, loAngle, hiAngle, minZ, maxCapX);
            if (dummySector == null) return null;
            Body2 solid = modeler.CreateExtrudedBody(patch, math.CreateVector(own.Axis) as MathVector, len);
            AfjTemporaryBoolean.Validate(solid);

            dummySector.ExactTemporaryNormalBendBody = solid;
            return dummySector;
        }

        private static double[] PackedSurfaceProperties(params int[] values)
        {
            var bytes = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            var result = new double[values.Length / 2];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        internal static void AddTrigRoots(List<double> roots, double a, double b, double rhs, double minTheta, double maxTheta)
        {
            double r = Math.Sqrt(a * a + b * b);
            if (r < 1e-13) return;
            double ratio = rhs / r;
            if (Math.Abs(ratio) > 1.0 + 1e-12) return;
            // Snap tangent roots (|ratio| ~= 1) before Acos so sqrt(2*eps) ~= 4.5e-8 rad never creates phantom double roots!
            if (Math.Abs(Math.Abs(ratio) - 1.0) < 1e-11)
                ratio = Math.Sign(ratio);
            else
                ratio = LayerMath.Clamp(ratio, -1.0, 1.0);

            double phi = Math.Atan2(b, a);
            double alpha = Math.Acos(ratio);
            double[] offsets = alpha < 1e-10 ? new[] { 0.0 } : new[] { alpha, -alpha };
            foreach (double off in offsets)
            {
                double baseRoot = phi + off;
                for (int turn = -2; turn <= 2; turn++)
                {
                    double th = baseRoot + turn * 2.0 * Math.PI;
                    if (th >= minTheta - 1e-9 && th <= maxTheta + 1e-9)
                        roots.Add(LayerMath.Clamp(th, minTheta, maxTheta));
                }
            }
        }

        /// <summary>
        /// Computes Loser's layer-by-layer cuts against Winner's exact kept 3D solid W_kept_world (Pass 2).
        /// </summary>
        private static List<LayerSliceSpec> PlanLoserLayersAgainstWinner(
            ISldWorks app, ModelDoc2 assembly, LayerStrip[] loserStrips, string loserFrameLabel,
            Body2 loserSourceBody, MathTransform loserTransform,
            Body2 winnerKeptWorld, List<CoplanarMiterPair> miterPairs, double fitGap,
            out HashSet<int> uncontactedStripIndices)
        {
            var result = new List<LayerSliceSpec>();
            var miterByLoserIndex = miterPairs.ToDictionary(p => p.LoserStrip.Index, p => p);
            uncontactedStripIndices = new HashSet<int>();

            // Extract all planar and cylindrical obstacle faces of W_kept_world once.
            var winnerFaces = ArrayOf(winnerKeptWorld.GetFaces()).OfType<Face2>().ToArray();

            foreach (var sL in loserStrips)
            {
                CoplanarMiterPair miter;
                if (miterByLoserIndex.TryGetValue(sL.Index, out miter))
                {
                    if (miter.HasButtClosureL)
                    {
                        double miterLo = miter.FarAtHighL ? miter.SplitVL : sL.PhysicalMinV;
                        double miterHi = miter.FarAtHighL ? sL.PhysicalMaxV : miter.SplitVL;
                        double buttLo = miter.FarAtHighL ? sL.PhysicalMinV : miter.SplitVL;
                        double buttHi = miter.FarAtHighL ? miter.SplitVL : sL.PhysicalMaxV;
                        result.AddRange(EmitSkinAwareSlices(
                            sL, loserFrameLabel, "MITER_WEB", true,
                            miterLo, miterHi, miter.InterceptL, miter.SlopeL));
                        result.AddRange(EmitSkinAwareSlices(
                            sL, loserFrameLabel, "MITER_BUTT_CLOSE", false,
                            buttLo, buttHi, miter.ButtInterceptL, miter.ButtSlopeL));
                    }
                    else
                    {
                        result.AddRange(EmitSkinAwareSlices(
                            sL, loserFrameLabel, "MITER_WEB", true,
                            sL.PhysicalMinV, sL.PhysicalMaxV, miter.InterceptL, miter.SlopeL));
                    }
                    continue;
                }

                // Collect affine obstacle intervals across [PhysicalMinV, PhysicalMaxV] by probing S_L's swept corridor (expanded by fitGap)
                // against W_kept_world!
                var rawIntervals = CollectLoserStripObstacles(app, sL, winnerKeptWorld, winnerFaces, fitGap);

                if (rawIntervals.Count == 0)
                {
                    uncontactedStripIndices.Add(sL.Index);
                    continue;
                }

                // A terminal fold that meets its peer only within one bend's
                // edge band ends square. Use the nearest collision-free
                // station, with full-band B-rep clearance checked before emit.
                double bandLow = rawIntervals.Min(interval => interval.Low);
                double bandHigh = rawIntervals.Max(interval => interval.High);
                double edgeBand = sL.Thickness + sL.DefaultRadius + 2.0 * fitGap;
                double squareStation = rawIntervals.Min(interval =>
                    Math.Min(interval.At(interval.Low), interval.At(interval.High)));
                bool narrowTerminalContact = sL.IsTerminalOneBend &&
                    bandHigh - bandLow <= edgeBand &&
                    (bandLow <= sL.PhysicalMinV + fitGap || bandHigh >= sL.PhysicalMaxV - fitGap);
                if (narrowTerminalContact)
                {
                    LayerInterval terminalSloped;
                    if (TryPlanPeerAlignedSlopedLoserStrip(
                        app, assembly, sL, rawIntervals, miterPairs, winnerKeptWorld, fitGap,
                        out terminalSloped))
                    {
                        Trace.WriteLine("[AFJ-LAYER] TERMINAL_SLOPED_FLUSH frame=" + loserFrameLabel + " strip=" + sL.Index +
                            " measured=" + String.Join(",", rawIntervals.Select(DescribeInterval)) +
                            " line=" + DescribeInterval(terminalSloped));
                        result.AddRange(EmitSkinAwareSlices(sL, loserFrameLabel, "TERMINAL_SLOPED", false,
                            sL.PhysicalMinV, sL.PhysicalMaxV, terminalSloped.Intercept, terminalSloped.Slope));
                        continue;
                    }
                }
                if (narrowTerminalContact &&
                    CandidateLineClearsWinner(app, assembly, sL, squareStation, 0.0,
                        sL.PhysicalMinV, sL.PhysicalMaxV, winnerKeptWorld, fitGap))
                {
                    Trace.WriteLine("[AFJ-LAYER] TERMINAL_SQUARE frame=" + loserFrameLabel + " strip=" + sL.Index +
                        " measured=" + String.Join(",", rawIntervals.Select(DescribeInterval)) +
                        " cutoff_mm=" + (squareStation * 1000).ToString("F3", CultureInfo.InvariantCulture));
                    result.AddRange(EmitSkinAwareSlices(sL, loserFrameLabel, "TERMINAL_SQUARE", false,
                        sL.PhysicalMinV, sL.PhysicalMaxV, squareStation, 0.0));
                    continue;
                }

                double microStep = sL.Thickness + sL.DefaultRadius + 0.0005;
                const double seamTolerance = 2e-6;
                double bendMicroStepTol = Math.Max(2.5 * fitGap, 2.5e-4);
                var simplified = LayerMath.FlattenBendMicroSteps(
                    LayerMath.SimplifyIntervalsRuleA3(
                        sL.PhysicalMinV, sL.PhysicalMaxV, rawIntervals, seamTolerance),
                    bendMicroStepTol);
                Trace.WriteLine("[AFJ-LAYER] CONTACT_RANGES frame=" + loserFrameLabel + " strip=" + sL.Index +
                    " measured=" + String.Join(",", rawIntervals.Select(DescribeInterval)) +
                    " planned=" + String.Join(",", simplified.Select(DescribeInterval)));

                // On the wall beside a matching seam the tiny tangent intervals belong to
                // the bend, not a new wall step. Stop once across the full bend band.
                bool foldedWall = simplified.Count > 1 && miterPairs.Any(p => p.ProjectedSeam &&
                    (sL.Previous == p.LoserStrip || sL.Next == p.LoserStrip));
                // A bend-only obstacle can put the envelope one inner radius behind
                // the flat. When both sides of the wall have a matched seam, use
                // the actual opposing wall across the flat, then check the B-rep.
                bool bendEnvelope = simplified.Count == 1 && sL.IsInternalTwoBend &&
                    simplified[0].SourceTag.EndsWith("+BEND_FLAT", StringComparison.Ordinal) &&
                    miterByLoserIndex.ContainsKey(sL.Previous.Index) &&
                    miterByLoserIndex.ContainsKey(sL.Next.Index);
                if (foldedWall || bendEnvelope)
                {
                    var dominant = rawIntervals.Where(i => i.SourceTag == "WINNER_PLANE" &&
                        i.Low <= sL.FlatMinV + fitGap && i.High >= sL.FlatMaxV - fitGap &&
                        Math.Abs(i.Slope) < 1e-8).OrderBy(i => i.Intercept).FirstOrDefault();
                    if (dominant != null && simplified.All(i =>
                        Math.Abs(i.At(i.Low)-dominant.Intercept) <= sL.DefaultRadius + fitGap &&
                        Math.Abs(i.At(i.High)-dominant.Intercept) <= sL.DefaultRadius + fitGap))
                    {
                        Trace.WriteLine("[AFJ-LAYER] SHARED_WALL "+sL.Index+" "+DescribeInterval(dominant));
                        result.AddRange(EmitSkinAwareSlices(sL,loserFrameLabel,"LAYER_0",false,
                            sL.PhysicalMinV,sL.PhysicalMaxV,dominant.Intercept,0));
                        continue;
                    }
                }

                // Non-orthogonal peer-aligned sloped continuation (eliminates STRAIGHT_CONTACT_CONTINUATION kinks
                // on Loser horizontal/oblique flanges while leaving 90-degree joints untouched).
                if (simplified.Count > 1)
                {
                    simplified = TryContinuePeerAlignedSlopedIntervals(
                        app, assembly, sL, simplified, miterPairs, winnerKeptWorld, fitGap,
                        loserFrameLabel);
                }

                // Rule A3 (2222-style shallower continuous flattening + grazing-edge unification):
                // When simplified still has >1 intervals, test candidate lines from shallowest to deepest across
                // ALL [PhysicalMinV, PhysicalMaxV]. Accept the shallowest collision-free line that does not wipe out
                // any wide, genuinely stepped structural interval.
                if (simplified.Count > 1)
                {
                    double vMid = 0.5 * (sL.PhysicalMinV + sL.PhysicalMaxV);
                    double narrowEdgeSliverWidth = Math.Max(0.003, sL.Thickness + sL.DefaultRadius + 0.0005);
                    var candidates = simplified
                        .Where(iv => Math.Abs(iv.Slope) < 1e-8 &&
                                     Math.Min(iv.At(sL.PhysicalMinV), iv.At(sL.PhysicalMaxV)) < sL.High - 1e-6 &&
                                     Math.Min(iv.At(sL.PhysicalMinV), iv.At(sL.PhysicalMaxV)) > sL.ProtectedAxialBound)
                        .OrderByDescending(iv => iv.At(vMid))
                        .ToList();

                    foreach (var cand in candidates)
                    {
                        bool preservesTrueSteps = simplified.All(other =>
                        {
                            // Checking only the midpoint or comparing the setback to sheet thickness
                            // can turn a real sloped seam into an open wedge. Test both ends of
                            // every measured cell before extending a straight cut across the layer.
                            if (other.SourceTag.StartsWith("WINNER_", StringComparison.Ordinal) &&
                                Math.Max(other.At(other.Low) - cand.At(other.Low),
                                         other.At(other.High) - cand.At(other.High)) > seamTolerance)
                                return false;
                            double otherMid = 0.5 * (other.Low + other.High);
                            if (other.At(otherMid) <= cand.At(otherMid) + microStep) return true;
                            if (other.High - other.Low <= narrowEdgeSliverWidth) return true;
                            if (Math.Max(other.At(other.Low), other.At(other.High)) >= sL.High - 0.0005) return true;
                            return false;
                        });
                        if (!preservesTrueSteps) continue;

                        if (CandidateLineClearsWinner(app, assembly, sL, cand.Intercept, cand.Slope, sL.PhysicalMinV, sL.PhysicalMaxV, winnerKeptWorld, fitGap))
                        {
                            simplified = new List<LayerInterval>
                            {
                                new LayerInterval
                                {
                                    Low = sL.PhysicalMinV,
                                    High = sL.PhysicalMaxV,
                                    Intercept = cand.Intercept,
                                    Slope = cand.Slope,
                                    SourceTag = cand.SourceTag + "+A3_SHALLOW_UNIFIED"
                                }
                            };
                            break;
                        }
                    }
                }

                int segIdx = 0;
                foreach (var iv in simplified)
                {
                    result.AddRange(EmitSkinAwareSlices(
                        sL, loserFrameLabel, "LAYER_" + (segIdx++), false,
                        iv.Low, iv.High, iv.Intercept, iv.Slope));
                }
            }

            return result;
        }

        private static double? FindSliceStationAtEdge(List<LayerSliceSpec> slices, int stripIndex, double edgeV)
        {
            if (slices == null || !LayerMath.Finite(edgeV)) return null;
            double best = double.PositiveInfinity;
            bool found = false;
            foreach (var c in slices)
            {
                if (c != null && c.StripIndex == stripIndex &&
                    c.LowV <= edgeV + Eps && c.HighV >= edgeV - Eps)
                {
                    double val = c.Intercept + c.Slope * edgeV;
                    if (!found || val < best)
                    {
                        best = val;
                        found = true;
                    }
                }
            }
            return found ? (double?)best : null;
        }

        private static void MarkAnchorSlicesSharedStation(
            List<LayerSliceSpec> slices, int stripIndex, double edgeV, double station)
        {
            if (slices == null || !LayerMath.Finite(edgeV) || !LayerMath.Finite(station)) return;
            foreach (var c in slices)
            {
                if (c != null && c.StripIndex == stripIndex &&
                    c.LowV <= edgeV + Eps && c.HighV >= edgeV - Eps &&
                    Math.Abs((c.Intercept + c.Slope * edgeV) - station) <= Eps)
                {
                    c.SharesStepStation = true;
                }
            }
        }

        private static void CloseUncontactedLoserRuns(
            LayerStrip[] loserStrips, string loserFrameLabel, Body2 winnerKeptWorld,
            List<CoplanarMiterPair> miterPairs, HashSet<int> uncontactedStripIndices,
            List<LayerSliceSpec> loserSlices, double fitGap)
        {
            if (loserStrips == null || loserStrips.Length == 0 ||
                miterPairs == null || miterPairs.Count == 0 ||
                uncontactedStripIndices == null || uncontactedStripIndices.Count == 0)
            {
                return;
            }

            var otherAxis = miterPairs[0].WinnerStrip.WorldAxis;
            var baseAxis = loserStrips[0].WorldAxis;
            var basePerp = LayerMath.Sub(baseAxis, LayerMath.Mul(otherAxis, LayerMath.Dot(baseAxis, otherAxis)));
            if (LayerMath.Norm(basePerp) <= 1e-6) return;
            var baseD = LayerMath.Unit(basePerp);
            double baseLimit = AfjJointSolver.Projection(winnerKeptWorld, baseD);

            var nodes = new LayerMath.UncontactedRunStripInput[loserStrips.Length];
            for (int i = 0; i < loserStrips.Length; i++)
            {
                var s = loserStrips[i];
                bool hasAnySlice = loserSlices.Any(c => c.StripIndex == i);
                bool isUncontacted = uncontactedStripIndices.Contains(i) && !hasAnySlice;

                double[] d = baseD;
                double limit = baseLimit;
                bool validDir = true;
                if (1.0 - LayerMath.Dot(s.WorldAxis, baseAxis) > 1e-9)
                {
                    var perp = LayerMath.Sub(s.WorldAxis, LayerMath.Mul(otherAxis, LayerMath.Dot(s.WorldAxis, otherAxis)));
                    if (LayerMath.Norm(perp) <= 1e-6)
                    {
                        validDir = false;
                    }
                    else
                    {
                        d = LayerMath.Unit(perp);
                        limit = AfjJointSolver.Projection(winnerKeptWorld, d);
                    }
                }

                double outer = validDir
                    ? LayerMath.ComputeStripOuterEnvelopeStation(
                        s.WorldBase, s.WorldAxis, s.WorldU, s.WorldNormal,
                        s.PhysicalMinV, s.PhysicalMaxV, s.Thickness, d, limit)
                    : double.PositiveInfinity;

                double? atLow = null;
                bool atLowHasSlice = false;
                double? atHigh = null;
                bool atHighHasSlice = false;
                if (!isUncontacted)
                {
                    if (hasAnySlice)
                    {
                        atLow = FindSliceStationAtEdge(loserSlices, i, s.PhysicalMinV);
                        atLowHasSlice = atLow.HasValue;
                        atHigh = FindSliceStationAtEdge(loserSlices, i, s.PhysicalMaxV);
                        atHighHasSlice = atHigh.HasValue;
                    }
                    else
                    {
                        atLow = s.High;
                        atHigh = s.High;
                    }
                }

                nodes[i] = new LayerMath.UncontactedRunStripInput
                {
                    PrevIndex = s.Previous != null ? s.Previous.Index : -1,
                    NextIndex = s.Next != null ? s.Next.Index : -1,
                    IsUncontacted = isUncontacted,
                    High = s.High,
                    OuterStation = outer,
                    AnchorAtLowV = atLow,
                    AnchorAtLowVHasSlice = atLowHasSlice,
                    AnchorAtHighV = atHigh,
                    AnchorAtHighVHasSlice = atHighHasSlice
                };
            }

            var solved = LayerMath.PlanUncontactedRuns(nodes, fitGap, Eps);
            if (solved.MissingAnchorRun != null)
            {
                Need(false, "cannot establish free lip boundary from adjacent bend (strips=" +
                    String.Join(",", solved.MissingAnchorRun) + ")");
            }

            var loggedRuns = new HashSet<string>();
            foreach (var plan in solved.Plans)
            {
                var strip = loserStrips[plan.StripIndex];
                Need(LayerMath.Finite(plan.Station) && plan.Station > strip.ProtectedAxialBound,
                    "uncontacted strip station outside joint end (strip=" + strip.Index + ")");

                if (loggedRuns.Add(String.Join(",", plan.RunStripIndices)))
                {
                    Trace.WriteLine(String.Format(
                        CultureInfo.InvariantCulture,
                        "[AFJ-LAYER] UNCONTACTED_RUN_CLOSE frame={0} run={1} anchor={2} station_mm={3:F3} outer_mm={4:F3} kind={5} governed={6}",
                        loserFrameLabel,
                        String.Join("-", plan.RunStripIndices.Select(x => "S" + x)),
                        plan.AnchorStripIndex,
                        plan.Station * 1000.0,
                        plan.OuterCap * 1000.0,
                        plan.IsBridge ? "BRIDGE" : "TAIL",
                        plan.GovernedByAnchor ? "ANCHOR" : "OUTER"));
                }

                foreach (var emitted in EmitSkinAwareSlices(
                    strip, loserFrameLabel, "STRAIGHT_END_TRIM", false,
                    strip.PhysicalMinV, strip.PhysicalMaxV, plan.Station, 0.0))
                {
                    if (plan.GovernedByAnchor && plan.AnchorStripIndex >= 0)
                    {
                        double primaryEdge = plan.AnchorAtHighV
                            ? loserStrips[plan.AnchorStripIndex].PhysicalMaxV
                            : loserStrips[plan.AnchorStripIndex].PhysicalMinV;
                        emitted.PropagatedFromAnchor = true;
                        emitted.PropagatedAnchorStripIndex = plan.AnchorStripIndex;
                        emitted.PropagatedAnchorEdgeV = primaryEdge;
                        emitted.PropagatedOuterCap = plan.OuterCap;
                        emitted.PropagatedHopDistance = plan.HopDistance;
                        if (plan.SecondaryAnchorStripIndex >= 0)
                        {
                            emitted.PropagatedSecondaryAnchorStripIndex = plan.SecondaryAnchorStripIndex;
                            emitted.PropagatedSecondaryAnchorEdgeV = plan.SecondaryAnchorAtHighV
                                ? loserStrips[plan.SecondaryAnchorStripIndex].PhysicalMaxV
                                : loserStrips[plan.SecondaryAnchorStripIndex].PhysicalMinV;
                        }
                        MarkAnchorSlicesSharedStation(loserSlices, plan.AnchorStripIndex, primaryEdge, plan.Station);
                    }
                    loserSlices.Add(emitted);
                }
            }
        }

        private static string DescribeInterval(LayerInterval interval)
        {
            return String.Format(CultureInfo.InvariantCulture, "{0}[{1:F3}..{2:F3}]x[{3:F3}..{4:F3}]",
                interval.SourceTag, interval.Low * 1000, interval.High * 1000,
                interval.At(interval.Low) * 1000, interval.At(interval.High) * 1000);
        }

        private static bool CandidateLineClearsWinner(
            ISldWorks app, ModelDoc2 assembly, LayerStrip sL,
            double intercept, double slope, double vLo, double vHi,
            Body2 winnerKeptWorld, double fitGap)
        {
            try
            {
                double xAtLo = intercept + slope * vLo;
                double xAtHi = intercept + slope * vHi;
                if (Math.Min(xAtLo, xAtHi) <= sL.ProtectedAxialBound) return false;

                LayerStrip isolated = CloneIsolatedStrip(sL);
                var slices = EmitSkinAwareSlices(isolated, "TEST", "CAND", false, vLo, vHi, intercept, slope).ToList();
                var subPlan = BuildCutPlanWithNormalMaps(app, new[] { isolated }, slices);
                // Build a temporary slab of sL kept material in the joint half [ProtectedAxialBound, High] cut by subPlan:
                double xStart = sL.ProtectedAxialBound;
                var slabPoly = new[]
                {
                    StripNativePoint(sL, xStart, vLo, 0.0),
                    StripNativePoint(sL, sL.High, vLo, 0.0),
                    StripNativePoint(sL, sL.High, vHi, 0.0),
                    StripNativePoint(sL, xStart, vHi, 0.0)
                };
                Body2 slab = AfjTemporaryBoolean.CreatePrism(app, new AfjToolDefinition
                {
                    Polygon = slabPoly,
                    Direction = sL.Normal,
                    Length = sL.Thickness
                });
                var cutRes = AfjTemporaryBoolean.Execute(app, slab, subPlan);
                if (cutRes.Kept.Count == 0) return false;
                var worldKept = AfjJointSolver.World(cutRes.Kept, sL.Transform);
                if (AfjJointSolver.Overlap(worldKept, new[] { winnerKeptWorld }) > 1e-13) return false;
                double d = AfjJointSolver.Gap(assembly, worldKept, new[] { winnerKeptWorld });
                return d >= fitGap - 2e-6;
            }
            catch
            {
                return false;
            }
        }

        private static LayerStrip CloneIsolatedStrip(LayerStrip s)
        {
            return new LayerStrip
            {
                Index = 0,
                A = s.A,
                B = s.B,
                U = s.U,
                Axis = s.Axis,
                Normal = s.Normal,
                SupportSeedNative = s.SupportSeedNative,
                Thickness = s.Thickness,
                DefaultRadius = s.DefaultRadius,
                Length = s.Length,
                PhysicalMinV = s.PhysicalMinV,
                PhysicalMaxV = s.PhysicalMaxV,
                FlatMinV = s.FlatMinV,
                FlatMaxV = s.FlatMaxV,
                Low = s.Low,
                High = s.High,
                ProtectedAxialBound = s.ProtectedAxialBound,
                Outer = s.Outer,
                Inner = s.Inner,
                SourceBody = s.SourceBody,
                Transform = s.Transform,
                WorldMatrix = s.WorldMatrix,
                InverseMatrix = s.InverseMatrix,
                WorldBase = s.WorldBase,
                WorldU = s.WorldU,
                WorldAxis = s.WorldAxis,
                WorldNormal = s.WorldNormal,
                WorldPlanePoint = s.WorldPlanePoint
            };
        }

        private static List<LayerInterval> CollectLoserStripObstacles(
            ISldWorks app, LayerStrip sL, Body2 winnerKeptWorld, Face2[] winnerFaces, double fitGap)
        {
            var intervals = new List<LayerInterval>();

            // Build a swept corridor prism for sL (expanded transversely and through thickness by fitGap)
            // along [ProtectedAxialBound, High + 2*fitGap] in world space and intersect with winnerKeptWorld!
            double corrVLo = sL.PhysicalMinV - fitGap;
            double corrVHi = sL.PhysicalMaxV + fitGap;
            double xLo = sL.ProtectedAxialBound;
            double xHi = sL.High + 2.0 * fitGap;
            if (corrVHi - corrVLo <= 1e-5 || xHi - xLo <= 1e-5)
                return intervals;

            var corrPoly = new[]
            {
                StripNativePoint(sL, xLo, corrVLo, -fitGap),
                StripNativePoint(sL, xHi, corrVLo, -fitGap),
                StripNativePoint(sL, xHi, corrVHi, -fitGap),
                StripNativePoint(sL, xLo, corrVHi, -fitGap)
            };
            Body2 corridorNative = AfjTemporaryBoolean.CreatePrism(app, new AfjToolDefinition
            {
                Polygon = corrPoly,
                Direction = sL.Normal,
                Length = sL.Thickness + 2.0 * fitGap
            });
            Body2 corridorWorld = AfjJointSolver.World(new[] { corridorNative }, sL.Transform)[0];

            int code;
            var hits = AfjTemporaryBoolean.Boolean(
                winnerKeptWorld, corridorWorld, (int)swBodyOperationType_e.SWBODYINTERSECT, out code, "LAYER_CORRIDOR_OBS");

            if (hits.Count == 0 || AfjTemporaryBoolean.Total(hits) <= 1e-13)
                return intervals;

            // Extract every face of the actual 3D obstacle fragments inside sL's corridor!
            foreach (Body2 frag in hits)
            {
                // Project fragment's transverse v-span onto sL:
                double vFragMin = -AfjJointSolver.Projection(frag, LayerMath.Mul(sL.WorldU, -1.0)) - LayerMath.Dot(sL.WorldBase, sL.WorldU);
                double vFragMax = AfjJointSolver.Projection(frag, sL.WorldU) - LayerMath.Dot(sL.WorldBase, sL.WorldU);
                double fragLo = LayerMath.Clamp(vFragMin - fitGap, sL.PhysicalMinV, sL.PhysicalMaxV);
                double fragHi = LayerMath.Clamp(vFragMax + fitGap, sL.PhysicalMinV, sL.PhysicalMaxV);
                if (fragHi - fragLo <= 1e-6) continue;

                // This fragment is the real obstacle within a clearance-expanded strip corridor.
                // A cutoff at or before its first axial station minus the fit gap is safe
                // even when the fragment's supporting plane extends much farther back.
                double minFragX = -AfjJointSolver.Projection(frag, LayerMath.Mul(sL.WorldAxis, -1.0)) - LayerMath.Dot(sL.WorldBase, sL.WorldAxis);
                double finiteLowerBound = minFragX - fitGap;
                if (finiteLowerBound >= sL.High - Eps) continue;

                bool addedAnalyticalFace = false;
                foreach (Face2 f in ArrayOf(frag.GetFaces()).OfType<Face2>())
                {
                    Surface surf = f.GetSurface() as Surface;
                    if (surf == null) continue;
                    if (!surf.IsPlane())
                    {
                        // Every non-planar face on frag = winnerKeptWorld ∩ corridorWorld originates from
                        // winnerKeptWorld (corridorWorld is a planar prism). Record its local transverse
                        // clearance interval so recessed planar faces behind a bend can never clip into it.
                        double bMinU, bMaxU, bMinX;
                        if (TryGetFaceBounds(f, sL.WorldU, sL.WorldAxis, out bMinU, out bMaxU, out bMinX))
                        {
                            double bvLo = LayerMath.Clamp(bMinU - LayerMath.Dot(sL.WorldBase, sL.WorldU) - fitGap, sL.PhysicalMinV, sL.PhysicalMaxV);
                            double bvHi = LayerMath.Clamp(bMaxU - LayerMath.Dot(sL.WorldBase, sL.WorldU) + fitGap, sL.PhysicalMinV, sL.PhysicalMaxV);
                            double bCutX = (bMinX - LayerMath.Dot(sL.WorldBase, sL.WorldAxis)) - fitGap;
                            if (bvHi - bvLo > 1e-6 && bCutX < sL.High - 1e-6)
                            {
                                intervals.Add(new LayerInterval
                                {
                                    Low = bvLo,
                                    High = bvHi,
                                    Intercept = bCutX,
                                    Slope = 0.0,
                                    SourceTag = "WINNER_BEND_FACE"
                                });
                                addedAnalyticalFace = true;
                            }
                        }
                        continue;
                    }
                    double[] pp = surf.PlaneParams as double[];
                    if (pp == null || pp.Length < 6) continue;
                    double[] rawN = LayerMath.Unit(new[] { pp[0], pp[1], pp[2] });
                    double[] p0 = new[] { pp[3], pp[4], pp[5] };

                    // Keep only faces originating from winnerKeptWorld (not artificial corridor cut caps!).
                    bool fromWinner = winnerFaces.Any(wf =>
                    {
                        Surface ws = wf.GetSurface() as Surface;
                        if (ws == null || !ws.IsPlane()) return false;
                        double[] wp = ws.PlaneParams as double[];
                        if (wp == null || wp.Length < 6) return false;
                        double[] wn = LayerMath.Unit(new[] { wp[0], wp[1], wp[2] });
                        if (Math.Abs(LayerMath.Dot(wn, rawN)) < 0.99999) return false;
                        return Math.Abs(LayerMath.Dot(LayerMath.Sub(new[] { wp[3], wp[4], wp[5] }, p0), rawN)) <= 2e-6;
                    });
                    if (!fromWinner) continue;

                    // Keep every Winner planar face whose true outward B-rep normal faces incoming Loser
                    // (-sL.WorldAxis), including walls recessed behind protruding lips/flanges on non-convex
                    // fragments. SimplifyIntervalsRuleA3's lower envelope governs which front face wins at each v.
                    double[] outwardN = LayerMath.ResolveOutwardFaceNormal(rawN, f.Normal as double[], f.FaceInSurfaceSense());
                    double[] nTowardLoser;
                    if (!LayerMath.IsFrontFacingObstaclePlane(outwardN, sL.WorldAxis, out nTowardLoser))
                        continue;

                    // Transverse and axial bounds of THIS specific face f on sL (prevents a narrow
                    // grazing cut-end face on a recessed step from extrapolating back to an earlier step's bound):
                    double fMinU, fMaxU, fMinX;
                    if (!TryGetFaceBounds(f, sL.WorldU, sL.WorldAxis, out fMinU, out fMaxU, out fMinX))
                        continue;
                    double vLo = LayerMath.Clamp(fMinU - LayerMath.Dot(sL.WorldBase, sL.WorldU) - fitGap, sL.PhysicalMinV, sL.PhysicalMaxV);
                    double vHi = LayerMath.Clamp(fMaxU - LayerMath.Dot(sL.WorldBase, sL.WorldU) + fitGap, sL.PhysicalMinV, sL.PhysicalMaxV);
                    if (vHi - vLo <= 1e-6) continue;
                    double faceLowerBound = Math.Max(
                        finiteLowerBound,
                        (fMinX - LayerMath.Dot(sL.WorldBase, sL.WorldAxis)) - fitGap);

                    double a, b;
                    if (LayerMath.SolveLoserPlaneClearance(
                        sL.WorldBase, sL.WorldAxis, sL.WorldU, sL.WorldNormal, sL.Thickness,
                        p0, nTowardLoser, fitGap, out a, out b))
                    {
                        double clipLo, clipHi;
                        if (ClipIntervalBelowAxialBound(vLo, vHi, a, b, sL.High - 1e-6, out clipLo, out clipHi))
                        {
                            AddFinitePlaneIntervals(intervals, clipLo, clipHi, a, b, faceLowerBound, sL.Index);
                            addedAnalyticalFace = true;
                        }
                    }
                }

                // If obstacle is purely a cylindrical bend / corner edge with no qualifying front planar face,
                // add exact straight clearance minFragX - fitGap over [fragLo, fragHi].
                if (!addedAnalyticalFace && finiteLowerBound < sL.High - 1e-6)
                {
                    intervals.Add(new LayerInterval
                    {
                        Low = fragLo,
                        High = fragHi,
                        Intercept = finiteLowerBound,
                        Slope = 0.0,
                        SourceTag = "WINNER_BEND_OR_EDGE"
                    });
                }
            }

            return intervals;
        }

        private static bool TryGetFaceBounds(Face2 face, double[] dirU, double[] dirAxis,
            out double minU, out double maxU, out double minX)
        {
            minU = double.PositiveInfinity;
            maxU = double.NegativeInfinity;
            minX = double.PositiveInfinity;
            if (face == null) return false;

            try
            {
                Body2 sheet = face.CreateSheetBody() as Body2;
                if (sheet != null)
                {
                    double u0 = -AfjJointSolver.Projection(sheet, LayerMath.Mul(dirU, -1.0));
                    double u1 = AfjJointSolver.Projection(sheet, dirU);
                    double x0 = -AfjJointSolver.Projection(sheet, LayerMath.Mul(dirAxis, -1.0));
                    if (LayerMath.Finite(u0) && LayerMath.Finite(u1) && LayerMath.Finite(x0) && u1 >= u0 - 1e-9)
                    {
                        minU = u0;
                        maxU = u1;
                        minX = x0;
                        return true;
                    }
                }
            }
            catch
            {
            }

            double dummyMaxX;
            ProjectFaceRange(face, dirU, out minU, out maxU);
            ProjectFaceRange(face, dirAxis, out minX, out dummyMaxX);
            return LayerMath.Finite(minU) && LayerMath.Finite(maxU) && LayerMath.Finite(minX) && maxU >= minU - 1e-9;
        }

        private static void AddFinitePlaneIntervals(List<LayerInterval> intervals, double low, double high,
            double intercept, double slope, double finiteLowerBound, int stripIndex)
        {
            double xLow = intercept + slope * low;
            double xHigh = intercept + slope * high;
            if (Math.Min(xLow, xHigh) >= finiteLowerBound - Eps)
            {
                intervals.Add(new LayerInterval
                {
                    Low = low, High = high, Intercept = intercept, Slope = slope, SourceTag = "WINNER_PLANE"
                });
                return;
            }

            double contactLow = low;
            double contactHigh = high;
            double finiteLow = low;
            double finiteHigh = high;
            if (Math.Max(xLow, xHigh) > finiteLowerBound)
            {
                double crossing = LayerMath.Clamp((finiteLowerBound - intercept) / slope, low, high);
                if (xLow < xHigh) { finiteHigh = crossing; contactLow = crossing; }
                else { finiteLow = crossing; contactHigh = crossing; }
                if (contactHigh - contactLow > Eps)
                    intervals.Add(new LayerInterval
                    {
                        Low = contactLow, High = contactHigh, Intercept = intercept, Slope = slope, SourceTag = "WINNER_PLANE"
                    });
            }

            if (finiteHigh - finiteLow > Eps)
                intervals.Add(new LayerInterval
                {
                    Low = finiteLow, High = finiteHigh, Intercept = finiteLowerBound, SourceTag = "WINNER_FINITE_FACE"
                });
            Trace.WriteLine(String.Format(CultureInfo.InvariantCulture,
                "[AFJ-LAYER] FINITE_FACE_LIMIT strip={0} extrapolated_mm={1:F3} contact_start_mm={2:F3}",
                stripIndex, Math.Min(xLow, xHigh) * 1000, finiteLowerBound * 1000));
        }

        internal static bool ClipIntervalBelowAxialBound(
            double vLo, double vHi, double intercept, double slope, double maxAxialX,
            out double clipLo, out double clipHi)
        {
            clipLo = vLo;
            clipHi = vHi;
            if (vHi - vLo <= 1e-6) return false;

            double xLo = intercept + slope * vLo;
            double xHi = intercept + slope * vHi;
            if (xLo > maxAxialX && xHi > maxAxialX) return false;
            if (xLo <= maxAxialX && xHi <= maxAxialX) return true;

            if (Math.Abs(slope) > 1e-12)
            {
                double vCross = (maxAxialX - intercept) / slope;
                if (slope > 0)
                    clipHi = Math.Min(vHi, vCross);
                else
                    clipLo = Math.Max(vLo, vCross);
            }
            return clipHi - clipLo > 1e-6;
        }

        internal static AfjJointSolution Solve(
            ISldWorks sw, ModelDoc2 assembly, Component2 ca, Component2 cb, int equalLengthCoverChoice = 0)
        {
            ModelDoc2 pa, pb;
            MathTransform ta, tb;
            Body2 bodyA = AfjJointSolver.NativeBody(ca, out pa, out ta);
            Body2 bodyB = AfjJointSolver.NativeBody(cb, out pb, out tb);

            double tA, rA, tB, rB;
            double[] rawAxisANative = ExtractNativeAxisAndSheetParams(pa, bodyA, out tA, out rA);
            double[] rawAxisBNative = ExtractNativeAxisAndSheetParams(pb, bodyB, out tB, out rB);

            double lenA = AfjJointSolver.Length(bodyA, rawAxisANative);
            double lenB = AfjJointSolver.Length(bodyB, rawAxisBNative);
            bool equalLengths;
            bool coverA = AfjJointSolver.ResolveCoverPolicy(lenA, lenB, equalLengthCoverChoice, out equalLengths);

            double[] rawAxisAWorld = TransformVector(rawAxisANative, (double[])ta.ArrayData);
            double[] rawAxisBWorld = TransformVector(rawAxisBNative, (double[])tb.ArrayData);

            double[] outAWorld, outBWorld, jointAnchorWorld;
            ResolveJointEnds(sw, assembly, ca, bodyA, ta, rawAxisAWorld, cb, bodyB, tb, rawAxisBWorld,
                out outAWorld, out outBWorld, out jointAnchorWorld);

            double interiorDeg = LayerMath.ComputeInteriorAngleDegrees(outAWorld, outBWorld);
            string angleClass = LayerMath.ClassifyInteriorAngle(interiorDeg);
            Need(LayerMath.Norm(LayerMath.Cross(outAWorld, outBWorld)) > 1e-5,
                "the frame axes are too close to parallel to locate a stable corner seam");

            LayerStrip[] stripsA = ExtractLayerGraph(pa, bodyA, ta, outAWorld, jointAnchorWorld);
            LayerStrip[] stripsB = ExtractLayerGraph(pb, bodyB, tb, outBWorld, jointAnchorWorld);

            LayerStrip[] winnerStrips = coverA ? stripsA : stripsB;
            LayerStrip[] loserStrips = coverA ? stripsB : stripsA;
            string winnerLabel = coverA ? "A" : "B";
            string loserLabel = coverA ? "B" : "A";
            Body2 winnerBody = coverA ? bodyA : bodyB;
            Body2 loserBody = coverA ? bodyB : bodyA;
            MathTransform winnerTransform = coverA ? ta : tb;
            MathTransform loserTransform = coverA ? tb : ta;

            double fitGap = AfjManufacturingConventions.AssemblyFitGap;

            // PASS 1: Plan Winner ("Thanh Che") cuts (Rules A1 & A2).
            var miterPairs = FindInternalCoplanarMiterPairs(winnerStrips, loserStrips, fitGap);
            var miterWinnerIndices = new HashSet<int>(miterPairs.Select(p => p.WinnerStrip.Index));
            var miterBranchCaps = ComputeMiterBranchCaps(winnerStrips, miterPairs, miterWinnerIndices);
            var winnerSlices = new List<LayerSliceSpec>();
            var secondStep = FindSecondStepButt(miterPairs, fitGap);
            var joiningMiters = miterPairs;
            if (secondStep != null)
            {
                miterBranchCaps[secondStep.ReturnWall.Index] = secondStep.ReturnWallStation;
                miterBranchCaps[secondStep.EndWall.Index] = secondStep.EndWallStation;
                joiningMiters = miterPairs.Where(pair => pair != secondStep.ShelfPair).ToList();
            }

            foreach (var mp in joiningMiters)
            {
                if (mp.HasButtClosureW)
                {
                    double miterLo = mp.FarAtHighW ? mp.SplitVW : mp.WinnerStrip.PhysicalMinV;
                    double miterHi = mp.FarAtHighW ? mp.WinnerStrip.PhysicalMaxV : mp.SplitVW;
                    double buttLo = mp.FarAtHighW ? mp.WinnerStrip.PhysicalMinV : mp.SplitVW;
                    double buttHi = mp.FarAtHighW ? mp.SplitVW : mp.WinnerStrip.PhysicalMaxV;
                    winnerSlices.AddRange(EmitSkinAwareSlices(
                        mp.WinnerStrip, winnerLabel, "MITER_WEB", true,
                        miterLo, miterHi, mp.InterceptW, mp.SlopeW));
                    winnerSlices.AddRange(EmitSkinAwareSlices(
                        mp.WinnerStrip, winnerLabel, "MITER_BUTT_CLOSE", false,
                        buttLo, buttHi, mp.ButtInterceptW, mp.ButtSlopeW));
                }
                else
                {
                    winnerSlices.AddRange(EmitSkinAwareSlices(
                        mp.WinnerStrip, winnerLabel, "MITER_WEB", true,
                        mp.WinnerStrip.PhysicalMinV, mp.WinnerStrip.PhysicalMaxV, mp.InterceptW, mp.SlopeW));
                }
            }

            if (secondStep != null)
            {
                var shelf = secondStep.ShelfPair.WinnerStrip;
                var returnCut = secondStep.ReturnCut;
                var endCut = secondStep.EndCut;
                var stepSlices = EmitSkinAwareSlices(shelf, winnerLabel, "SECOND_STEP_RETURN", false,
                    returnCut.Low, returnCut.High, returnCut.Intercept, returnCut.Slope)
                    .Concat(EmitSkinAwareSlices(shelf, winnerLabel, "SECOND_STEP_END", false,
                        endCut.Low, endCut.High, endCut.Intercept, endCut.Slope));
                foreach (var slice in stepSlices)
                {
                    slice.SharesStepStation = true;
                    winnerSlices.Add(slice);
                }
                Trace.WriteLine("[AFJ-LAYER] SECOND_STEP_BUTT " + winnerLabel + ":S" + shelf.Index +
                    " return=" + DescribeInterval(returnCut) + " end=" + DescribeInterval(endCut) +
                    " split_v_mm=" + (secondStep.SplitV * 1000).ToString("F3", CultureInfo.InvariantCulture));
            }

            foreach (var ws in winnerStrips)
            {
                if (miterWinnerIndices.Contains(ws.Index)) continue;
                List<LayerSliceSpec> specializedSlices;
                if (TryPlanUnequalOrSteppedWinnerStrip(
                    ws, winnerStrips, loserStrips, miterPairs, miterWinnerIndices, fitGap, winnerLabel, out specializedSlices))
                {
                    winnerSlices.AddRange(specializedSlices);
                    continue;
                }
                double capVal;
                double? branchCap = miterBranchCaps.TryGetValue(ws.Index, out capVal) ? (double?)capVal : null;
                double? trimX = ComputeWinnerOverhangTrimStation(ws, loserStrips, branchCap);
                if (trimX.HasValue)
                {
                    winnerSlices.AddRange(EmitSkinAwareSlices(
                        ws, winnerLabel, "STRAIGHT_END_TRIM", false,
                        ws.PhysicalMinV, ws.PhysicalMaxV, trimX.Value, 0.0));
                }
            }

            var seat = FindCornerSeat(sw, assembly, ca, cb, joiningMiters, fitGap);
            if (seat != null) ReplaceWithSeatCuts(winnerStrips,winnerSlices,seat.Cover,seat.Component,winnerLabel);
            AfjCutPlan planWinner;
            List<Body2> winnerPrefixBodies;
            List<List<Body2>> winnerStepRemoved;
            AfjBooleanResult resWinner = ExecuteAndFilterActiveSlices(
                sw, winnerBody, winnerStrips, ref winnerSlices, out planWinner,
                out winnerPrefixBodies, out winnerStepRemoved);
            Need(resWinner.Kept.Count == 1, "Winner Frame must remain one connected solid");
            PruneRedundantOffFaceSlices(
                sw, winnerStrips, ref winnerSlices, winnerBody, "WINNER_" + winnerLabel,
                ref planWinner, ref resWinner, ref winnerPrefixBodies, ref winnerStepRemoved);
            StabilizeMultiSliceAnchoringAndSeams(
                sw, winnerBody, winnerStrips, ref winnerSlices, ref planWinner, ref resWinner,
                "WINNER_" + winnerLabel);
            Body2 winnerKeptWorld = AfjJointSolver.World(resWinner.Kept, winnerTransform)[0];

            Trace.WriteLine("[AFJ-LAYER] PASS1_WINNER frame=" + winnerLabel +
                " angle_deg=" + interiorDeg.ToString("0.###", CultureInfo.InvariantCulture) +
                " class=" + angleClass +
                " miter_pairs=" + joiningMiters.Count +
                " slices=" + String.Join(",", winnerSlices.Select(s => s.EvidenceId + "[" + (s.LowV * 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + ".." + (s.HighV * 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + "]")));

            // PASS 2: Plan Loser ("Thanh Bi Che") cuts layer-by-layer against Winner's kept 3D solid (Rules A2 & A3).
            HashSet<int> uncontactedLoserStrips;
            List<LayerSliceSpec> loserSlices = PlanLoserLayersAgainstWinner(
                sw, assembly, loserStrips, loserLabel, loserBody, loserTransform,
                winnerKeptWorld, joiningMiters, fitGap, out uncontactedLoserStrips);
            if (secondStep != null)
            {
                var wall = secondStep.OpposingEndWall;
                foreach (var slice in loserSlices.Where(slice => slice.StripIndex == wall.Index &&
                    slice.HighV - slice.LowV >= 3 * wall.Thickness))
                    slice.FollowsStepBlockingFace = true;
            }

            if (seat != null) ReplaceWithSeatCuts(loserStrips,loserSlices,seat.Recess,seat.Component,loserLabel);
            CloseUncontactedLoserRuns(loserStrips, loserLabel, winnerKeptWorld, joiningMiters, uncontactedLoserStrips, loserSlices, fitGap);
            AfjCutPlan planLoser;
            List<Body2> loserPrefixBodies;
            List<List<Body2>> loserStepRemoved;
            AfjBooleanResult resLoser = ExecuteAndFilterActiveSlices(
                sw, loserBody, loserStrips, ref loserSlices, out planLoser,
                out loserPrefixBodies, out loserStepRemoved);
            Need(resLoser.Kept.Count == 1, "Loser Frame must remain one connected solid");

            Trace.WriteLine("[AFJ-LAYER] PASS2_LOSER frame=" + loserLabel +
                " slices=" + String.Join(",", loserSlices.Select(s => s.EvidenceId + "[" + (s.LowV * 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + ".." + (s.HighV * 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + "]")));

            Need(winnerSlices.Count + loserSlices.Count > 0, "no positive sheet-metal cut required at this joint");

            // Exact B-rep Interference & 0.10 mm Fit-Gap Verification (+ single exact micro-calibration if 3D bend curvature creates sub-0.1mm clearance):
            var worldWinnerList = new List<Body2> { winnerKeptWorld };
            var worldLoserList = AfjJointSolver.World(resLoser.Kept, loserTransform);
            double overlap = AfjJointSolver.Overlap(worldWinnerList, worldLoserList);
            double gap = overlap > 1e-12 ? 0.0 : AfjJointSolver.Gap(assembly, worldWinnerList, worldLoserList);

            if (overlap > 1e-12 || Math.Abs(gap - fitGap) > 8e-7)
            {
                // Calibrate non-miter Loser slices along -axisL if 3D bend/corner geometry caused residual overlap or gap != 0.10 mm:
                CalibrateLoserClearanceIfNeeded(
                    sw, assembly, loserStrips, ref loserSlices, loserBody, loserTransform,
                    winnerKeptWorld, fitGap, ref planLoser, ref resLoser,
                    ref loserPrefixBodies, ref loserStepRemoved, ref overlap, ref gap);
            }

            // Stage 2: Prune strictly off-face bend slivers whose removal changes the 3D body within
            // VerifyBodyMatchesPreview tolerance while preserving exact zero interference and 0.1000 mm gap.
            PruneRedundantOffFaceSlices(
                sw, loserStrips, ref loserSlices, loserBody, "LOSER_" + loserLabel,
                ref planLoser, ref resLoser, ref loserPrefixBodies, ref loserStepRemoved,
                assembly, loserTransform, winnerKeptWorld, fitGap, ref overlap, ref gap);

            // Stage 3: Anchor any surviving narrow/off-face slices onto their strip's flat face and eliminate
            // zero-thickness coplanar vertical seams between adjacent slices on the same strip (lossless, verified).
            StabilizeMultiSliceAnchoringAndSeams(
                sw, loserBody, loserStrips, ref loserSlices, ref planLoser, ref resLoser,
                "LOSER_" + loserLabel, assembly, loserTransform, winnerKeptWorld, fitGap, ref overlap, ref gap);

            Need(resWinner.Kept.Count == 1 && resLoser.Kept.Count == 1, "each Frame must remain one connected solid");
            Need(overlap <= 1e-12, "remaining solids interfere (overlap_m3=" + overlap.ToString("R", CultureInfo.InvariantCulture) + ")");
            Need(Math.Abs(gap - fitGap) <= 1e-6,
                "exact minimum assembly clearance is " + (gap * 1000.0).ToString("0.####", CultureInfo.InvariantCulture) + " mm (expected 0.1000 mm)");
            if (seat != null)
            {
                foreach (var member in new[] {winnerKeptWorld,AfjJointSolver.World(resLoser.Kept,loserTransform)[0]})
                {
                    double clash=AfjJointSolver.Overlap(new[]{member},new[]{seat.World});
                    double clearance=AfjJointSolver.Gap(assembly,new[]{member},new[]{seat.World});
                    Trace.WriteLine("[AFJ-LAYER] SUPPORT_RESULT overlap_mm3="+clash*1e9+" gap_mm="+clearance*1000);
                    Need(clash<=1e-12 && clearance>1e-6,"interference with corner support");
                }
            }
            AssertSlicesMatchPlan(winnerSlices, planWinner, "WINNER_" + winnerLabel);
            AssertSlicesMatchPlan(loserSlices, planLoser, "LOSER_" + loserLabel);

            double beforeOverlap = AfjJointSolver.Overlap(
                AfjJointSolver.World(new[] { bodyA }, ta),
                AfjJointSolver.World(new[] { bodyB }, tb));

            var jointPlan = new AfjJointPlan
            {
                RuleId = RuleId,
                A = coverA ? planWinner : planLoser,
                B = coverA ? planLoser : planWinner
            };

            var ctx = new LayerPlanContext
            {
                StripsA = stripsA,
                StripsB = stripsB,
                InteriorAngleDegrees = interiorDeg,
                AngleClass = angleClass
            };
            ctx.SlicesA.AddRange(coverA ? winnerSlices : loserSlices);
            ctx.SlicesB.AddRange(coverA ? loserSlices : winnerSlices);
            PlanRegistry.Add(jointPlan, ctx);

            double[] depthWorld = LayerMath.Unit(LayerMath.Cross(outAWorld, outBWorld));
            var holderWinner = BuildPreviewSectionHolder(coverA ? stripsA : stripsB);
            var holderLoser = BuildPreviewSectionHolder(coverA ? stripsB : stripsA);

            var parametricIntent = new AfjParametricPlan
            {
                Plan = jointPlan,
                MeasuredContactOnly = true,
                GeneralFoldFootprint = true,
                Winner = holderWinner,
                Loser = holderLoser,
                OutWinner = coverA ? outAWorld : outBWorld,
                OutLoser = coverA ? outBWorld : outAWorld,
                JointOrigin = jointAnchorWorld,
                Depth = depthWorld,
                Derivation = "LAYER_BY_LAYER_NORMAL_BLIND: angle=" + interiorDeg.ToString("0.##", CultureInfo.InvariantCulture) +
                             " deg (" + angleClass + "); Winner straight 90-deg walls + Web miter; Loser per-layer 0.10mm fit",
                CoverageWarning = String.Format(
                    CultureInfo.InvariantCulture,
                    "Góc trong {0:0.##}° ({1}). Cắt từng lớp ({2} lớp A / {3} lớp B). Frame ngắn ưu tiên che. Chưa đo độ che kín trên toàn bộ mép giao.",
                    interiorDeg,
                    angleClass == "ACUTE" ? "Góc nhọn" : (angleClass == "OBTUSE" ? "Góc tù" : "Góc vuông"),
                    stripsA.Length,
                    stripsB.Length)
            };

            Trace.WriteLine("[AFJ-LAYER] SOLVED angle_deg=" + interiorDeg.ToString("0.###", CultureInfo.InvariantCulture) +
                " class=" + angleClass + " cover=" + (coverA ? "A" : "B") +
                " stripsA=" + stripsA.Length + " stripsB=" + stripsB.Length +
                " cutsA=" + jointPlan.A.Operations.Count + " cutsB=" + jointPlan.B.Operations.Count +
                " gap_mm=" + (gap * 1000.0).ToString("0.#####", CultureInfo.InvariantCulture));

            return new AfjJointSolution
            {
                Plan = jointPlan,
                ReviewedIntent = parametricIntent,
                A = coverA ? resWinner : resLoser,
                B = coverA ? resLoser : resWinner,
                PartA = pa,
                PartB = pb,
                TransformA = ta,
                TransformB = tb,
                BeforeOverlap = beforeOverlap,
                AfterOverlap = overlap,
                AfterGap = gap,
                LengthA = lenA,
                LengthB = lenB,
                CoverA = coverA,
                EqualActualLengths = equalLengths,
                EqualLengthCoverChoice = equalLengths ? equalLengthCoverChoice : 0,
                CoverageWarning = parametricIntent.CoverageWarning,
                CoverageMeasurementStatus = "LAYER_SOLVER_VERIFIED_GAP_AND_NONINTERFERENCE"
            };
        }

        private static AfjUSection BuildPreviewSectionHolder(LayerStrip[] strips)
        {
            var first = strips[0];
            return new AfjUSection
            {
                Origin = first.WorldPlanePoint,
                Axis = first.WorldAxis,
                WidthDirection = first.WorldU,
                DepthDirection = first.WorldNormal,
                Thickness = first.Thickness,
                Radius = first.DefaultRadius,
                GeneralFoldCertified = true,
                NearPath = new double[0][],
                FarPath = new double[0][]
            };
        }

        private static void AssertSlicesMatchPlan(List<LayerSliceSpec> slices, AfjCutPlan plan, string label)
        {
            Need(slices != null && plan != null && slices.Count == plan.Operations.Count,
                label + " slice/operation count mismatch (" +
                (slices == null ? -1 : slices.Count) + " vs " +
                (plan == null ? -1 : plan.Operations.Count) + ")");
            for (int i = 0; i < slices.Count; i++)
            {
                Need(string.Equals(slices[i].EvidenceId, plan.Operations[i].EvidenceId, StringComparison.Ordinal),
                    label + " slice/operation EvidenceId mismatch at index " + i + ": " +
                    slices[i].EvidenceId + " vs " + plan.Operations[i].EvidenceId);
            }
        }

        internal static void SyncPropagatedLoserSlices(
            LayerStrip[] loserStrips, List<LayerSliceSpec> loserSlices,
            Dictionary<LayerSliceSpec, double> overlapBefore = null,
            LayerSliceSpec skipSingleSlice = null)
        {
            if (loserStrips == null || loserSlices == null) return;
            foreach (var sl in loserSlices)
            {
                if (sl == null || !sl.PropagatedFromAnchor || sl.PropagatedAnchorStripIndex < 0) continue;
                if (skipSingleSlice != null && ReferenceEquals(sl, skipSingleSlice))
                {
                    sl.PropagatedFromAnchor = false;
                    continue;
                }

                double? pVal = FindSliceStationAtEdge(loserSlices, sl.PropagatedAnchorStripIndex, sl.PropagatedAnchorEdgeV);
                double? sVal = sl.PropagatedSecondaryAnchorStripIndex >= 0
                    ? FindSliceStationAtEdge(loserSlices, sl.PropagatedSecondaryAnchorStripIndex, sl.PropagatedSecondaryAnchorEdgeV)
                    : null;

                if (!pVal.HasValue && !sVal.HasValue)
                {
                    sl.PropagatedFromAnchor = false;
                    continue;
                }

                if (sVal.HasValue && (!pVal.HasValue || sVal.Value < pVal.Value - Eps))
                {
                    int oldIdx = sl.PropagatedAnchorStripIndex;
                    double oldEdge = sl.PropagatedAnchorEdgeV;
                    sl.PropagatedAnchorStripIndex = sl.PropagatedSecondaryAnchorStripIndex;
                    sl.PropagatedAnchorEdgeV = sl.PropagatedSecondaryAnchorEdgeV;
                    if (pVal.HasValue)
                    {
                        sl.PropagatedSecondaryAnchorStripIndex = oldIdx;
                        sl.PropagatedSecondaryAnchorEdgeV = oldEdge;
                    }
                    else
                    {
                        sl.PropagatedSecondaryAnchorStripIndex = -1;
                        sl.PropagatedSecondaryAnchorEdgeV = double.NaN;
                    }
                    pVal = sVal;
                    MarkAnchorSlicesSharedStation(loserSlices, sl.PropagatedAnchorStripIndex, sl.PropagatedAnchorEdgeV, pVal.Value);
                }

                double targetAnchor = pVal.Value;
                double target = Math.Min(sl.PropagatedOuterCap, targetAnchor);
                if (!LayerMath.Finite(target))
                {
                    sl.PropagatedFromAnchor = false;
                    continue;
                }

                double beforeX;
                if (overlapBefore != null && overlapBefore.TryGetValue(sl, out beforeX) &&
                    sl.Intercept < beforeX - Eps && sl.Intercept < target - Eps)
                {
                    sl.PropagatedFromAnchor = false;
                    continue;
                }

                if (Math.Abs(target - sl.Intercept) > Eps)
                    ShiftSliceIntercept(loserStrips[sl.StripIndex], sl, target - sl.Intercept);

                if (Math.Abs(sl.Intercept - targetAnchor) > Eps)
                    sl.PropagatedFromAnchor = false;
            }
        }

        private static void CalibrateLoserClearanceIfNeeded(
            ISldWorks sw, ModelDoc2 assembly, LayerStrip[] loserStrips, ref List<LayerSliceSpec> loserSlices,
            Body2 loserBody, MathTransform loserTransform, Body2 winnerKeptWorld, double fitGap,
            ref AfjCutPlan planLoser, ref AfjBooleanResult resLoser,
            ref List<Body2> prefixBodies, ref List<List<Body2>> stepRemoved,
            ref double overlap, ref double gap)
        {
            // Up to 3 analytical Newton/secant iterations on the governing non-miter slice(s) if 3D bend corners
            // cause small clearance error or corner touch.
            for (int iter = 0; iter < 3; iter++)
            {
                var worldLoser = AfjJointSolver.World(resLoser.Kept, loserTransform);
                overlap = AfjJointSolver.Overlap(new[] { winnerKeptWorld }, worldLoser);
                if (overlap > 1e-12)
                {
                    // Find which strip(s) of Loser intersect winnerKeptWorld and push ONLY those slice(s) back:
                    int code;
                    var frags = AfjTemporaryBoolean.Boolean(
                        worldLoser[0], winnerKeptWorld, (int)swBodyOperationType_e.SWBODYINTERSECT, out code, "LAYER_CALIBRATE_OVERLAP");
                    var overlapBefore = new Dictionary<LayerSliceSpec, double>();
                    foreach (var s in loserSlices)
                    {
                        if (s != null && s.PropagatedFromAnchor)
                            overlapBefore[s] = s.Intercept;
                    }
                    ApplyTargetedOverlapShift(loserStrips, loserSlices, frags, fitGap);
                    SyncPropagatedLoserSlices(loserStrips, loserSlices, overlapBefore, null);
                }
                else
                {
                    object pW, pL;
                    gap = assembly.ClosestDistance(winnerKeptWorld, worldLoser[0], out pW, out pL);
                    if (Math.Abs(gap - fitGap) <= 8e-7) return;

                    double[] qL = pL as double[];
                    double[] qW = pW as double[];
                    if (qL == null || qW == null || qL.Length < 3 || qW.Length < 3) return;

                    // If gap < fitGap, push back only the slice closest to qL; if gap > fitGap (no miter present), advance closest slice slightly.
                    double[] qLNative = TransformPoint(qL.Take(3).ToArray(), loserStrips[0].InverseMatrix);
                    LayerSliceSpec targetSlice = FindClosestSliceToPoint(loserStrips, loserSlices, qLNative);
                    if (targetSlice == null || targetSlice.IsMiter) return;

                    double[] deltaVec = LayerMath.Sub(qW.Take(3).ToArray(), qL.Take(3).ToArray());
                    double cosAxis = Math.Abs(LayerMath.Dot(
                        LayerMath.Norm(deltaVec) > 1e-9 ? LayerMath.Unit(deltaVec) : loserStrips[0].WorldAxis,
                        loserStrips[0].WorldAxis));
                    if (cosAxis < 0.2) cosAxis = 1.0;
                    double deltaX = (gap - fitGap) / cosAxis;
                    ShiftSliceIntercept(loserStrips[targetSlice.StripIndex], targetSlice, deltaX);
                    SyncPropagatedLoserSlices(loserStrips, loserSlices, null, targetSlice.PropagatedFromAnchor ? targetSlice : null);
                }

                resLoser = ExecuteAndFilterActiveSlices(
                    sw, loserBody, loserStrips, ref loserSlices, out planLoser,
                    out prefixBodies, out stepRemoved);
                if (resLoser.Kept.Count != 1) return;
                var updatedWorld = AfjJointSolver.World(resLoser.Kept, loserTransform);
                overlap = AfjJointSolver.Overlap(new[] { winnerKeptWorld }, updatedWorld);
                gap = overlap > 1e-12 ? 0.0 : AfjJointSolver.Gap(assembly, new[] { winnerKeptWorld }, updatedWorld);
                if (overlap <= 1e-12 && Math.Abs(gap - fitGap) <= 8e-7) return;
            }
        }

        /// <summary>
        /// Executes each planned layer slice sequentially on a temporary copy of sourceBody and prunes any non-intersecting
        /// (zero-volume) slice so native SolidWorks FeatureCut4 never receives an air cut.
        /// </summary>
        private static AfjBooleanResult ExecuteAndFilterActiveSlices(
            ISldWorks sw, Body2 sourceBody, LayerStrip[] strips,
            ref List<LayerSliceSpec> slices, out AfjCutPlan activePlan)
        {
            List<Body2> unusedPrefix;
            List<List<Body2>> unusedRemoved;
            return ExecuteAndFilterActiveSlices(
                sw, sourceBody, strips, ref slices, out activePlan,
                out unusedPrefix, out unusedRemoved, false);
        }

        private static AfjBooleanResult ExecuteAndFilterActiveSlices(
            ISldWorks sw, Body2 sourceBody, LayerStrip[] strips,
            ref List<LayerSliceSpec> slices, out AfjCutPlan activePlan,
            out List<Body2> prefixBodiesBeforeStep, out List<List<Body2>> removedPerStep,
            bool capturePrefix = true)
        {
            AfjCutPlan rawPlan = BuildCutPlanWithNormalMaps(sw, strips, slices);
            activePlan = new AfjCutPlan();
            prefixBodiesBeforeStep = capturePrefix ? new List<Body2>() : null;
            removedPerStep = capturePrefix ? new List<List<Body2>>() : null;
            var activeSlices = new List<LayerSliceSpec>();

            var finalResult = new AfjBooleanResult
            {
                BeforeVolume = AfjTemporaryBoolean.Volume(sourceBody)
            };

            Body2 running = AfjTemporaryBoolean.Copy(sourceBody);
            for (int i = 0; i < slices.Count && i < rawPlan.Operations.Count; i++)
            {
                Body2 beforeStepCopy = capturePrefix ? AfjTemporaryBoolean.Copy(running) : null;
                var singlePlan = new AfjCutPlan();
                singlePlan.Operations.Add(rawPlan.Operations[i]);
                AfjBooleanResult stepRes = AfjTemporaryBoolean.Execute(sw, running, singlePlan);
                double removedVol = AfjTemporaryBoolean.Total(stepRes.Removed);
                slices[i].LastSimulatedRemovedVolume = removedVol;
                if (removedVol <= 1e-12)
                {
                    Trace.WriteLine("[AFJ-LAYER] PRUNED_ZERO_SLICE " + slices[i].EvidenceId);
                    continue;
                }
                Need(stepRes.Kept.Count == 1, "layer slice split Frame into disconnected pieces: " + slices[i].EvidenceId);
                running = stepRes.Kept[0];
                slices[i].ExpectedPostCutVolume = AfjTemporaryBoolean.Volume(running);
                finalResult.Removed.AddRange(stepRes.Removed);
                activeSlices.Add(slices[i]);
                activePlan.Operations.Add(rawPlan.Operations[i]);
                if (capturePrefix)
                {
                    prefixBodiesBeforeStep.Add(beforeStepCopy);
                    removedPerStep.Add(stepRes.Removed);
                }
            }

            finalResult.Kept.Add(running);
            finalResult.AfterVolume = AfjTemporaryBoolean.Total(finalResult.Kept);
            finalResult.RemovedVolume = AfjTemporaryBoolean.Total(finalResult.Removed);
            double residual = finalResult.BeforeVolume - finalResult.AfterVolume - finalResult.RemovedVolume;
            if (Math.Abs(residual) > Math.Max(1e-12, finalResult.BeforeVolume * 1e-8))
            {
                AfjTemporaryBoolean.VerifyMaterialPartition(sourceBody, finalResult.Kept, finalResult.Removed, residual);
            }
            slices = activeSlices;
            return finalResult;
        }

        private static LayerSliceSpec FindClosestSliceToPoint(
            LayerStrip[] strips, List<LayerSliceSpec> slices, double[] nativePt)
        {
            LayerSliceSpec best = null;
            double bestDist = double.PositiveInfinity;
            foreach (var sl in slices)
            {
                var st = strips[sl.StripIndex];
                double v = LayerMath.Clamp(LayerMath.Dot(LayerMath.Sub(nativePt, st.A), st.U), sl.LowV, sl.HighV);
                double x = sl.Intercept + sl.Slope * v;
                double normalOff = sl.UseInnerSkin ? st.Thickness : 0.0;
                double[] onSeam = StripNativePoint(st, x, v, normalOff);
                double d = LayerMath.Norm(LayerMath.Sub(nativePt, onSeam));
                if (d < bestDist) { bestDist = d; best = sl; }
            }
            return best;
        }

        private static void RebuildSlicePolygon(LayerStrip strip, LayerSliceSpec sl)
        {
            double x0 = sl.Intercept + sl.Slope * sl.LowV;
            double x1 = sl.Intercept + sl.Slope * sl.HighV;
            sl.CapX = ComputeSafeCapX(strip, x0, x1);
            double normalOff = sl.UseInnerSkin ? strip.Thickness : 0.0;
            sl.PolygonNative = new[]
            {
                StripNativePoint(strip, sl.CapX, sl.LowV, normalOff),
                StripNativePoint(strip, x0,      sl.LowV, normalOff),
                StripNativePoint(strip, x1,      sl.HighV, normalOff),
                StripNativePoint(strip, sl.CapX, sl.HighV, normalOff)
            };
        }

        private static void ShiftSliceIntercept(LayerStrip strip, LayerSliceSpec sl, double deltaX)
        {
            double newIntercept = sl.Intercept + deltaX;
            double x0 = newIntercept + sl.Slope * sl.LowV;
            double x1 = newIntercept + sl.Slope * sl.HighV;
            if (Math.Min(x0, x1) <= strip.ProtectedAxialBound) return;
            sl.Intercept = newIntercept;
            RebuildSlicePolygon(strip, sl);
        }

        /// <summary>
        /// Length of [sl.LowV, sl.HighV] that lies directly on strip's flat face [FlatMinV, FlatMaxV].
        /// Zero means the slice is strictly off-face (entirely inside a bend tangency zone).
        /// </summary>
        internal static double FlatOverlap(LayerStrip strip, LayerSliceSpec sl)
        {
            double flatMin = strip.FlatWidth > 1e-5 ? strip.FlatMinV : Math.Max(0.0, strip.PhysicalMinV);
            double flatMax = strip.FlatWidth > 1e-5 ? strip.FlatMaxV : Math.Min(strip.Length, strip.PhysicalMaxV);
            return Math.Max(0.0, Math.Min(sl.HighV, flatMax) - Math.Max(sl.LowV, flatMin));
        }

        /// <summary>
        /// Classifies whether an active slice is eligible for Stage 2 off-face redundancy pruning:
        ///   0 = Not eligible (on-face slice, miter slice, oversized, or same-strip peer is shallower).
        ///   1 = Tier 1 (strictly off-face in a bend zone AND another slice on the SAME strip covers that bend tangency
        ///       at equal or deeper axial depth — highest confidence, immune to cross-strip bend parity drift).
        ///   2 = Tier 2 (strictly off-face isolated micro-sliver &lt; 1 mm^3 on a strip with no other slices).
        /// Never returns &gt; 0 for slices on the flat face [FlatMinV, FlatMaxV].
        /// </summary>
        internal static int ClassifyOffFacePruneTier(
            LayerStrip strip, LayerSliceSpec sl, IList<LayerSliceSpec> allSlices)
        {
            if (strip == null || sl == null || sl.IsMiter) return 0;

            const double offFaceFlatEps = 5e-5; // 0.05 mm strict off-face tolerance
            if (FlatOverlap(strip, sl) > offFaceFlatEps) return 0;

            double tPlusR = Math.Max(0.001, strip.Thickness + strip.DefaultRadius);
            double minCutX = Math.Min(sl.Intercept + sl.Slope * sl.LowV, sl.Intercept + sl.Slope * sl.HighV);
            double axialSpan = Math.Max(0.002, strip.High - minCutX);
            double scaledMaxVol = Math.Max(1e-7, 2.0 * tPlusR * tPlusR * axialSpan);
            if (sl.LastSimulatedRemovedVolume > scaledMaxVol) return 0;

            double flatMin = strip.FlatWidth > 1e-5 ? strip.FlatMinV : Math.Max(0.0, strip.PhysicalMinV);
            double flatMax = strip.FlatWidth > 1e-5 ? strip.FlatMaxV : Math.Min(strip.Length, strip.PhysicalMaxV);
            bool onLowBend = strip.BendToPrevious != null && sl.HighV <= flatMin + offFaceFlatEps;
            bool onHighBend = strip.BendToNext != null && sl.LowV >= flatMax - offFaceFlatEps;
            if (!onLowBend && !onHighBend) return 0;

            var peers = (allSlices ?? new LayerSliceSpec[0])
                .Where(o => o != null && !ReferenceEquals(o, sl) && o.StripIndex == sl.StripIndex)
                .ToList();

            foreach (var peer in peers)
            {
                if (onLowBend && peer.LowV <= flatMin + offFaceFlatEps)
                {
                    double slAtTouch = sl.Intercept + sl.Slope * sl.HighV;
                    double peerAtTouch = peer.Intercept + peer.Slope * sl.HighV;
                    double slAtTan = sl.Intercept + sl.Slope * flatMin;
                    double peerAtTan = peer.Intercept + peer.Slope * flatMin;
                    if (peerAtTouch <= slAtTouch + 1e-6 && peerAtTan <= slAtTan + 1e-6)
                        return 1;
                }
                if (onHighBend && peer.HighV >= flatMax - offFaceFlatEps)
                {
                    double slAtTouch = sl.Intercept + sl.Slope * sl.LowV;
                    double peerAtTouch = peer.Intercept + peer.Slope * sl.LowV;
                    double slAtTan = sl.Intercept + sl.Slope * flatMax;
                    double peerAtTan = peer.Intercept + peer.Slope * flatMax;
                    if (peerAtTouch <= slAtTouch + 1e-6 && peerAtTan <= slAtTan + 1e-6)
                        return 1;
                }
            }

            if (peers.Count == 0 && sl.LastSimulatedRemovedVolume < 1e-9)
                return 2;

            return 0;
        }

        /// <summary>
        /// Stage 2 (Winner): Shape-verified pruning of redundant off-face bend slivers using cached prefix bodies.
        /// </summary>
        private static void PruneRedundantOffFaceSlices(
            ISldWorks sw, LayerStrip[] strips, ref List<LayerSliceSpec> slices,
            Body2 sourceBody, string tag,
            ref AfjCutPlan plan, ref AfjBooleanResult res,
            ref List<Body2> prefixBodies, ref List<List<Body2>> stepRemoved)
        {
            double dummyOverlap = 0.0, dummyGap = 0.0;
            PruneRedundantOffFaceSlices(
                sw, strips, ref slices, sourceBody, tag,
                ref plan, ref res, ref prefixBodies, ref stepRemoved,
                null, null, null, 0.0, ref dummyOverlap, ref dummyGap);
        }

        /// <summary>
        /// Stage 2 (Unified Winner &amp; Loser): Removes strictly off-face bend slivers (classified by
        /// <see cref="ClassifyOffFacePruneTier"/>) only when re-running the tail from cached prefixBodies[candIdx]
        /// yields 1 connected solid whose 3D SymmetricDifference against the full body stays within
        /// VerifyBodyMatchesPreview's exact tolerance max(5e-11, V * 2e-6) (and for Loser, zero overlap &amp; exact 0.10 mm gap).
        /// </summary>
        private static void PruneRedundantOffFaceSlices(
            ISldWorks sw, LayerStrip[] strips, ref List<LayerSliceSpec> slices,
            Body2 sourceBody, string tag,
            ref AfjCutPlan plan, ref AfjBooleanResult res,
            ref List<Body2> prefixBodies, ref List<List<Body2>> stepRemoved,
            ModelDoc2 assembly, MathTransform partTransform, Body2 winnerKeptWorld, double fitGap,
            ref double overlap, ref double gap)
        {
            if (slices == null || slices.Count <= 1 || res == null || res.Kept.Count != 1) return;
            bool checkAssemblyFit = assembly != null && partTransform != null && winnerKeptWorld != null;
            if (checkAssemblyFit && (overlap > 1e-12 || Math.Abs(gap - fitGap) > 1e-6)) return;

            const int maxPruneAttempts = 8;
            int attempts = 0;
            var rejectedIds = new HashSet<string>(StringComparer.Ordinal);
            bool prunedAny = true;

            while (prunedAny && slices.Count > 1 && attempts < maxPruneAttempts)
            {
                prunedAny = false;
                var currentSlices = slices;
                var candidates = currentSlices
                    .Select((sl, idx) => new
                    {
                        Slice = sl,
                        Index = idx,
                        Tier = ClassifyOffFacePruneTier(strips[sl.StripIndex], sl, currentSlices)
                    })
                    .Where(x => x.Tier > 0 && !rejectedIds.Contains(x.Slice.EvidenceId))
                    .OrderBy(x => x.Tier)
                    .ThenBy(x => x.Slice.LastSimulatedRemovedVolume)
                    .ToList();

                if (candidates.Count == 0) break;

                bool cacheValid = prefixBodies != null && stepRemoved != null &&
                                  prefixBodies.Count == slices.Count &&
                                  stepRemoved.Count == slices.Count &&
                                  plan != null && plan.Operations.Count == slices.Count;

                foreach (var cand in candidates)
                {
                    if (attempts >= maxPruneAttempts) break;
                    attempts++;

                    try
                    {
                        List<LayerSliceSpec> trialSlices;
                        AfjCutPlan trialPlan;
                        AfjBooleanResult trialRes;
                        List<Body2> trialPrefix;
                        List<List<Body2>> trialStepRemoved;

                        if (cacheValid)
                        {
                            trialSlices = new List<LayerSliceSpec>(slices.Count - 1);
                            trialPlan = new AfjCutPlan();
                            trialPrefix = new List<Body2>(slices.Count - 1);
                            trialStepRemoved = new List<List<Body2>>(slices.Count - 1);

                            for (int p = 0; p < cand.Index; p++)
                            {
                                trialSlices.Add(slices[p].Clone());
                                trialPlan.Operations.Add(plan.Operations[p]);
                                trialPrefix.Add(prefixBodies[p]);
                                trialStepRemoved.Add(stepRemoved[p]);
                            }

                            Body2 tailRunning = AfjTemporaryBoolean.Copy(prefixBodies[cand.Index]);
                            bool tailValid = true;
                            for (int t = cand.Index + 1; t < slices.Count; t++)
                            {
                                Body2 beforeTailStep = AfjTemporaryBoolean.Copy(tailRunning);
                                var singleOp = new AfjCutPlan();
                                singleOp.Operations.Add(plan.Operations[t]);
                                AfjBooleanResult stepRes = AfjTemporaryBoolean.Execute(sw, tailRunning, singleOp);
                                double remVol = AfjTemporaryBoolean.Total(stepRes.Removed);
                                if (remVol <= 1e-12) continue;
                                if (stepRes.Kept.Count != 1)
                                {
                                    tailValid = false;
                                    break;
                                }
                                tailRunning = stepRes.Kept[0];
                                var clonedTailSlice = slices[t].Clone();
                                clonedTailSlice.LastSimulatedRemovedVolume = remVol;
                                clonedTailSlice.ExpectedPostCutVolume = AfjTemporaryBoolean.Volume(tailRunning);
                                trialSlices.Add(clonedTailSlice);
                                trialPlan.Operations.Add(plan.Operations[t]);
                                trialPrefix.Add(beforeTailStep);
                                trialStepRemoved.Add(stepRes.Removed);
                            }

                            if (!tailValid || trialSlices.Count == 0)
                            {
                                rejectedIds.Add(cand.Slice.EvidenceId);
                                continue;
                            }

                            trialRes = new AfjBooleanResult { BeforeVolume = res.BeforeVolume };
                            trialRes.Kept.Add(tailRunning);
                            foreach (var remList in trialStepRemoved)
                                trialRes.Removed.AddRange(remList);
                            trialRes.AfterVolume = AfjTemporaryBoolean.Total(trialRes.Kept);
                            trialRes.RemovedVolume = AfjTemporaryBoolean.Total(trialRes.Removed);
                        }
                        else
                        {
                            trialSlices = slices
                                .Where((s, idx) => idx != cand.Index)
                                .Select(s => s.Clone())
                                .ToList();
                            if (trialSlices.Count == 0)
                            {
                                rejectedIds.Add(cand.Slice.EvidenceId);
                                continue;
                            }
                            trialRes = ExecuteAndFilterActiveSlices(
                                sw, sourceBody, strips, ref trialSlices, out trialPlan,
                                out trialPrefix, out trialStepRemoved);
                            if (trialRes.Kept.Count != 1)
                            {
                                rejectedIds.Add(cand.Slice.EvidenceId);
                                continue;
                            }
                        }

                        // Shape preservation check: match VerifyBodyMatchesPreview's exact tolerance!
                        double fullVol = AfjTemporaryBoolean.Volume(res.Kept[0]);
                        double shapeTol = Math.Max(5e-11, fullVol * 2e-6);
                        double symDiff = AfjNativeCutCommit.SymmetricDifference(
                            AfjTemporaryBoolean.Copy(trialRes.Kept[0]),
                            AfjTemporaryBoolean.Copy(res.Kept[0]));
                        if (!AfjTemporaryBoolean.Finite(symDiff) || symDiff > shapeTol)
                        {
                            rejectedIds.Add(cand.Slice.EvidenceId);
                            continue;
                        }

                        double trialOverlap = overlap;
                        double trialGap = gap;
                        if (checkAssemblyFit)
                        {
                            var trialWorld = AfjJointSolver.World(trialRes.Kept, partTransform);
                            trialOverlap = AfjJointSolver.Overlap(new[] { winnerKeptWorld }, trialWorld);
                            if (trialOverlap > 1e-12)
                            {
                                rejectedIds.Add(cand.Slice.EvidenceId);
                                continue;
                            }
                            trialGap = AfjJointSolver.Gap(assembly, new[] { winnerKeptWorld }, trialWorld);
                            if (Math.Abs(trialGap - fitGap) > 1e-6)
                            {
                                rejectedIds.Add(cand.Slice.EvidenceId);
                                continue;
                            }
                        }

                        Trace.WriteLine(String.Format(
                            CultureInfo.InvariantCulture,
                            "[AFJ-LAYER] PRUNED_REDUNDANT_SLICE tag={0} id={1} tier={2} flat_mm={3:F3} removed_mm3={4:F4} symdiff_mm3={5:F4} gap_mm={6:F5}",
                            tag, cand.Slice.EvidenceId, cand.Tier,
                            FlatOverlap(strips[cand.Slice.StripIndex], cand.Slice) * 1000.0,
                            cand.Slice.LastSimulatedRemovedVolume * 1e9,
                            symDiff * 1e9,
                            trialGap * 1000.0));

                        slices = trialSlices;
                        plan = trialPlan;
                        res = trialRes;
                        prefixBodies = trialPrefix;
                        stepRemoved = trialStepRemoved;
                        overlap = trialOverlap;
                        gap = trialGap;
                        prunedAny = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine("[AFJ-LAYER] PRUNE_TRIAL_SKIPPED tag=" + tag +
                            " id=" + cand.Slice.EvidenceId + " ex=" + ex.Message);
                        rejectedIds.Add(cand.Slice.EvidenceId);
                    }
                }
            }
        }

        /// <summary>
        /// Computes a lossless extension of slice <paramref name="ext"/> across shared boundary <paramref name="vSplit"/>
        /// into neighbor <paramref name="recv"/> on the same strip.
        /// Extension is strictly lossless: x_ext(v) &gt;= x_recv(v) - 1e-9 across the entire overlap band,
        /// engages solid stock (x_ext &lt;= strip.High - 0.5 mm and &gt; ProtectedAxialBound), and never crosses into
        /// an opposite-skin bend. Caller executes <paramref name="ext"/> BEFORE <paramref name="recv"/>.
        /// </summary>
        internal static bool TryComputeLosslessExtension(
            LayerStrip strip, LayerSliceSpec ext, LayerSliceSpec recv,
            double vSplit, bool extendRight, double recvLimitV, out double newBoundV)
        {
            newBoundV = extendRight ? ext.HighV : ext.LowV;
            double flatMin = strip.FlatWidth > 1e-5 ? strip.FlatMinV : Math.Max(0.0, strip.PhysicalMinV);
            double flatMax = strip.FlatWidth > 1e-5 ? strip.FlatMaxV : Math.Min(strip.Length, strip.PhysicalMaxV);
            double flatWidth = Math.Max(0.0, flatMax - flatMin);
            if (flatWidth <= 4e-4) return false;

            const double minExtension = 2e-4;     // 0.2 mm minimum worthwhile extension
            const double seamMargin = 2e-4;       // keep 0.2 mm clear of bend tangency / neighbor far edge
            double desiredOverlap = Math.Min(0.0005, 0.25 * flatWidth);
            double desiredAnchor = Math.Min(Math.Max(0.0020, strip.Thickness + strip.DefaultRadius), 0.35 * flatWidth);
            bool needsAnchor = FlatOverlap(strip, ext) < Math.Min(0.0010, 0.25 * flatWidth);

            double xExtSplit = ext.Intercept + ext.Slope * vSplit;
            double xRecvSplit = recv.Intercept + recv.Slope * vSplit;
            double d0 = xExtSplit - xRecvSplit;
            if (d0 < -1e-9) return false;

            double ds = ext.Slope - recv.Slope;
            double xMinAllowed = strip.ProtectedAxialBound + 1e-4;
            double xMaxAllowed = strip.High - 5e-4;
            if (xExtSplit < xMinAllowed - 1e-9 || xExtSplit > xMaxAllowed + 1e-9)
                return false;

            if (extendRight)
            {
                double vHardMax = Math.Min(recv.HighV - seamMargin, recvLimitV);
                if (strip.BendToNext != null)
                {
                    bool highUsesInner = !BendIsOuterOnZeroSkin(strip, strip.BendToNext);
                    if (ext.UseInnerSkin != highUsesInner)
                        vHardMax = Math.Min(vHardMax, flatMax - seamMargin);
                }
                if (ds < -1e-12)
                    vHardMax = Math.Min(vHardMax, vSplit + Math.Max(0.0, (d0 + 1e-9) / (-ds)));
                if (ext.Slope > 1e-12)
                    vHardMax = Math.Min(vHardMax, (xMaxAllowed - ext.Intercept) / ext.Slope);
                else if (ext.Slope < -1e-12)
                    vHardMax = Math.Min(vHardMax, (xMinAllowed - ext.Intercept) / ext.Slope);

                if (vHardMax - vSplit < minExtension) return false;

                double vDesired = needsAnchor
                    ? Math.Max(vSplit + desiredOverlap, flatMin + desiredAnchor)
                    : (vSplit + desiredOverlap);
                double vCand = Math.Min(vDesired, vHardMax);
                if (vCand - vSplit < minExtension) return false;

                double xExtCand = ext.Intercept + ext.Slope * vCand;
                double xRecvCand = recv.Intercept + recv.Slope * vCand;
                if (xExtCand < xRecvCand - 1e-9 || xExtCand < xMinAllowed - 1e-9 || xExtCand > xMaxAllowed + 1e-9)
                    return false;

                newBoundV = vCand;
                return true;
            }
            else
            {
                double vHardMin = Math.Max(recv.LowV + seamMargin, recvLimitV);
                if (strip.BendToPrevious != null)
                {
                    bool lowUsesInner = !BendIsOuterOnZeroSkin(strip, strip.BendToPrevious);
                    if (ext.UseInnerSkin != lowUsesInner)
                        vHardMin = Math.Max(vHardMin, flatMin + seamMargin);
                }
                if (ds > 1e-12)
                    vHardMin = Math.Max(vHardMin, vSplit - Math.Max(0.0, (d0 + 1e-9) / ds));
                if (ext.Slope < -1e-12)
                    vHardMin = Math.Max(vHardMin, (xMaxAllowed - ext.Intercept) / ext.Slope);
                else if (ext.Slope > 1e-12)
                    vHardMin = Math.Max(vHardMin, (xMinAllowed - ext.Intercept) / ext.Slope);

                if (vSplit - vHardMin < minExtension) return false;

                double vDesired = needsAnchor
                    ? Math.Min(vSplit - desiredOverlap, flatMax - desiredAnchor)
                    : (vSplit - desiredOverlap);
                double vCand = Math.Max(vDesired, vHardMin);
                if (vSplit - vCand < minExtension) return false;

                double xExtCand = ext.Intercept + ext.Slope * vCand;
                double xRecvCand = recv.Intercept + recv.Slope * vCand;
                if (xExtCand < xRecvCand - 1e-9 || xExtCand < xMinAllowed - 1e-9 || xExtCand > xMaxAllowed + 1e-9)
                    return false;

                newBoundV = vCand;
                return true;
            }
        }

        /// <summary>
        /// Pure deterministic per-strip stabilizer: anchors narrow/off-face slices onto their strip's flat face
        /// and converts exact coplanar vertical seams into lossless overlaps, topologically ordering shallower
        /// extended slices before deeper receiving slices.
        /// </summary>
        internal static bool StabilizeStripSlices(
            LayerStrip strip, IList<LayerSliceSpec> stripSlices, out List<LayerSliceSpec> stabilized)
        {
            stabilized = null;
            if (stripSlices == null || stripSlices.Count < 2) return false;

            int m = stripSlices.Count;
            var entries = stripSlices
                .Select((sl, origIdx) => new { Slice = sl.Clone(), OrigIdx = origIdx })
                .OrderBy(e => e.Slice.LowV)
                .ThenBy(e => e.Slice.HighV)
                .ThenBy(e => e.OrigIdx)
                .ToList();

            double[] origLow = entries.Select(e => e.Slice.LowV).ToArray();
            double[] origHigh = entries.Select(e => e.Slice.HighV).ToArray();
            var edges = new List<Tuple<int, int>>(); // beforeIdx -> afterIdx
            bool anyChanged = false;

            double flatMin = strip.FlatWidth > 1e-5 ? strip.FlatMinV : Math.Max(0.0, strip.PhysicalMinV);
            double flatMax = strip.FlatWidth > 1e-5 ? strip.FlatMaxV : Math.Min(strip.Length, strip.PhysicalMaxV);

            for (int i = 0; i + 1 < m; i++)
            {
                if (Math.Abs(origHigh[i] - origLow[i + 1]) > 2e-6) continue;
                double vSplit = 0.5 * (origHigh[i] + origLow[i + 1]);
                var left = entries[i].Slice;
                var right = entries[i + 1].Slice;

                double leftFlat = FlatOverlap(strip, left);
                double rightFlat = FlatOverlap(strip, right);
                bool leftNeedsAnchor = leftFlat < 0.0010;
                bool rightNeedsAnchor = rightFlat < 0.0010;
                bool seamOnFlat = vSplit > flatMin + 1e-4 && vSplit < flatMax - 1e-4;

                if (!leftNeedsAnchor && !rightNeedsAnchor && !seamOnFlat)
                    continue;

                // Keep bilateral extensions into a middle slice cleanly separated at its midpoint.
                double rightRecvCap = (i + 2 < m && Math.Abs(origHigh[i + 1] - origLow[i + 2]) <= 2e-6)
                    ? 0.5 * (origLow[i + 1] + origHigh[i + 1])
                    : origHigh[i + 1] - 2e-4;
                double leftRecvFloor = (i - 1 >= 0 && Math.Abs(origHigh[i - 1] - origLow[i]) <= 2e-6)
                    ? 0.5 * (origLow[i] + origHigh[i])
                    : origLow[i] + 2e-4;

                bool tryLeftFirst;
                if (leftNeedsAnchor != rightNeedsAnchor)
                    tryLeftFirst = leftNeedsAnchor;
                else
                    tryLeftFirst = (left.Intercept + left.Slope * vSplit) >= (right.Intercept + right.Slope * vSplit) - 1e-9;

                double newV;
                if (tryLeftFirst)
                {
                    if (TryComputeLosslessExtension(strip, left, right, vSplit, true, rightRecvCap, out newV))
                    {
                        left.HighV = newV;
                        edges.Add(Tuple.Create(i, i + 1));
                        anyChanged = true;
                        continue;
                    }
                    if (TryComputeLosslessExtension(strip, right, left, vSplit, false, leftRecvFloor, out newV))
                    {
                        right.LowV = newV;
                        edges.Add(Tuple.Create(i + 1, i));
                        anyChanged = true;
                    }
                }
                else
                {
                    if (TryComputeLosslessExtension(strip, right, left, vSplit, false, leftRecvFloor, out newV))
                    {
                        right.LowV = newV;
                        edges.Add(Tuple.Create(i + 1, i));
                        anyChanged = true;
                        continue;
                    }
                    if (TryComputeLosslessExtension(strip, left, right, vSplit, true, rightRecvCap, out newV))
                    {
                        left.HighV = newV;
                        edges.Add(Tuple.Create(i, i + 1));
                        anyChanged = true;
                    }
                }
            }

            if (!anyChanged) return false;

            // Kahn topological sort on the adjacent-pair DAG (always acyclic; ties broken by original order).
            var inDegree = new int[m];
            var adj = new List<int>[m];
            for (int i = 0; i < m; i++) adj[i] = new List<int>();
            foreach (var edge in edges)
            {
                adj[edge.Item1].Add(edge.Item2);
                inDegree[edge.Item2]++;
            }

            var ready = new List<int>();
            for (int i = 0; i < m; i++)
                if (inDegree[i] == 0) ready.Add(i);

            var sortedIndices = new List<int>(m);
            while (ready.Count > 0)
            {
                ready.Sort((a, b) => entries[a].OrigIdx.CompareTo(entries[b].OrigIdx));
                int pick = ready[0];
                ready.RemoveAt(0);
                sortedIndices.Add(pick);
                foreach (int nxt in adj[pick])
                {
                    inDegree[nxt]--;
                    if (inDegree[nxt] == 0) ready.Add(nxt);
                }
            }
            if (sortedIndices.Count != m) return false;

            var result = new List<LayerSliceSpec>(m);
            foreach (int idx in sortedIndices)
            {
                var sl = entries[idx].Slice;
                RebuildSlicePolygon(strip, sl);
                if (!HasValidPolygonEdges(sl.PolygonNative, 1e-6)) return false;
                result.Add(sl);
            }

            stabilized = result;
            return true;
        }

        // After removal of a redundant bend-only cut, its neighbour can
        // terminate just beyond a tangent. Do not feed a microscopic strip to
        // Normal Cut. Extend on the same skin, subject to the full shape and
        // assembly gap comparison in StabilizeMultiSliceAnchoringAndSeams.
        private static bool TryCoverTangentSliver(LayerStrip strip, LayerSliceSpec slice)
        {
            if (slice.IsMiter || slice.SharesStepStation || slice.FollowsStepBlockingFace ||
                slice.LowAtFlatMidpoint || slice.HighAtFlatMidpoint ||
                strip.FlatWidth <= 1e-5 || Math.Abs(slice.Slope) > 1e-8 ||
                FlatOverlap(strip, slice) < strip.FlatWidth - 1e-7) return false;
            const double touch = 1e-5; // Same tangency band as EmitSkinAwareSlices, in m.
            bool low = strip.BendToPrevious != null && strip.PhysicalMinV < slice.LowV - touch &&
                slice.LowV < strip.FlatMinV && strip.FlatMinV - slice.LowV < touch &&
                slice.UseInnerSkin != BendIsOuterOnZeroSkin(strip, strip.BendToPrevious);
            bool high = strip.BendToNext != null && strip.PhysicalMaxV > slice.HighV + touch &&
                slice.HighV > strip.FlatMaxV && slice.HighV - strip.FlatMaxV < touch &&
                slice.UseInnerSkin != BendIsOuterOnZeroSkin(strip, strip.BendToNext);
            if (!low && !high) return false;
            if (low) slice.LowV = strip.PhysicalMinV;
            if (high) slice.HighV = strip.PhysicalMaxV;
            RebuildSlicePolygon(strip, slice);
            Trace.WriteLine("[AFJ-LAYER] CHECK_TANGENT_COVER " + slice.EvidenceId);
            return true;
        }

        private static void StabilizeMultiSliceAnchoringAndSeams(
            ISldWorks sw, Body2 sourceBody, LayerStrip[] strips,
            ref List<LayerSliceSpec> slices, ref AfjCutPlan plan, ref AfjBooleanResult result,
            string tag)
        {
            double dummyOverlap = 0.0, dummyGap = 0.0;
            StabilizeMultiSliceAnchoringAndSeams(
                sw, sourceBody, strips, ref slices, ref plan, ref result, tag,
                null, null, null, 0.0, ref dummyOverlap, ref dummyGap);
        }

        private static void StabilizeMultiSliceAnchoringAndSeams(
            ISldWorks sw, Body2 sourceBody, LayerStrip[] strips,
            ref List<LayerSliceSpec> slices, ref AfjCutPlan plan, ref AfjBooleanResult result,
            string tag,
            ModelDoc2 assembly, MathTransform partTransform, Body2 winnerKeptWorld, double fitGap,
            ref double overlap, ref double gap)
        {
            if (slices == null || slices.Count == 0 || result == null || result.Kept.Count != 1) return;

            var candidate = slices.Select(s => s.Clone()).ToList();
            bool anyStripChanged = false;

            foreach (var group in candidate
                .Select((sl, idx) => new { Slice = sl, GlobalIdx = idx })
                .GroupBy(x => x.Slice.StripIndex)
                .ToList())
            {
                if (group.Count() == 1)
                {
                    anyStripChanged |= TryCoverTangentSliver(strips[group.Key], group.Single().Slice);
                    continue;
                }
                var positions = group.Select(x => x.GlobalIdx).ToList();
                var stripSlices = group.Select(x => x.Slice).ToList();
                List<LayerSliceSpec> stabilizedStrip;
                if (!StabilizeStripSlices(strips[group.Key], stripSlices, out stabilizedStrip))
                    continue;
                if (stabilizedStrip.Count != positions.Count) continue;
                for (int k = 0; k < positions.Count; k++)
                    candidate[positions[k]] = stabilizedStrip[k];
                anyStripChanged = true;
            }

            if (!anyStripChanged) return;

            try
            {
                AfjCutPlan candPlan;
                AfjBooleanResult candRes = ExecuteAndFilterActiveSlices(
                    sw, sourceBody, strips, ref candidate, out candPlan);
                if (candRes.Kept.Count != 1)
                {
                    Trace.WriteLine("[AFJ-LAYER] STABILIZE_REVERTED tag=" + tag + " reason=DISCONNECTED");
                    return;
                }

                double prevVol = AfjTemporaryBoolean.Volume(result.Kept[0]);
                double symTol = Math.Max(1e-11, prevVol * 1e-8);
                double symDiff = AfjNativeCutCommit.SymmetricDifference(
                    AfjTemporaryBoolean.Copy(candRes.Kept[0]),
                    AfjTemporaryBoolean.Copy(result.Kept[0]));
                if (!AfjTemporaryBoolean.Finite(symDiff) || symDiff > symTol)
                {
                    Trace.WriteLine("[AFJ-LAYER] STABILIZE_REVERTED tag=" + tag +
                        " symdiff_mm3=" + (symDiff * 1e9).ToString("F6", CultureInfo.InvariantCulture));
                    return;
                }

                if (assembly != null && partTransform != null && winnerKeptWorld != null)
                {
                    var candWorld = AfjJointSolver.World(candRes.Kept, partTransform);
                    double candOverlap = AfjJointSolver.Overlap(new[] { winnerKeptWorld }, candWorld);
                    double candGap = candOverlap > 1e-12 ? 0.0 : AfjJointSolver.Gap(assembly, new[] { winnerKeptWorld }, candWorld);
                    if (candOverlap > 1e-12 || Math.Abs(candGap - fitGap) > 1e-6)
                    {
                        Trace.WriteLine("[AFJ-LAYER] STABILIZE_REVERTED tag=" + tag +
                            " overlap_m3=" + candOverlap.ToString("R", CultureInfo.InvariantCulture) +
                            " gap_mm=" + (candGap * 1000.0).ToString("F5", CultureInfo.InvariantCulture));
                        return;
                    }
                    overlap = candOverlap;
                    gap = candGap;
                }

                slices = candidate;
                plan = candPlan;
                result = candRes;
                Trace.WriteLine("[AFJ-LAYER] STABILIZED tag=" + tag +
                    " symdiff_mm3=" + (symDiff * 1e9).ToString("F6", CultureInfo.InvariantCulture) +
                    " slices=" + String.Join(",", slices.Select(s =>
                        s.EvidenceId + "[" + (s.LowV * 1000.0).ToString("0.##", CultureInfo.InvariantCulture) +
                        ".." + (s.HighV * 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + "]")));
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-LAYER] STABILIZE_REVERTED tag=" + tag + " ex=" + ex.Message);
            }
        }

        #endregion

        #region Native Existing-Face2 Fully-Constrained NormalCut Transaction & Rollback

        private sealed class OwnedPartMutation
        {
            internal ModelDoc2 Part;
            internal Component2 Component;
            internal string FrameLabel;
            internal string Prefix;
            internal Body2 BeforeBody;
            internal HashSet<int> OriginalFeatureIds;
            internal string[] BeforeTopTree;
            internal readonly List<int> CreatedFeatureIds = new List<int>();
            internal readonly List<int> SharedMiterSketchIds = new List<int>();
        }

        private const string PreviousMatingThickness = "AFJ_MatingSheetThickness";
        private const string LegacyAnchorOffset = "AFJ_LegacyAnchorOffset";

        private sealed class PriorAnchorCorrection
        {
            internal OwnedPartMutation Owner;
            internal int SketchId;
            internal string SketchName;
            internal string PeerPointId;
            internal double OldLength;
            internal double NewLength;
            internal double[] ProjectedPoint;
            internal Dictionary<string, double[]> OriginalPoints;
            internal string PeerPath;
            internal int ReferenceCount;
            internal Component2 PeerOccurrence;
            internal string DirectPointId;
            internal int SourceFeatureId;
            internal string SourcePointId;
            internal string NewGuidePointId;
        }

        private static string PointId(SketchPoint point)
        {
            return String.Join(",", ArrayOf(point.GetID()).Select(Convert.ToString));
        }

        private static double[] PointCoordinates(SketchPoint point)
        {
            return new[] { point.X, point.Y, point.Z };
        }

        private static double[] ProjectPeerPointToSketch(
            SketchPoint point, double[] peerSketchToPart, double[] peerToWorld,
            double[] worldToOwner, double[] ownerToSketch)
        {
            var peerPartPoint = TransformPoint(PointCoordinates(point), peerSketchToPart);
            var worldPoint = TransformPoint(peerPartPoint, peerToWorld);
            return TransformPoint(TransformPoint(worldPoint, worldToOwner), ownerToSketch);
        }

        private static IEnumerable<PriorAnchorCorrection> MeasurePriorAnchors(
            ISldWorks app, OwnedPartMutation owner, OwnedPartMutation peer)
        {
            var ownerToWorld = owner.Component.GetTotalTransform(false);
            var worldToOwner = (double[])((MathTransform)ownerToWorld.Inverse()).ArrayData;
            var peerToWorld = (double[])peer.Component.GetTotalTransform(false).ArrayData;
            foreach (var feature in AfjNativeFeatureTraversal.Union(owner.Part))
            {
                if (!feature.Name.StartsWith("AFJ_", StringComparison.Ordinal) ||
                    feature.GetTypeName2() != "ProfileFeature" || feature.IsSuppressed())
                    continue;

                var sketch = feature.GetSpecificFeature2() as Sketch;
                if (sketch == null || sketch.Is3D() || feature.ListExternalFileReferencesCount() == 0)
                    continue;

                foreach (var row in MeasurePriorSketchAnchors(app, feature, sketch, owner, peer, worldToOwner, peerToWorld))
                    yield return row;
            }
        }

        private static IEnumerable<PriorAnchorCorrection> MeasurePriorSketchAnchors(
            ISldWorks app, Feature feature, Sketch sketch, OwnedPartMutation owner, OwnedPartMutation peer,
            double[] worldToOwner, double[] peerToWorld)
        {
            object documents, components, affected, types, statuses, entities, occurrences;
            feature.ListExternalFileReferences(out documents, out components, out affected, out types,
                out statuses, out entities, out occurrences);
            var paths = ArrayOf(components);
            var referenceStates = ArrayOf(statuses);
            if (paths.Length == 0 || paths.Length != referenceStates.Length ||
                !paths.All(path => String.Equals(Convert.ToString(path), peer.Part.GetPathName(), StringComparison.OrdinalIgnoreCase)) ||
                !referenceStates.All(status => Convert.ToInt32(status) == (int)swExternalReferenceStatus_e.swExternalReferenceInContext))
                yield break;

            var relations = ArrayOf(sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll))
                .OfType<SketchRelation>().Where(relation => relation.GetRelationType() == (int)swConstraintType_e.swConstraintType_COINCIDENT)
                .ToArray();
            var segments = ArrayOf(sketch.GetSketchSegments()).OfType<SketchSegment>().ToArray();
            if (ReadPriorAnchorDimension(feature, LegacyAnchorOffset) != null) yield break;
            var changes = new List<PriorAnchorCorrection>();
            for (var display = feature.GetFirstDisplayDimension() as DisplayDimension; display != null;
                 display = feature.GetNextDisplayDimension(display) as DisplayDimension)
            {
                var dimension = display.GetDimension2(0) as Dimension;
                if (dimension == null || dimension.Name != PreviousMatingThickness || dimension.ReadOnly ||
                    dimension.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving)
                    continue;
                var annotation = display.GetAnnotation() as Annotation;
                var points = annotation == null ? new SketchPoint[0] :
                    ArrayOf(annotation.GetAttachedEntities3()).OfType<SketchPoint>().ToArray();
                if (points.Length != 2) continue;

                var measured = MeasurePriorGuide(app, feature, sketch, owner, peer, dimension, points,
                    segments, relations, worldToOwner, peerToWorld);
                if (measured != null) changes.Add(measured);
            }
            changes.AddRange(MeasureDirectPointAnchors(app, feature, sketch, owner, peer, segments, worldToOwner, peerToWorld));
            Need(changes.Count <= 1, "Sketch AFJ cũ có nhiều neo lệch đồng thời. Cần kiểm tra lại các liên kết trước khi cắt.");
            foreach (var measured in changes)
            {
                measured.PeerPath = peer.Part.GetPathName();
                measured.ReferenceCount = paths.Length;
                yield return measured;
            }
        }

        private static int PointOwnerId(SketchPoint point)
        {
            var owner = point.GetSketch() as Feature;
            return owner == null ? -1 : owner.GetID();
        }

        private static IEnumerable<PriorAnchorCorrection> MeasureDirectPointAnchors(
            ISldWorks app, Feature feature, Sketch sketch, OwnedPartMutation owner, OwnedPartMutation peer,
            SketchSegment[] segments, double[] worldToOwner, double[] peerToWorld)
        {
            var contour = new HashSet<string>(segments.Where(segment => segment is SketchLine && !segment.ConstructionGeometry)
                .SelectMany(segment => new[] { SegStart(segment), SegEnd(segment) }).Select(PointId), StringComparer.Ordinal);
            foreach (var relation in ArrayOf(sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll)).OfType<SketchRelation>())
            {
                if (relation.GetRelationType() != (int)swConstraintType_e.swConstraintType_VERTPOINTS) continue;
                var points = ArrayOf(relation.GetDefinitionEntities2()).OfType<SketchPoint>().ToArray();
                if (points.Length != 2) continue;
                var local = points.Where(point => PointOwnerId(point) == feature.GetID() && contour.Contains(PointId(point))).ToArray();
                var external = points.Where(point => PointOwnerId(point) != feature.GetID()).ToArray();
                if (local.Length != 1 || external.Length != 1) continue;

                var source = external[0];
                int sourceId = PointOwnerId(source);
                var sourceFeature = FindFeatureById(peer.Part, sourceId);
                var peerSketch = sourceFeature == null ? null : sourceFeature.GetSpecificFeature2() as Sketch;
                if (peerSketch == null || peerSketch.Is3D()) continue;
                string sourcePointId = PointId(source);
                var peerPoints = ArrayOf(peerSketch.GetSketchPoints2()).OfType<SketchPoint>()
                    .Where(point => PointId(point) == sourcePointId).ToArray();
                if (peerPoints.Length != 1) continue;

                var native = peerPoints[0];
                var context = peer.Component.GetCorresponding(native) as SketchPoint;
                var nativeSource = peer.Part.Extension.GetCorresponding2(source) as SketchPoint;
                if (context == null || (app.IsSame(source, context) != (int)swObjectEquality.swObjectSame &&
                    (nativeSource == null || app.IsSame(nativeSource, native) != (int)swObjectEquality.swObjectSame)))
                    continue;

                var peerSketchToPart = (double[])((MathTransform)peerSketch.ModelToSketchTransform.Inverse()).ArrayData;
                var projection = ProjectPeerPointToSketch(native, peerSketchToPart, peerToWorld, worldToOwner,
                    (double[])sketch.ModelToSketchTransform.ArrayData);
                if (!projection.All(LayerMath.Finite) || Math.Abs(projection[0] - local[0].X) <= Eps) continue;
                yield return new PriorAnchorCorrection
                {
                    Owner = owner,
                    SketchId = feature.GetID(),
                    SketchName = feature.Name,
                    DirectPointId = PointId(local[0]),
                    PeerOccurrence = peer.Component,
                    SourceFeatureId = sourceId,
                    SourcePointId = sourcePointId,
                    NewLength = Math.Abs(projection[0] - local[0].X),
                    ProjectedPoint = new[] { projection[0], local[0].Y, local[0].Z },
                    OriginalPoints = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>()
                        .ToDictionary(PointId, PointCoordinates, StringComparer.Ordinal)
                };
            }
        }

        private static PriorAnchorCorrection MeasurePriorGuide(
            ISldWorks app, Feature feature, Sketch sketch, OwnedPartMutation owner, OwnedPartMutation peer,
            Dimension dimension, SketchPoint[] points, SketchSegment[] segments, SketchRelation[] relations,
            double[] worldToOwner, double[] peerToWorld)
        {
            var ids = new HashSet<string>(points.Select(PointId), StringComparer.Ordinal);
            var guides = segments.Where(segment => segment is SketchLine && segment.ConstructionGeometry &&
                ids.SetEquals(new[] { PointId(SegStart(segment)), PointId(SegEnd(segment)) })).ToArray();
            if (guides.Length != 1) return null;

            var seam = SegStart(guides[0]);
            var peg = SegEnd(guides[0]);
            string pegId = PointId(peg);
            double oldSigned = seam.X - peg.X;
            if (Math.Abs(seam.Y - peg.Y) > Eps || Math.Abs(Math.Abs(oldSigned) - dimension.SystemValue) > Eps)
                return null;

            var peerLines = relations.Select(relation => ArrayOf(relation.GetDefinitionEntities2()))
                .Where(definitions => definitions.Length == 2 && definitions.OfType<SketchPoint>().Any(point =>
                    PointId(point) == pegId && app.IsSame(point.GetSketch(), sketch) == (int)swObjectEquality.swObjectSame))
                .SelectMany(definitions => definitions.OfType<SketchSegment>().Where(segment => segment is SketchLine))
                .ToArray();
            if (peerLines.Length != 1) return null;

            var source = peerLines[0];
            var sourceFeature = source.GetSketch() as Feature;
            if (sourceFeature == null || sourceFeature.GetID() == feature.GetID()) return null;
            var nativeFeature = FindFeatureById(peer.Part, sourceFeature.GetID());
            var nativeSketch = nativeFeature == null ? null : nativeFeature.GetSpecificFeature2() as Sketch;
            if (nativeSketch == null || nativeSketch.Is3D()) return null;
            var nativeLines = ArrayOf(nativeSketch.GetSketchSegments()).OfType<SketchSegment>()
                .Where(segment => segment is SketchLine && SegmentObjectId(segment) == SegmentObjectId(source)).ToArray();
            if (nativeLines.Length != 1) return null;
            var native = nativeLines[0];
            var context = peer.Component.GetCorresponding(native) as SketchSegment;
            var nativeSource = peer.Part.Extension.GetCorresponding2(source) as SketchSegment;
            if (context == null || (app.IsSame(source, context) != (int)swObjectEquality.swObjectSame &&
                (nativeSource == null || app.IsSame(nativeSource, native) != (int)swObjectEquality.swObjectSame)))
                return null;

            var toPeer = (double[])((MathTransform)nativeSketch.ModelToSketchTransform.Inverse()).ArrayData;
            var toSketch = (double[])sketch.ModelToSketchTransform.ArrayData;
            var a = ProjectPeerPointToSketch(SegStart(native), toPeer, peerToWorld, worldToOwner, toSketch);
            var b = ProjectPeerPointToSketch(SegEnd(native), toPeer, peerToWorld, worldToOwner, toSketch);
            if (!a.All(LayerMath.Finite) || !b.All(LayerMath.Finite) || Math.Abs(b[1] - a[1]) <= Eps)
                return null;
            double along = (peg.Y - a[1]) / (b[1] - a[1]);
            if (along <= 0.0 || along >= 1.0) return null;
            double referenceX = a[0] + along * (b[0] - a[0]);
            if (Math.Abs(referenceX - peg.X) <= Eps) return null;

            double newSigned = seam.X - referenceX;
            Need(Math.Sign(newSigned) == Math.Sign(oldSigned) && Math.Abs(newSigned) > Eps,
                "Hướng đường gióng Sketch cũ đổi bên. Cần kiểm tra lại neo trước khi cắt.");
            return new PriorAnchorCorrection
            {
                Owner = owner,
                SketchId = feature.GetID(),
                SketchName = feature.Name,
                PeerPointId = pegId,
                OldLength = dimension.SystemValue,
                NewLength = Math.Abs(newSigned),
                ProjectedPoint = new[] { referenceX, peg.Y, peg.Z },
                OriginalPoints = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>()
                    .ToDictionary(PointId, PointCoordinates, StringComparer.Ordinal)
            };
        }

        private static Dimension ReadPriorAnchorDimension(Feature feature, string name)
        {
            for (var display = feature.GetFirstDisplayDimension() as DisplayDimension; display != null;
                 display = feature.GetNextDisplayDimension(display) as DisplayDimension)
            {
                var dimension = display.GetDimension2(0) as Dimension;
                if (dimension != null && dimension.Name == name) return dimension;
            }
            return null;
        }

        private static void VerifyPriorAnchor(PriorAnchorCorrection correction, bool original)
        {
            var feature = FindFeatureById(correction.Owner.Part, correction.SketchId);
            var sketch = feature == null ? null : feature.GetSpecificFeature2() as Sketch;
            Need(sketch != null && feature.Name == correction.SketchName &&
                sketch.GetConstrainedStatus() == (int)swConstrainedStatus_e.swFullyConstrained &&
                sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swDangling) == 0 &&
                sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swOverDefining) == 0,
                "Sketch AFJ cũ mất ràng buộc sau khi hiệu chỉnh neo.");

            var actual = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>().ToDictionary(PointId, PointCoordinates);
            foreach (var pair in correction.OriginalPoints)
            {
                var expected = !original && pair.Key == correction.PeerPointId ? correction.ProjectedPoint : pair.Value;
                double[] observed;
                Need(actual.TryGetValue(pair.Key, out observed) && LayerMath.Norm(LayerMath.Sub(expected, observed)) <= Eps,
                    "Biên cắt của Sketch AFJ cũ đã dịch khỏi vị trí đã chọn.");
            }
            var dimension = ReadPriorAnchorDimension(feature, original ? PreviousMatingThickness : LegacyAnchorOffset);
            if (!original || correction.DirectPointId == null)
                Need(dimension != null && Math.Abs(dimension.SystemValue - (original ? correction.OldLength : correction.NewLength)) <= Eps,
                    "Giá trị neo Sketch AFJ cũ không khớp.");
            else
                Need(ReadPriorAnchorDimension(feature, LegacyAnchorOffset) == null,
                    "Đường gióng mới của Sketch AFJ cũ chưa được khôi phục.");
            if (!original && correction.DirectPointId != null)
            {
                double[] guidePoint;
                Need(actual.TryGetValue(correction.NewGuidePointId, out guidePoint) &&
                    LayerMath.Norm(LayerMath.Sub(guidePoint, correction.ProjectedPoint)) <= Eps,
                    "Điểm neo mới không còn cùng hoành độ với điểm tham chiếu trên Frame bên kia.");
            }
            object documents, components, affected, types, statuses, entities, occurrences;
            feature.ListExternalFileReferences(out documents, out components, out affected, out types,
                out statuses, out entities, out occurrences);
            var paths = ArrayOf(components);
            var referenceStates = ArrayOf(statuses);
            Need(paths.Length == correction.ReferenceCount && referenceStates.Length == paths.Length &&
                paths.All(path => String.Equals(Convert.ToString(path), correction.PeerPath, StringComparison.OrdinalIgnoreCase)) &&
                referenceStates.All(status => Convert.ToInt32(status) == (int)swExternalReferenceStatus_e.swExternalReferenceInContext),
                "Sketch AFJ cũ không còn cập nhật theo đúng Frame tham chiếu.");
        }

        private static void EditDirectPointAnchor(
            ModelDoc2 model, PriorAnchorCorrection correction, Feature feature)
        {
            var owner = correction.Owner;
            var peerPart = (ModelDoc2)correction.PeerOccurrence.GetModelDoc2();
            var peerFeature = FindFeatureById(peerPart, correction.SourceFeatureId);
            var peerSketch = peerFeature == null ? null : peerFeature.GetSpecificFeature2() as Sketch;
            Need(peerSketch != null, "Không tìm lại được Sketch chứa điểm neo của Frame bên kia.");
            var source = ArrayOf(peerSketch.GetSketchPoints2()).OfType<SketchPoint>()
                .Single(point => PointId(point) == correction.SourcePointId);
            var sourceContext = correction.PeerOccurrence.GetCorresponding(source) as SketchPoint;
            var sketchContext = owner.Component.GetCorresponding(feature) as Feature;
            model.ClearSelection2(true);
            Need(sourceContext != null && sketchContext != null && sketchContext.Select2(false, 0),
                "Không mở được đúng Sketch AFJ cũ và điểm neo trong Assembly.");
            model.EditSketch();
            var sketch = model.SketchManager.ActiveSketch;
            Need(sketch != null && ((Feature)sketch).GetID() == correction.SketchId,
                "SOLIDWORKS không mở đúng Sketch AFJ cần sửa.");

            int verticalPoints = (int)swConstraintType_e.swConstraintType_VERTPOINTS;
            var oldRelation = ArrayOf(sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll))
                .OfType<SketchRelation>().Where(relation => relation.GetRelationType() == verticalPoints)
                .Single(relation =>
                {
                    var points = ArrayOf(relation.GetDefinitionEntities2()).OfType<SketchPoint>().ToArray();
                    return points.Length == 2 &&
                        points.Any(point => PointOwnerId(point) == correction.SketchId && PointId(point) == correction.DirectPointId) &&
                        points.Any(point => PointOwnerId(point) == correction.SourceFeatureId && PointId(point) == correction.SourcePointId);
                });
            Need(sketch.RelationManager.DeleteRelation(oldRelation), "SOLIDWORKS chưa bỏ ràng buộc vị trí trực tiếp cũ.");
            var target = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>()
                .Single(point => PointId(point) == correction.DirectPointId);
            var origin = correction.OriginalPoints[correction.DirectPointId];
            Need(target.SetCoords(origin[0], origin[1], origin[2]), "Không đặt lại được điểm biên cắt vào vị trí cũ.");

            // Seed outside the occupied sketch ordinates so native creation
            // cannot merge the peer-side endpoint with an original contour.
            double maxY = correction.OriginalPoints.Values.Max(point => point[1]);
            double minY = correction.OriginalPoints.Values.Min(point => point[1]);
            double seededY = maxY + Math.Max(maxY - minY, AfjManufacturingConventions.AssemblyFitGap);
            SketchSegment guide;
            bool oldAddToDb = model.SketchManager.AddToDB;
            try
            {
                model.SketchManager.AddToDB = true;
                guide = model.SketchManager.CreateLine(origin[0], seededY, 0, correction.ProjectedPoint[0], seededY, 0);
                Need(guide != null, "Không tạo được đường gióng duy trì neo theo Frame bên kia.");
                guide.ConstructionGeometry = true;
            }
            finally { model.SketchManager.AddToDB = oldAddToDb; }
            guide = ReacquireSegmentsById(sketch, new[] { guide })[0];
            var guideStart = SegStart(guide);
            var guideEnd = SegEnd(guide);
            Need(!correction.OriginalPoints.ContainsKey(PointId(guideStart)) &&
                !correction.OriginalPoints.ContainsKey(PointId(guideEnd)), "Đường gióng mới nhập vào biên cắt cũ.");
            AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_HORIZONTAL, guide);
            AddSketchRelation(sketch, verticalPoints, guideEnd, sourceContext);
            var toPart = (double[])((MathTransform)sketch.ModelToSketchTransform.Inverse()).ArrayData;
            var toWorld = (double[])owner.Component.GetTotalTransform(false).ArrayData;
            var label = TransformPoint(TransformPoint(new[] {
                (origin[0] + correction.ProjectedPoint[0]) * 0.5, seededY, 0d }, toPart), toWorld);
            AddSegmentLengthDimension(model, guide, label, correction.NewLength).Name = LegacyAnchorOffset;

            target = ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>()
                .Single(point => PointId(point) == correction.DirectPointId);
            AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, SegStart(guide), target);
            correction.NewGuidePointId = PointId(SegEnd(guide));
            model.SketchManager.InsertSketch(false);
        }

        private static void ApplyPriorAnchor(
            ISldWorks app, ModelDoc2 assembly, AssemblyDoc asm, PriorAnchorCorrection correction)
        {
            var owner = correction.Owner;
            assembly.ClearSelection2(true);
            Need(owner.Component.Select4(false, null, false), "Không chọn được Frame có Sketch AFJ cũ.");
            int editStatus = 0;
            asm.EditPart2(true, false, ref editStatus);
            try
            {
                Need(app.IsSame(asm.GetEditTarget(), owner.Part) == (int)swObjectEquality.swObjectSame,
                    "Không vào được đúng Part chứa Sketch AFJ cũ.");
                var feature = FindFeatureById(owner.Part, correction.SketchId);
                Need(feature != null && feature.Name == correction.SketchName, "Không tìm lại được đúng Sketch AFJ cần sửa.");
                if (correction.DirectPointId != null)
                {
                    EditDirectPointAnchor(assembly, correction, feature);
                    Trace.WriteLine("[AFJ-LEGACY-ANCHOR] frame=" + owner.FrameLabel + " sketch=" + correction.SketchName + " kind=POINT");
                    return;
                }
                var dimension = feature == null ? null : ReadPriorAnchorDimension(feature, PreviousMatingThickness);
                Need(dimension != null && !dimension.ReadOnly && Math.Abs(dimension.SystemValue - correction.OldLength) <= Eps,
                    "Kích thước gốc của Sketch AFJ đã thay đổi. Hãy tạo lại Preview.");
                int status = dimension.SetSystemValue3(correction.NewLength,
                    (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                Need(status == (int)swSetValueReturnStatus_e.swSetValue_Successful &&
                    Math.Abs(dimension.SystemValue - correction.NewLength) <= Eps,
                    "SOLIDWORKS chưa chấp nhận hiệu chỉnh neo của Sketch AFJ cũ.");
                dimension.Name = LegacyAnchorOffset;
                Trace.WriteLine("[AFJ-LEGACY-ANCHOR] frame=" + owner.FrameLabel +
                    " sketch=" + correction.SketchName +
                    " offset_mm=" + (correction.NewLength * 1000).ToString("F6", CultureInfo.InvariantCulture));
            }
            finally
            {
                if (assembly.SketchManager.ActiveSketch != null) assembly.SketchManager.InsertSketch(false);
                asm.EditAssembly();
                assembly.ClearSelection2(true);
            }
        }

        internal static bool TryApplyNative(
            ISldWorks app, ModelDoc2 assembly, AfjApplyTicket ticket, string runPrefix,
            AfjNativeApplyReport report, out string message)
        {
            message = "Chưa áp dụng Cut.";
            var result = ticket.Preview;
            LayerPlanContext ctx;
            if (!PlanRegistry.TryGetValue(result.Plan, out ctx) || ctx == null)
                throw new InvalidOperationException("PREVIEW_STALE: không tìm thấy dữ liệu LayerPlan đã duyệt; hãy tạo lại Preview");

            AssemblyDoc asm = assembly as AssemblyDoc;
            if (asm == null) throw new InvalidOperationException("APPLY: AssemblyDoc interface unavailable");

            var mutA = CaptureBaseline(result.PartA, ticket.FrameA, ticket.BeforeA, "A", runPrefix);
            var mutB = CaptureBaseline(result.PartB, ticket.FrameB, ticket.BeforeB, "B", runPrefix);
            var priorAnchors = MeasurePriorAnchors(app, mutA, mutB).Concat(MeasurePriorAnchors(app, mutB, mutA)).ToArray();
            Trace.WriteLine("[AFJ-LEGACY-ANCHOR] review_count=" + priorAnchors.Length);

            bool oldInputDimPref = false;
            bool prefChanged = false;
            var attemptedAnchors = new List<PriorAnchorCorrection>();
            bool anchorsVerified = false;

            try
            {
                oldInputDimPref = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
                prefChanged = true;

                foreach (var anchor in priorAnchors)
                {
                    attemptedAnchors.Add(anchor);
                    ApplyPriorAnchor(app, assembly, asm, anchor);
                }
                foreach (var anchor in priorAnchors)
                    VerifyPriorAnchor(anchor, false);
                if (priorAnchors.Length > 0)
                {
                    VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(result.PartA), mutA.BeforeBody, "A");
                    VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(result.PartB), mutB.BeforeBody, "B");
                    // The requested anchor repair is complete. Subsequent Cut
                    // rollback owns only features created after this baseline.
                    mutA = CaptureBaseline(result.PartA, ticket.FrameA, ticket.BeforeA, "A", runPrefix);
                    mutB = CaptureBaseline(result.PartB, ticket.FrameB, ticket.BeforeB, "B", runPrefix);
                    anchorsVerified = true;
                }

                // Strict Two-Tier Feature-Level Acyclic Linking:
                // - Stage 1 (Winner / Master): links ONLY to Slave's immutable uncut SMBaseFlange longitudinal edges.
                // - Stage 2 (Loser / Slave): links strictly one-way (->) to Master's already-committed finished solid.
                if (result.CoverA)
                {
                    ImmutableBaseEdgeCache slaveBaseCache = CaptureSlaveImmutableBaseEdges(
                        mutB, result.TransformB.ArrayData as double[], ctx.StripsB);
                    ApplyPartSlicesInAssemblyContext(
                        app, assembly, asm, mutA, ctx.StripsA, ctx.SlicesA, result.Plan.A, result.A.Kept.Single(),
                        report, masterMut: null, masterWorldMat: null, slaveBaseCache: slaveBaseCache);
                    ApplyPartSlicesInAssemblyContext(
                        app, assembly, asm, mutB, ctx.StripsB, ctx.SlicesB, result.Plan.B, result.B.Kept.Single(),
                        report, masterMut: mutA, masterWorldMat: result.TransformA.ArrayData as double[]);
                }
                else
                {
                    ImmutableBaseEdgeCache slaveBaseCache = CaptureSlaveImmutableBaseEdges(
                        mutA, result.TransformA.ArrayData as double[], ctx.StripsA);
                    ApplyPartSlicesInAssemblyContext(
                        app, assembly, asm, mutB, ctx.StripsB, ctx.SlicesB, result.Plan.B, result.B.Kept.Single(),
                        report, masterMut: null, masterWorldMat: null, slaveBaseCache: slaveBaseCache);
                    ApplyPartSlicesInAssemblyContext(
                        app, assembly, asm, mutA, ctx.StripsA, ctx.SlicesA, result.Plan.A, result.A.Kept.Single(),
                        report, masterMut: mutB, masterWorldMat: result.TransformB.ArrayData as double[]);
                }

                // Restore Assembly context and verify placement, sheet-metal bodies, non-interference, and 0.10 mm gap.
                EnsureAssemblyRestored(app, assembly, asm);
                foreach (var owner in new[] { mutA, mutB })
                    foreach (int id in owner.SharedMiterSketchIds)
                        Need(IsHealthySharedMiterSketch(FindFeatureById(owner.Part, id)),
                            "APPLY: đường giao chung mất ràng buộc sau khi cắt hai Frame");
                foreach (var anchor in priorAnchors)
                    VerifyPriorAnchor(anchor, false);

                double[] actualA = ticket.FrameA.GetTotalTransform(false).ArrayData as double[];
                double[] actualB = ticket.FrameB.GetTotalTransform(false).ArrayData as double[];
                double[] oldA = result.TransformA.ArrayData as double[];
                double[] oldB = result.TransformB.ArrayData as double[];
                if (actualA == null || actualB == null || oldA == null || oldB == null ||
                    actualA.Length != 16 || actualB.Length != 16 || oldA.Length != 16 || oldB.Length != 16 ||
                    actualA.Where((x, idx) => !AfjTemporaryBoolean.Finite(x) || Math.Abs(x - oldA[idx]) > 1e-10).Any() ||
                    actualB.Where((x, idx) => !AfjTemporaryBoolean.Finite(x) || Math.Abs(x - oldB[idx]) > 1e-10).Any())
                {
                    throw new InvalidOperationException("APPLY: vị trí Component đã thay đổi so với Preview");
                }

                VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(result.PartA), result.A.Kept.Single(), "A");
                VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(result.PartB), result.B.Kept.Single(), "B");

                var wa = AfjJointSolver.World(new[] { AfjTemporaryBoolean.Copy(AfjNativeCutCommit.CurrentBody(result.PartA)) }, result.TransformA);
                var wb = AfjJointSolver.World(new[] { AfjTemporaryBoolean.Copy(AfjNativeCutCommit.CurrentBody(result.PartB)) }, result.TransformB);
                report.InterferenceCubicMetres = AfjJointSolver.Overlap(wa, wb);
                report.GapMetres = AfjJointSolver.Gap(assembly, wa, wb);

                if (report.InterferenceCubicMetres > 1e-12 ||
                    Math.Abs(report.GapMetres - AfjManufacturingConventions.AssemblyFitGap) > 1e-6)
                {
                    throw new InvalidOperationException(
                        "APPLY: kiểm tra khe hở/va chạm sau khi cắt không đạt (overlap=" +
                        report.InterferenceCubicMetres.ToString("R", CultureInfo.InvariantCulture) +
                        ", gap_mm=" + (report.GapMetres * 1000.0).ToString("0.####", CultureInfo.InvariantCulture) + ")");
                }

                report.Status = "APPLY_VERIFIED";
                message = String.Format(
                    CultureInfo.InvariantCulture,
                    "Đã tạo {0} lệnh Cut-Extrude (Normal Cut, góc {1:0.##}°) trên hai Frame, khớp Preview. Hãy kiểm tra và lưu Part khi muốn giữ thay đổi.",
                    report.Cuts.Count,
                    ctx.InteriorAngleDegrees);
                return true;
            }
            catch (Exception ex)
            {
                report.Error = "HRESULT=0x" + ex.HResult.ToString("X8") + " " + ex;
                Trace.WriteLine("[AFJ-LAYER-APPLY] ERROR " + report.Error);

                try { EnsureAssemblyRestored(app, assembly, asm); } catch { }
                bool rb = false;
                bool ra = false;
                bool priorSketchesVerified = attemptedAnchors.Count == 0;
                if (attemptedAnchors.Count == 0 || anchorsVerified)
                {
                    rb = RollbackPartMutations(app, assembly, mutB, report);
                    ra = RollbackPartMutations(app, assembly, mutA, report);
                }
                if (attemptedAnchors.Count > 0)
                {
                    try
                    {
                        EnsureAssemblyRestored(app, assembly, asm);
                        foreach (var anchor in attemptedAnchors)
                            VerifyPriorAnchor(anchor, !anchorsVerified);
                        VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(result.PartA), mutA.BeforeBody, "A");
                        VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(result.PartB), mutB.BeforeBody, "B");
                        priorSketchesVerified = true;
                        if (!anchorsVerified) { ra = true; rb = true; }
                    }
                    catch (Exception validationError)
                    {
                        Trace.WriteLine("[AFJ-LEGACY-ANCHOR] ROLLBACK_UNVERIFIED " + validationError);
                    }
                }
                report.RollbackVerified = rb && ra && priorSketchesVerified;
                report.Status = report.RollbackVerified ? "REJECTED_OR_ROLLED_BACK" : "ROLLBACK_UNVERIFIED";
                message = report.RollbackVerified
                    ? (anchorsVerified
                        ? "Cut mới chưa hoàn tất. Neo cũ đã được hiệu chỉnh và biên cắt cũ vẫn đúng vị trí. "
                        : "Cut mới chưa hoàn tất. Hình học trước khi cắt đã được xác minh. ") + ex.Message
                    : "Cut lỗi và chưa xác minh hoàn tác đầy đủ. Không lưu Part; xem log AFJ-LAYER-APPLY.";
                return false;
            }
            finally
            {
                if (prefChanged)
                {
                    try { app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, oldInputDimPref); }
                    catch { }
                }
                try { EnsureAssemblyRestored(app, assembly, asm); assembly.GraphicsRedraw2(); } catch { }
            }
        }

        private static OwnedPartMutation CaptureBaseline(
            ModelDoc2 part, Component2 comp, Body2 beforeCopy, string label, string prefix)
        {
            var union = AfjNativeFeatureTraversal.Union(part);
            var top = AfjNativeFeatureTraversal.Top(part);
            return new OwnedPartMutation
            {
                Part = part,
                Component = comp,
                FrameLabel = label,
                Prefix = prefix,
                BeforeBody = AfjTemporaryBoolean.Copy(beforeCopy),
                OriginalFeatureIds = new HashSet<int>(union.Select(f => f.GetID())),
                BeforeTopTree = top.Select(f => f.GetTypeName2() + "|" + f.Name).ToArray()
            };
        }

        private static void EnsureAssemblyRestored(ISldWorks app, ModelDoc2 assembly, AssemblyDoc asm)
        {
            if (assembly.SketchManager.ActiveSketch != null)
                assembly.SketchManager.InsertSketch(true);
            if (app.IsSame(asm.GetEditTarget(), assembly) != (int)swObjectEquality.swObjectSame)
                asm.EditAssembly();
            if (app.IsSame(app.ActiveDoc, assembly) != (int)swObjectEquality.swObjectSame)
            {
                int err = 0;
                app.ActivateDoc3(assembly.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);
            }
            assembly.ClearSelection2(true);
        }

        private static double VerifyBodyMatchesPreview(Body2 liveNativeBody, Body2 expectedTempBody, string label)
        {
            Body2 copy = AfjTemporaryBoolean.Copy(liveNativeBody);
            AfjTemporaryBoolean.Validate(copy);
            double vol = AfjTemporaryBoolean.Volume(expectedTempBody);
            // Allow tiny NURBS vs sheet-metal bend faceting tolerance (~1e-7 relative or 5e-11 m^3 = 0.05 mm^3)
            // while catching any real missing cut or unintended wall intrusion!
            double tol = Math.Max(5e-11, vol * 2e-6);
            double diff = AfjNativeCutCommit.SymmetricDifference(copy, expectedTempBody);
            if (!AfjTemporaryBoolean.Finite(diff) || diff > tol)
            {
                throw new InvalidOperationException(
                    "APPLY: native NormalCut trên Frame " + label + " lệch so với Preview (delta_mm3=" +
                    (diff * 1e9).ToString("0.####", CultureInfo.InvariantCulture) + ")");
            }
            return diff;
        }

        internal static List<LayerSliceSpec> OrderLoserSlicesForApply(List<LayerSliceSpec> slices)
        {
            if (slices == null) return new List<LayerSliceSpec>();
            return slices
                .OrderBy(s => s.PropagatedFromAnchor ? 1 : 0)
                .ThenBy(s => s.PropagatedHopDistance)
                .ToList();
        }

        private static void ApplyPartSlicesInAssemblyContext(
            ISldWorks app, ModelDoc2 assembly, AssemblyDoc asm, OwnedPartMutation mut,
            LayerStrip[] strips, List<LayerSliceSpec> slices, AfjCutPlan activePlan, Body2 expectedFinalBody,
            AfjNativeApplyReport report, OwnedPartMutation masterMut = null, double[] masterWorldMat = null,
            ImmutableBaseEdgeCache slaveBaseCache = null)
        {
            if (slices == null || slices.Count == 0) return;

            bool isMasterStage = (masterMut == null && slaveBaseCache != null);
            List<LayerSliceSpec> activeSlices = isMasterStage
                ? OrderMasterSlicesForExactSkinFirst(strips, slices, slaveBaseCache)
                : OrderLoserSlicesForApply(slices);
            var sharedMiters = isMasterStage
                ? CreateSharedMiterSeams(app, assembly, asm, mut, strips, activeSlices, slaveBaseCache)
                : null;

            int stepIndex = 0;
            int linkedCount = 0;
            StockEndGuide stockEndGuide = null;
            var ownSeamPoints = new List<OwnSeamSketchPointRecord>();
            for (int sliceIdx = 0; sliceIdx < activeSlices.Count; sliceIdx++)
            {
                LayerSliceSpec sl = activeSlices[sliceIdx];
                LayerStrip strip = strips[sl.StripIndex];
                Body2 liveBodyBefore = AfjTemporaryBoolean.Copy(AfjNativeCutCommit.CurrentBody(mut.Part));

                // Stage 4A: Guard against native air-cuts when earlier native NormalCut features on adjacent strips
                // already cleared 100% of this slice's material. Match strictly by EvidenceId (never by index),
                // wrap in try/catch so a secondary pre-check error never aborts a valid native cut, and rely on
                // final VerifyBodyMatchesPreview + live gap/overlap for exact geometric proof.
                AfjCutOperation matchedOp = null;
                if (activePlan != null && activePlan.Operations != null)
                {
                    var opMatches = activePlan.Operations
                        .Where(op => op != null && string.Equals(op.EvidenceId, sl.EvidenceId, StringComparison.Ordinal))
                        .ToArray();
                    if (opMatches.Length == 1)
                        matchedOp = opMatches[0];
                }
                if (matchedOp != null)
                {
                    try
                    {
                        var singleCheckPlan = new AfjCutPlan();
                        singleCheckPlan.Operations.Add(matchedOp);
                        AfjBooleanResult liveCheck = AfjTemporaryBoolean.Execute(app, liveBodyBefore, singleCheckPlan);
                        double liveRemoved = AfjTemporaryBoolean.Total(liveCheck.Removed);
                        if (liveRemoved <= 1e-12)
                        {
                            Trace.WriteLine("[AFJ-LAYER-APPLY] SKIP_LIVE_EMPTY_SLICE frame=" + mut.FrameLabel +
                                " id=" + sl.EvidenceId + " removed_m3=" + liveRemoved.ToString("R", CultureInfo.InvariantCulture));
                            continue;
                        }
                    }
                    catch (Exception checkEx)
                    {
                        Trace.WriteLine("[AFJ-LAYER-APPLY] LIVE_EMPTY_CHECK_ERROR frame=" + mut.FrameLabel +
                            " id=" + sl.EvidenceId + " proceeding_with_native_cut ex=" + checkEx.Message);
                    }
                }

                double beforeVol = AfjTemporaryBoolean.Volume(liveBodyBefore);
                int beforePlanes = CountRefPlanes(mut.Part);

                EnsureAssemblyRestored(app, assembly, asm);

                // Reacquire the support face and longitudinal base-flange edge before EditPart2.
                Face2 nativeFace = ReacquireLiveSupportFace(mut.Part, strip, sl.UseInnerSkin, mut.OriginalFeatureIds);
                var width = ResolveSliceWidthReferences(app, mut, strip, sl);
                if (width.End == null)
                    width.End = ResolveStockEndFromGuide(mut, strip, stockEndGuide);

                Face2 ctxFace = (mut.Component.GetCorrespondingEntity(nativeFace) ?? mut.Component.GetCorresponding(nativeFace)) as Face2;
                if (ctxFace == null ||
                    app.IsSame(((IEntity)ctxFace).GetComponent(), mut.Component) != (int)swObjectEquality.swObjectSame)
                {
                    throw new InvalidOperationException("APPLY: không ánh xạ được mặt gốc sang ngữ cảnh Component");
                }

                // Resolve two-tier feature-level link candidates BEFORE EditPart2:
                // - Stage 1 (Master): Slave's immutable SMBaseFlange longitudinal edges (or own-part exact sibling edge).
                // - Stage 2 (Slave): Master's already-committed finished solid edges.
                List<ResolvedPeerEdgeLink> peerLinks = new List<ResolvedPeerEdgeLink>();
                if (sl.CornerSupport != null)
                {
                    var support=sl.CornerSupport;
                    var reference=new OwnedPartMutation {Component=support,Part=support.GetModelDoc2() as ModelDoc2};
                    peerLinks=ResolveOneWayPeerLinksForLoserSlice(app,reference,
                        (double[])support.GetTotalTransform(false).ArrayData,strip,sl,AfjManufacturingConventions.AssemblyFitGap);
                    Need(peerLinks.Count>0,"cannot bind support stop to a live edge");
                }
                else if (isMasterStage)
                {
                    if (sharedMiters.TryGetValue(sl, out SharedMiterSeam shared))
                        peerLinks.Add(ResolveSharedMiterLine(mut, shared));
                    else
                        peerLinks = ResolveMasterBaseLinksForWinnerSlice(app, mut, strip, sl, activeSlices, slaveBaseCache, ownSeamPoints);
                }
                else if (masterMut != null)
                {
                    if (sl.PropagatedFromAnchor)
                    {
                        bool straightCut = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;
                        if (straightCut)
                        {
                            var ownSkPtLink = TryResolveOwnSketchPointLink(mut, strip, sl, ownSeamPoints);
                            if (ownSkPtLink != null && ownSkPtLink.Plan.Kind == PeerLinkKind.OwnSketchPointCoincident)
                                peerLinks.Add(ownSkPtLink);

                            if (mut.CreatedFeatureIds.Count > 0 && sl.PolygonNative != null && sl.PolygonNative.Length >= 4)
                            {
                                double normalOff = sl.UseInnerSkin ? strip.Thickness : 0.0;
                                double[] skOriginWorld = TransformPoint(StripNativePoint(strip, sl.CapX, sl.LowV, normalOff), strip.WorldMatrix);
                                double[] q0World = TransformPoint(sl.PolygonNative[1], strip.WorldMatrix);
                                double[] q1World = TransformPoint(sl.PolygonNative[2], strip.WorldMatrix);
                                var ownEdgeLink = TryResolveOwnPartExactCutLink(app, mut, strip, skOriginWorld, q0World, q1World);
                                if (ownEdgeLink != null)
                                    peerLinks.Add(ownEdgeLink);
                            }
                        }
                    }

                    var slaveLinks = ResolveOneWayPeerLinksForLoserSlice(
                        app, masterMut, masterWorldMat, strip, sl, AfjManufacturingConventions.AssemblyFitGap);
                    var faceLink = TryResolveBlockingFaceLink(app, masterMut, masterWorldMat, strip, sl, slaveLinks.FirstOrDefault());
                    if (faceLink != null) peerLinks.Add(faceLink);
                    peerLinks.AddRange(slaveLinks);
                    if (sl.FollowsStepBlockingFace)
                        Need(peerLinks.Count > 0, "APPLY: không tìm được cạnh ổn định trên mặt chặn của vách bậc 2 " + sl.EvidenceId);
                }

                // Enter in-context Part edit inside Assembly (crash-free R60 pattern).
                EnterLayerPartEdit(app, assembly, asm, mut);

                string stepNumber = (++stepIndex).ToString(CultureInfo.InvariantCulture);
                string sketchName = mut.Prefix + "_Sk" + stepNumber;
                int sketchFeatId;
                int sketchStatus, relCount, dimCount, refType;
                bool reverseDir, linkedExternally;
                string linkStageTag = isMasterStage ? "MASTER_BASE_BOUND" : "ONE_WAY_BOUND";

                // 1. Create and fully constrain 2D Sketch on existing ctxFace (0 new Reference Planes!).
                CreateFullyConstrainedLayerSketch(
                    app, assembly, mut, strip, sl,
                    ctxFace, width, peerLinks, linkStageTag,
                    out sketchFeatId, out sketchStatus, out relCount, out refType, out reverseDir, out linkedExternally,
                    out string stockGuideSegment);
                if (linkedExternally) linkedCount++;

                // Close EditPart FIRST before renaming or reading Part-side Feature metadata (exact R59/R60 NameOwned pattern).
                asm.EditAssembly();
                RecordAnyNewPartFeatures(mut);

                Feature skFeatClosed = FindFeatureById(mut.Part, sketchFeatId);
                if (skFeatClosed == null)
                    throw new InvalidOperationException("APPLY: không tìm thấy Sketch vừa đóng trong cây thiết kế Part");
                skFeatClosed.Name = sketchName;
                if (stockEndGuide == null && stockGuideSegment != null)
                    stockEndGuide = new StockEndGuide { SketchId = sketchFeatId, SegmentId = stockGuideSegment };
                if (isMasterStage || sl.SharesStepStation)
                {
                    double[] auxPt = isMasterStage && peerLinks != null
                        ? peerLinks.Select(l => l.AuxSetbackPointNative).FirstOrDefault(p => p != null)
                        : null;
                    RecordMasterSeamSketchPoints(ownSeamPoints, strip, sl, sketchFeatId, auxPt);
                }

                dimCount = 0;
                for (DisplayDimension dd = skFeatClosed.GetFirstDisplayDimension() as DisplayDimension;
                     dd != null;
                     dd = skFeatClosed.GetNextDisplayDimension(dd) as DisplayDimension)
                {
                    dimCount++;
                }

                if (CountRefPlanes(mut.Part) != beforePlanes)
                    throw new InvalidOperationException("APPLY: phát hiện tạo thêm Reference Plane ngoài ý muốn");

                double cutDepth = strip.Thickness + AfjManufacturingConventions.SheetCutOverrun;
                int cutFeatId = CreateNormalCutFeatureInContext(
                    app, assembly, asm, mut, sketchFeatId, reverseDir, cutDepth);

                RecordAnyNewPartFeatures(mut);

                // Validate & name created Cut feature outside EditPart2.
                Feature cutFeat = FindFeatureById(mut.Part, cutFeatId);
                if (cutFeat == null)
                    throw new InvalidOperationException("APPLY: không tìm thấy lệnh Cut vừa tạo trong Part");
                cutFeat.Name = mut.Prefix + "_Cut" + stepNumber;
                bool warning;
                int errCode = cutFeat.GetErrorCode2(out warning);
                var cutData = cutFeat.GetDefinition() as ExtrudeFeatureData2;
                if (errCode != 0 || cutData == null || !cutData.NormalCut ||
                    cutData.GetEndCondition(true) != (int)swEndConditions_e.swEndCondBlind ||
                    Math.Abs(cutData.GetDepth(true) - cutDepth) > 1e-8)
                {
                    throw new InvalidOperationException("APPLY: định nghĩa lệnh Cut-Extrude không đúng chuẩn NormalCut Blind t+0.10mm");
                }

                Body2 afterBody = AfjNativeCutCommit.CurrentBody(mut.Part);
                if (!afterBody.IsSheetMetal())
                    throw new InvalidOperationException("APPLY: mất thuộc tính Sheet Metal sau khi cắt");
                double afterVol = AfjTemporaryBoolean.Volume(AfjTemporaryBoolean.Copy(afterBody));
                if (sl.ExpectedPostCutVolume > 0.0)
                {
                    double stepVolDeltaMm3 = (afterVol - sl.ExpectedPostCutVolume) * 1e9;
                    if (Math.Abs(stepVolDeltaMm3) > 0.05)
                    {
                        Trace.WriteLine(String.Format(
                            CultureInfo.InvariantCulture,
                            "[AFJ-LAYER-APPLY] STEP_VOL_DELTA frame={0} id={1} live_mm3={2:F3} preview_mm3={3:F3} delta_mm3={4:+0.000;-0.000;0.000}",
                            mut.FrameLabel, sl.EvidenceId, afterVol * 1e9, sl.ExpectedPostCutVolume * 1e9, stepVolDeltaMm3));
                    }
                }

                // Re-verify closed sketch remains swFullyConstrained (3) with 0 dangling & 0 overdefining after Cut!
                Feature skFeat = FindFeatureById(mut.Part, sketchFeatId);
                Sketch skPost = skFeat == null ? null : skFeat.GetSpecificFeature2() as Sketch;
                if (skPost == null ||
                    skPost.GetConstrainedStatus() != (int)swConstrainedStatus_e.swFullyConstrained ||
                    skPost.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swDangling) != 0 ||
                    skPost.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swOverDefining) != 0)
                {
                    throw new InvalidOperationException("APPLY: Sketch không giữ được trạng thái Fully Constrained (status=3) sau khi cắt");
                }

                report.Cuts.Add(new AfjNativeCutEvidence
                {
                    Frame = mut.FrameLabel,
                    EvidenceId = sl.EvidenceId,
                    FeatureName = cutFeat.Name,
                    FeatureType = cutFeat.GetTypeName2(),
                    UnderlyingType = cutFeat.GetTypeName(),
                    DepthPolicy = Policy,
                    EndCondition = cutData.GetEndCondition(true),
                    DepthMetres = cutData.GetDepth(true),
                    NormalCut = cutData.NormalCut,
                    OptimizeGeometry = cutData.OptimizeGeometry,
                    FlipSideToCut = cutData.FlipSideToCut,
                    ReverseDirection = cutData.ReverseDirection,
                    RemovedCubicMetres = Math.Max(0.0, beforeVol - afterVol),
                    PlanCutterLengthMetres = cutDepth,
                    NativeActualDepthMetres = cutData.GetDepth(true),
                    NativeRepresentation = "FACE_ATTACHED_LAYER_NORMAL_SHEET_SLICE",
                    SketchName = sketchName,
                    SketchSupport = "EXISTING_PART_FACE2",
                    SketchReferenceType = refType,
                    SketchConstrainedStatus = sketchStatus,
                    SketchRelationCount = relCount,
                    SketchDrivingDimensions = dimCount,
                    NewReferencePlanes = 0,
                    SketchObservedReferenceType = refType,
                    SketchObservedReferenceIsFace = true,
                    SketchPlaneVerified = true
                });
            }

            if (isMasterStage)
            {
                Trace.WriteLine("[AFJ-LAYER-LINK] MASTER_BASE_COMMITTED frame=" + mut.FrameLabel +
                    " slave_base=" + slaveBaseCache.SlaveMut.FrameLabel + " linked_slices=" + linkedCount + "/" + stepIndex);
            }
            else if (masterMut != null)
            {
                Trace.WriteLine("[AFJ-LAYER-LINK] SLAVE_COMMITTED frame=" + mut.FrameLabel +
                    " master=" + masterMut.FrameLabel + " linked_slices=" + linkedCount + "/" + stepIndex);
            }

            VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(mut.Part), expectedFinalBody, mut.FrameLabel);
        }

        private static void EnterLayerPartEdit(ISldWorks app, ModelDoc2 assembly, AssemblyDoc asm, OwnedPartMutation mut)
        {
            assembly.ClearSelection2(true);
            if (!mut.Component.Select4(false, null, false))
                throw new InvalidOperationException("APPLY: không chọn được Component " + mut.FrameLabel);
            int editInfo = 0;
            asm.EditPart2(true, false, ref editInfo);
            if (app.IsSame(asm.GetEditTarget(), mut.Part) != (int)swObjectEquality.swObjectSame)
                throw new InvalidOperationException("APPLY: không vào được chế độ EditPart cho Frame " + mut.FrameLabel);
        }

        private static Face2 ReacquireLiveSupportFace(
            ModelDoc2 part, LayerStrip strip, bool useInnerSkin, HashSet<int> originalFeatureIds)
        {
            Body2 live = AfjNativeCutCommit.CurrentBody(part);
            double targetSupport = LayerMath.Dot(strip.A, strip.Normal) + (useInnerSkin ? strip.Thickness : 0.0);
            double[] seed = LayerMath.Add(strip.SupportSeedNative, LayerMath.Mul(strip.Normal, useInnerSkin ? strip.Thickness : 0.0));

            var matches = new List<Face2>();
            foreach (Face2 f in ArrayOf(live.GetFaces()).OfType<Face2>())
            {
                if (!PlaneMatches(f, strip.Normal, targetSupport, 2e-6)) continue;
                if (FaceContainsPoint(f, seed, 5e-5))
                    matches.Add(f);
            }

            if (matches.Count == 0)
            {
                // Fallback to largest planar face on that exact skin plane owned by pre-transaction features.
                foreach (Face2 f in ArrayOf(live.GetFaces()).OfType<Face2>())
                {
                    if (!PlaneMatches(f, strip.Normal, targetSupport, 2e-6)) continue;
                    Feature owner = f.GetFeature() as Feature;
                    if (owner != null && originalFeatureIds.Contains(owner.GetID()))
                        matches.Add(f);
                }
            }

            if (matches.Count == 0)
                throw new InvalidOperationException("APPLY: không tìm thấy mặt phẳng Face2 gốc của lớp " + strip.Index);
            return matches.OrderByDescending(f => f.GetArea()).First();
        }

        private static string SegmentObjectId(SketchSegment segment)
        {
            object rawId = segment.GetID();
            var raw = rawId as Array;
            return raw == null
                ? Convert.ToString(rawId, CultureInfo.InvariantCulture)
                : String.Join(",", raw.Cast<object>().Select(o => Convert.ToString(o, CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// SOLIDWORKS API: SketchSegment handles returned directly by CreateLine inside Assembly EditPart2
        /// are NOT accepted by RelationManager.AddRelation. Reacquire the exact handles from the ACTIVE
        /// Assembly-context Sketch inventory by native segment ID (same pattern as AfjUParametricSketchWriter.Reacquire).
        /// </summary>
        private static SketchSegment[] ReacquireSegmentsById(Sketch activeSketch, SketchSegment[] aliases)
        {
            var raw = activeSketch.GetSketchSegments() as Array;
            if (raw == null)
                throw new InvalidOperationException("APPLY: không đọc được danh sách đoạn thẳng của Sketch đang mở");
            var all = raw.Cast<object>().OfType<SketchSegment>().ToArray();
            var result = new SketchSegment[aliases.Length];
            for (int i = 0; i < aliases.Length; i++)
            {
                if (aliases[i] == null) continue;
                string id = SegmentObjectId(aliases[i]);
                var hits = all.Where(s => SegmentObjectId(s) == id).ToArray();
                if (hits.Length != 1 || !(hits[0] is SketchLine))
                    throw new InvalidOperationException("APPLY: không truy xuất lại được đoạn thẳng Sketch theo ID " + id);
                result[i] = hits[0];
            }
            return result;
        }

        private static string CreateFullyConstrainedLayerSketch(
            ISldWorks app, ModelDoc2 assembly, OwnedPartMutation mut, LayerStrip strip, LayerSliceSpec sl,
            Face2 ctxFace, SliceWidthReferences width,
            List<ResolvedPeerEdgeLink> peerLinks, string linkStageTag,
            out int sketchFeatId, out int sketchStatus, out int relCount, out int refType,
            out bool reverseCutDir, out bool linkedExternally, out string stockGuideSegment, bool constructionOnly = false)
        {
            linkedExternally = false;
            stockGuideSegment = null;
            assembly.ClearSelection2(true);
            if (!((IEntity)ctxFace).Select4(false, null))
                throw new InvalidOperationException("APPLY: không chọn được Face2 để mở Sketch");

            assembly.SketchManager.InsertSketch(true);
            Sketch sketch = assembly.SketchManager.ActiveSketch;
            if (sketch == null || sketch.Is3D())
                throw new InvalidOperationException("APPLY: không mở được 2D Sketch trên Face2");

            Feature activeSkFeat = sketch as Feature;
            if (activeSkFeat == null)
                throw new InvalidOperationException("APPLY: Sketch không có giao diện Feature");

            // Record the Sketch feature ID from the ACTIVE Assembly-context Sketch (same native ID in Part)
            // immediately for guaranteed rollback safety. No Part-side rename while EditPart2 is open!
            sketchFeatId = activeSkFeat.GetID();
            if (!mut.OriginalFeatureIds.Contains(sketchFeatId) && !mut.CreatedFeatureIds.Contains(sketchFeatId))
                mut.CreatedFeatureIds.Add(sketchFeatId);

            refType = 0;
            object refEnt = sketch.GetReferenceEntity(ref refType);
            if (!(refEnt is Face2))
                throw new InvalidOperationException("APPLY: Sketch không gắn trực tiếp trên Face2");

            MathTransform modelToSketch = sketch.ModelToSketchTransform;
            MathTransform sketchToModel = modelToSketch == null ? null : modelToSketch.Inverse() as MathTransform;
            if (sketchToModel == null)
                throw new InvalidOperationException("APPLY: thiếu ma trận biến đổi Sketch");

            double[] skToPartMat = (double[])sketchToModel.ArrayData;
            double[] partToSkMat = (double[])modelToSketch.ArrayData;
            double[] partToWorldMat = strip.WorldMatrix;

            // Compute sketch normal in Part space to determine FeatureCut4 ReverseDirection!
            double[] skOriginPart = TransformPoint(new double[3], skToPartMat);
            double[] skNormalPart = LayerMath.Unit(LayerMath.Sub(TransformPoint(new[] { 0d, 0d, 1d }, skToPartMat), skOriginPart));
            reverseCutDir = AfjNativeCutCommit.ReverseForAlignment(LayerMath.Dot(skNormalPart, sl.CutDirectionNative));

            double x0 = sl.Intercept + sl.Slope * sl.LowV;
            double x1 = sl.Intercept + sl.Slope * sl.HighV;
            double normalOff = sl.UseInnerSkin ? strip.Thickness : 0.0;
            // Follow the original stock end, including after an earlier slice trims away its closing edge.
            SketchSegment gCap = TryAnchorClosureToStockEnd(assembly, sketch, strip, sl, width.End, partToSkMat,
                out double[] capGuideStart, out double[] capGuideEnd);
            bool stockAnchored = gCap != null;
            double endReach = strip.High - strip.ProtectedAxialBound + strip.Thickness + strip.DefaultRadius;
            double capX = stockAnchored ? sl.CapX : Math.Max(sl.CapX, Math.Max(x0, x1) + endReach);
            double[][] q = new[]
            {
                StripNativePoint(strip, capX, sl.LowV, normalOff), sl.PolygonNative[1],
                sl.PolygonNative[2], StripNativePoint(strip, capX, sl.HighV, normalOff)
            }.Select(pt => TransformPoint(pt, partToSkMat)).ToArray();
            if (q.Any(pt => Math.Abs(pt[2]) > 1e-6))
                throw new InvalidOperationException("APPLY: biên dạng cắt không nằm trên mặt phẳng Face2");

            bool straightCut = Math.Abs((sl.Intercept + sl.Slope * sl.HighV) - (sl.Intercept + sl.Slope * sl.LowV)) <= 1e-7;

            double[] seamMiddle = LayerMath.Mul(LayerMath.Add(q[1], q[2]), 0.5);
            double[] capMiddle = LayerMath.Mul(LayerMath.Add(q[0], q[3]), 0.5);
            // Seed off the seam midpoint so a later mating guide at that exact
            // point does not merge with this construction line's endpoint.
            if (!stockAnchored)
            {
                double[] capSeedShift = LayerMath.Mul(LayerMath.Unit(LayerMath.Sub(capMiddle, seamMiddle)), 0.003);
                capGuideStart = LayerMath.Add(seamMiddle, capSeedShift);
                capGuideEnd = LayerMath.Add(capMiddle, capSeedShift);
            }

            SketchSegment l0, l1, l2, l3;

            bool oldAddToDb = assembly.SketchManager.AddToDB;
            try
            {
                assembly.SketchManager.AddToDB = true;
                l0 = assembly.SketchManager.CreateLine(q[0][0], q[0][1], 0, q[1][0], q[1][1], 0); // P0 -> Q0 (low longitudinal)
                l1 = assembly.SketchManager.CreateLine(q[1][0], q[1][1], 0, q[2][0], q[2][1], 0); // Q0 -> Q1 (cut seam)
                l2 = assembly.SketchManager.CreateLine(q[2][0], q[2][1], 0, q[3][0], q[3][1], 0); // Q1 -> P1 (high longitudinal)
                l3 = assembly.SketchManager.CreateLine(q[3][0], q[3][1], 0, q[0][0], q[0][1], 0); // P1 -> P0 (outer cap)
                if (l0 == null || l1 == null || l2 == null || l3 == null)
                    throw new InvalidOperationException("APPLY: không tạo được đoạn thẳng biên dạng Sketch");

                if (!stockAnchored)
                {
                    gCap = assembly.SketchManager.CreateLine(capGuideStart[0], capGuideStart[1], 0, capGuideEnd[0], capGuideEnd[1], 0);
                    if (gCap == null) throw new InvalidOperationException("APPLY: không tạo được đường gióng dọc G_cap");
                    gCap.ConstructionGeometry = true;
                }
            }
            finally
            {
                assembly.SketchManager.AddToDB = oldAddToDb;
            }

            // Reacquire ALL relation handles from the ACTIVE Assembly-context Sketch (R59/R60 Reacquire pattern).
            sketch = assembly.SketchManager.ActiveSketch;
            if (sketch == null || ((Feature)sketch).GetID() != sketchFeatId)
                throw new InvalidOperationException("APPLY: Sketch đang mở không còn là Sketch vừa tạo");
            var re = ReacquireSegmentsById(sketch, new[] { l0, l1, l2, l3, gCap });
            l0 = re[0]; l1 = re[1]; l2 = re[2]; l3 = re[3]; gCap = re[4];
            Trace.WriteLine("[AFJ-LAYER-SKETCH] CONTEXT_HANDLES_REACQUIRED feature_id=" + sketchFeatId +
                " anchor=SEAM_MIDPOINT straight=" + straightCut);

            // 1. Close the 4-line loop P0-Q0-Q1-P1:
            var loop = new[] { l0, l1, l2, l3 };
            for (int i = 0; i < 4; i++)
            {
                SketchPoint endI = SegEnd(loop[i]);
                SketchPoint startNext = SegStart(loop[(i + 1) % 4]);
                if (app.IsSame(endI, startNext) != (int)swObjectEquality.swObjectSame)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, endI, startNext);
            }

            double[] gCapDirSk = LayerMath.Unit(LayerMath.Sub(capGuideEnd, capGuideStart));
            double[] capTextSk = LayerMath.Add(
                LayerMath.Mul(LayerMath.Add(capGuideStart, capGuideEnd), 0.5),
                new[] { -gCapDirSk[1] * 0.004, gCapDirSk[0] * 0.004, 0.0 });
            double[] midCapWorld = TransformPoint(TransformPoint(capTextSk, skToPartMat), partToWorldMat);
            double[] midL0World = TransformPoint(TransformPoint(LayerMath.Mul(LayerMath.Add(q[0], q[1]), 0.5), skToPartMat), partToWorldMat);
            double[] midL2World = TransformPoint(TransformPoint(LayerMath.Mul(LayerMath.Add(q[2], q[3]), 0.5), skToPartMat), partToWorldMat);
            // The two sides follow the existing 3D section edges. Leave the seam's axial DOFs for the joint links.
            var longitudinalEdge = width.Low.Near.Edge;
            var stockEndEdge = width.End?.Entity as Edge;
            if (stockEndEdge != null && IsRelationAllowed(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, l3, stockEndEdge))
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, l3, stockEndEdge);
            else
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l3, longitudinalEdge);
            Func<double, double[]> atCap = v => TransformPoint(StripNativePoint(strip, capX, v, normalOff), partToSkMat);
            Func<double[], double[]> toWorld = p => TransformPoint(TransformPoint(p, skToPartMat), partToWorldMat);
            BindWidthBoundary(app, assembly, sketch, width.Low, sl.LowV, l0, SegStart(l0), l3,
                atCap, toWorld, sl.EvidenceId + ":LOW");
            BindWidthBoundary(app, assembly, sketch, width.High, sl.HighV, l2, SegEnd(l2), l3,
                atCap, toWorld, sl.EvidenceId + ":HIGH");

            // 3. Remaining 2 axial DOFs (x0 and x1 of cut seam l1):
            //    - Stage 1 (Master): links to Slave's immutable SMBaseFlange longitudinal edges (or own-part sibling edge).
            //    - Stage 2 (Slave): links strictly one-way (->) to Master's committed live solid edges.
            //    - Fallback: own-part fixed dims only if no candidate link is accepted by SolidWorks.
            if (peerLinks != null)
            {
                foreach (var link in peerLinks)
                {
                    if (TryConstrainCutSeamToPeerEdge(
                        app, assembly, sketch, sketchFeatId, strip, sl,
                        l0, l1, l2, longitudinalEdge, q, partToSkMat, skToPartMat, partToWorldMat, link, linkStageTag))
                    {
                        linkedExternally = true;
                        break;
                    }
                }
            }

            if (stockAnchored || linkedExternally)
            {
                if (!stockAnchored)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_ATMIDDLE, SegStart(gCap), l1);
                AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PARALLEL, gCap, longitudinalEdge);
                bool directEnd = stockAnchored && width.End.Entity is Edge;
                AddSketchRelation(sketch, directEnd ? (int)swConstraintType_e.swConstraintType_ATMIDDLE :
                    (int)swConstraintType_e.swConstraintType_COINCIDENT, SegEnd(gCap), l3);
                double capLength = capX - (stockAnchored ? width.End.Station : 0.5 * (x0 + x1));
                AddAlignedSegmentLengthDimension(assembly, gCap, midCapWorld, capLength);
                if (directEnd) stockGuideSegment = SegmentObjectId(gCap);
                string closureSource = directEnd ? "STOCK_EDGE" : stockAnchored ? "STOCK_GUIDE" : "SEAM_REACH";
                Trace.WriteLine("[AFJ-CLOSURE] " + closureSource + " " + sl.EvidenceId +
                    " allowance_mm=" + (capLength * 1000).ToString("F3", CultureInfo.InvariantCulture));
            }

            if (!linkedExternally)
            {
                Need(sl.CornerSupport == null, "missing live corner support reference");
                Need(!sl.FollowsStepBlockingFace, "APPLY: Sketch vách bậc 2 không giữ được liên kết với mặt chặn");
                Need(!constructionOnly && (peerLinks == null || peerLinks.All(link => link.SharedMiterLine == null)),
                    "APPLY: không tạo được ràng buộc với đường giao chung cho " + sl.EvidenceId);
                Trace.WriteLine("[AFJ-LAYER-LINK] FALLBACK_LOCAL_DIM slice=" + sl.EvidenceId);
                if (!stockAnchored)
                {
                    var guideEnd = SegEnd(gCap);
                    Need(guideEnd.SetCoords(capMiddle[0], capMiddle[1], 0.0), "APPLY: không thể đặt cạnh đóng biên dạng cắt");
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_FIXED, gCap);
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_COINCIDENT, guideEnd, l3);
                }
                AddSegmentLengthDimension(assembly, l0, midL0World, Math.Abs(capX - x0));
                if (straightCut)
                    AddSketchRelation(sketch, (int)swConstraintType_e.swConstraintType_PERPENDICULAR, l1, longitudinalEdge);
                else
                    AddSegmentLengthDimension(assembly, l2, midL2World, Math.Abs(capX - x1));
            }

            // Verify exact vertex coordinates did not drift and Sketch is 100% FullyConstrained (status == 3)!
            for (int i = 0; i < 4; i++)
            {
                SketchPoint sp = SegStart(loop[i]);
                double drift = LayerMath.Norm(LayerMath.Sub(new[] { sp.X, sp.Y, 0.0 }, new[] { q[i][0], q[i][1], 0.0 }));
                if (drift > 1e-6)
                    throw new InvalidOperationException("APPLY: ràng buộc hình học làm dịch chuyển đỉnh Sketch thứ " + i);
            }

            string seamId = null;
            if (constructionOnly)
            {
                foreach (var segment in loop)
                    segment.ConstructionGeometry = true;
                seamId = SegmentObjectId(l1);
            }
            sketchStatus = sketch.GetConstrainedStatus();
            int dangling = sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swDangling);
            int overDef = sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swOverDefining);
            relCount = sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swAll);
            Trace.WriteLine("[AFJ-LAYER-SKETCH] STATUS feature_id=" + sketchFeatId + " status=" + sketchStatus +
                " relations=" + relCount + " dangling=" + dangling + " overdefining=" + overDef);
            if (sketchStatus != (int)swConstrainedStatus_e.swFullyConstrained)
            {
                var lines = ArrayOf(sketch.GetSketchSegments()).OfType<SketchSegment>().ToArray();
                Trace.WriteLine("[AFJ-SKETCH-PROBE] " + sl.EvidenceId + " active_auto_solve=" + sketch.GetAutomaticSolve());
                foreach (var line in lines)
                {
                    var start = SegStart(line);
                    var end = SegEnd(line);
                    string relations = String.Join(",", ArrayOf(line.GetRelations()).OfType<SketchRelation>().Select(r => r.GetRelationType()));
                    Trace.WriteLine(FormattableString.Invariant($"[AFJ-SKETCH-PROBE] line={SegmentObjectId(line)} construction={line.ConstructionGeometry} status={line.Status} start={start.X * 1000:F4},{start.Y * 1000:F4}:{start.Status} end={end.X * 1000:F4},{end.Y * 1000:F4}:{end.Status} relations={relations}"));
                }
                foreach (var point in ArrayOf(sketch.GetSketchPoints2()).OfType<SketchPoint>())
                {
                    var relations = ArrayOf(point.GetRelations()).OfType<SketchRelation>().Select(r => r.GetRelationType());
                    Trace.WriteLine(FormattableString.Invariant($"[AFJ-SKETCH-PROBE] point={point.X * 1000:F4},{point.Y * 1000:F4}:{point.Status} relations={String.Join(",", relations)}"));
                }
            }

            // Close the active Sketch before returning (caller leaves EditPart2 next).
            assembly.SketchManager.InsertSketch(true);

            if (sketchStatus != (int)swConstrainedStatus_e.swFullyConstrained || dangling != 0 || overDef != 0)
            {
                throw new InvalidOperationException(
                    "APPLY: Sketch chưa Fully Constrained (status=" + sketchStatus +
                    ", dangling=" + dangling + ", overdefining=" + overDef + ")");
            }
            return seamId;
        }

        private static SketchPoint SegStart(SketchSegment seg)
        {
            return ((SketchLine)seg).GetStartPoint2() as SketchPoint;
        }

        private static SketchPoint SegEnd(SketchSegment seg)
        {
            return ((SketchLine)seg).GetEndPoint2() as SketchPoint;
        }

        private static SketchRelation AddSketchRelation(Sketch sketch, int relationType, params object[] entities)
        {
            var wrapped = entities.Select(e => new DispatchWrapper(e)).ToArray();
            SketchRelation rel = sketch.RelationManager.AddRelation(wrapped, relationType) as SketchRelation;
            if (rel == null)
            {
                string allowed = "";
                try
                {
                    var values = sketch.RelationManager.GetAllowedRelations(wrapped) as Array;
                    if (values != null)
                        allowed = String.Join(",", values.Cast<object>().Select(o => Convert.ToString(o, CultureInfo.InvariantCulture)));
                }
                catch (Exception ex)
                {
                    allowed = "ERR:" + ex.GetType().Name;
                }
                string types = String.Join(",", entities.Select(e => e == null ? "null" : e.GetType().Name));
                Trace.WriteLine("[AFJ-LAYER-SKETCH] RELATION_FAILED type=" + relationType + " entities=" + types + " allowed=" + allowed);
                throw new InvalidOperationException(
                    "APPLY: không tạo được ràng buộc hình học loại " + relationType + " (allowed=" + allowed + ")");
            }
            return rel;
        }

        private static Dimension AddSegmentLengthDimension(
            ModelDoc2 assembly, SketchSegment seg, double[] textWorld, double expectedLength)
        {
            assembly.ClearSelection2(true);
            if (!seg.Select4(false, null))
                throw new InvalidOperationException("APPLY: không chọn được đoạn thẳng để ghi kích thước");
            DisplayDimension disp = assembly.AddDimension2(textWorld[0], textWorld[1], textWorld[2]) as DisplayDimension;
            Dimension dim = disp == null ? null : disp.GetDimension2(0) as Dimension;
            if (dim == null || dim.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving ||
                Math.Abs(Math.Abs(dim.SystemValue) - expectedLength) > 1e-5)
            {
                throw new InvalidOperationException(
                    "APPLY: kích thước dẫn động không khớp giá trị tính toán (expected=" +
                    expectedLength.ToString("R", CultureInfo.InvariantCulture) + ")");
            }
            assembly.ClearSelection2(true);
            return dim;
        }

        private static Feature ExecuteNormalCutFeature4(
            ModelDoc2 assembly, bool reverse, double cutDepth, bool optimizeGeometry)
        {
            return assembly.FeatureManager.FeatureCut4(
                true,
                false,
                reverse,
                (int)swEndConditions_e.swEndCondBlind,
                (int)swEndConditions_e.swEndCondBlind,
                cutDepth,
                cutDepth,
                false, false, false, false,
                0.0, 0.0,
                false, false, false, false,
                true,  // NormalCut = true!
                true,
                true,
                false, false, false,
                (int)swStartConditions_e.swStartSketchPlane,
                0.0,
                false,
                optimizeGeometry);
        }

        private static int CreateNormalCutFeatureInContext(
            ISldWorks app, ModelDoc2 assembly, AssemblyDoc asm, OwnedPartMutation mut,
            int sketchFeatId, bool reverse, double cutDepth)
        {
            assembly.ClearSelection2(true);
            if (!mut.Component.Select4(false, null, false))
                throw new InvalidOperationException("APPLY: không chọn được Component để tạo Cut-Extrude");
            int info = 0;
            asm.EditPart2(true, false, ref info);
            try
            {
                Feature nativeSk = FindFeatureById(mut.Part, sketchFeatId);
                Feature ctxSk = nativeSk == null ? null : mut.Component.GetCorresponding(nativeSk) as Feature;
                if (ctxSk == null)
                    throw new InvalidOperationException("APPLY: không tìm thấy Sketch vừa tạo trong ngữ cảnh Component");

                assembly.ClearSelection2(true);
                if (!ctxSk.Select2(false, 0))
                    throw new InvalidOperationException("APPLY: không chọn được Sketch để cắt");

                Feature returned = ExecuteNormalCutFeature4(assembly, reverse, cutDepth, false);
                if (returned == null)
                {
                    Trace.WriteLine("[AFJ-LAYER-APPLY] NORMAL_CUT_OPTIMIZE_GEOMETRY_FALLBACK frame=" + mut.FrameLabel +
                        " sketch_id=" + sketchFeatId + " depth_mm=" + (cutDepth * 1000.0).ToString("F3", CultureInfo.InvariantCulture));
                    assembly.ClearSelection2(true);
                    if (ctxSk.Select2(false, 0))
                        returned = ExecuteNormalCutFeature4(assembly, reverse, cutDepth, true);
                }

                if (returned == null)
                    throw new InvalidOperationException("APPLY: FeatureCut4(NormalCut=true) trả về null");

                Feature nativeCut = mut.Part.Extension.GetCorresponding2(returned) as Feature ??
                                    FindFeatureById(mut.Part, returned.GetID());
                if (nativeCut == null)
                    throw new InvalidOperationException("APPLY: không truy xuất được Feature Cut trong Part");

                int cutId = nativeCut.GetID();
                if (!mut.OriginalFeatureIds.Contains(cutId) && !mut.CreatedFeatureIds.Contains(cutId))
                    mut.CreatedFeatureIds.Add(cutId);
                return cutId;
            }
            finally
            {
                asm.EditAssembly();
                assembly.ClearSelection2(true);
            }
        }

        private static void RecordAnyNewPartFeatures(OwnedPartMutation mut)
        {
            foreach (Feature f in AfjNativeFeatureTraversal.Union(mut.Part))
            {
                int id = f.GetID();
                if (!mut.OriginalFeatureIds.Contains(id) && !mut.CreatedFeatureIds.Contains(id))
                    mut.CreatedFeatureIds.Add(id);
            }
        }

        private static Feature FindFeatureById(ModelDoc2 part, int id)
        {
            foreach (Feature f in AfjNativeFeatureTraversal.Union(part))
                if (f.GetID() == id) return f;
            return null;
        }

        private static int CountRefPlanes(ModelDoc2 part)
        {
            return AfjNativeFeatureTraversal.Union(part).Count(f => f.GetTypeName2() == "RefPlane");
        }

        private static bool RollbackPartMutations(
            ISldWorks app, ModelDoc2 assembly, OwnedPartMutation mut, AfjNativeApplyReport report)
        {
            if (mut == null) return true;
            try
            {
                RecordAnyNewPartFeatures(mut);
                if (mut.CreatedFeatureIds.Count == 0)
                {
                    VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(mut.Part), mut.BeforeBody, mut.FrameLabel);
                    report.Rollback.Add(mut.Prefix + ": UNCHANGED_NO_MUTATION");
                    return true;
                }

                int err = 0;
                app.ActivateDoc3(mut.Part.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);

                // Delete newly created Cut features first (with swDelete_Absorbed), then any remaining owned sketches.
                for (int pass = 0; pass < 32; pass++)
                {
                    var remaining = AfjNativeFeatureTraversal.Union(mut.Part)
                        .Where(f => mut.CreatedFeatureIds.Contains(f.GetID()))
                        .ToArray();
                    if (remaining.Length == 0) break;

                    // Prefer deleting Cut features first; skip automatic passive SheetMetal companions that vanish with the Cut.
                    Feature target = remaining.LastOrDefault(f =>
                    {
                        string t = f.GetTypeName2();
                        return t == "Cut" || (t == "ICE" && f.GetTypeName() == "Cut");
                    }) ?? remaining.LastOrDefault(f => f.GetTypeName2() == "ProfileFeature") ?? remaining.Last();

                    string tName = target.GetTypeName2();
                    string uName = tName == "ICE" ? target.GetTypeName() : tName;
                    mut.Part.ClearSelection2(true);
                    if (!target.Select2(false, 0)) break;
                    int delOpts = uName == "Cut" ? (int)swDeleteSelectionOptions_e.swDelete_Absorbed : 0;
                    mut.Part.Extension.DeleteSelection2(delOpts);
                }

                mut.Part.EditRebuild3();
                VerifyBodyMatchesPreview(AfjNativeCutCommit.CurrentBody(mut.Part), mut.BeforeBody, mut.FrameLabel);
                if (AfjNativeFeatureTraversal.Union(mut.Part).Any(f => mut.CreatedFeatureIds.Contains(f.GetID())) ||
                    !AfjNativeFeatureTraversal.Top(mut.Part).Select(f => f.GetTypeName2() + "|" + f.Name)
                        .SequenceEqual(mut.BeforeTopTree))
                    throw new InvalidOperationException("Cây Feature của Part chưa trở về trước lần cắt.");
                report.Rollback.Add(mut.Prefix + ": OWNED_FEATURES_REMOVED_GEOMETRY_RESTORED");
                return true;
            }
            catch (Exception ex)
            {
                report.Rollback.Add(mut.Prefix + ": ROLLBACK_UNVERIFIED " + ex.Message);
                Trace.WriteLine("[AFJ-LAYER-ROLLBACK] FAILED " + ex);
                return false;
            }
            finally
            {
                try
                {
                    int err = 0;
                    app.ActivateDoc3(assembly.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);
                }
                catch { }
            }
        }

        #endregion
    }
}
