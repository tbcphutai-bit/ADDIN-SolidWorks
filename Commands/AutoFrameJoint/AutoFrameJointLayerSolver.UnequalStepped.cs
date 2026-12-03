using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands.AutoFrameJoint
{
    /// <summary>
    /// Isolated partial extension of <see cref="AutoFrameJointLayerSolver"/> for non-orthogonal
    /// unequal-width (<c>lenL &gt; lenW</c>) and generalized Option 4B flush-bevel profiles
    /// (stepped stairs, C-channel inward lips, Hat/Omega/Z wings).
    /// Zero changes to orthogonal 90-degree solver (<see cref="AutoFrameJointGhostPreview"/>).
    /// </summary>
    internal static partial class AutoFrameJointLayerSolver
    {
        #region Pure-Math Kernel for Unequal Inner-Wall Setback & Generalized 4B Flush Bevel (COM-Free)

        internal static class UnequalSteppedMath
        {
            /// <summary>
            /// Computes the exact straight 90-degree axial cutoff <paramref name="xCutInner"/> for a Winner
            /// near-branch strip (e.g. inner wall S0) when Loser's miter web is wider than Winner's
            /// (<c>HasButtClosureL == true</c>).
            /// Trims Winner's near wall back to Loser's inner wall so that across its full thickness
            /// (including adjacent bend tangency allowance <paramref name="bendExtraTowardWeb"/>),
            /// every point satisfies <c>vL_fromNear &lt;= min(loserInnerWallThickness, loserNearTangencyOffset - fitGap)</c>.
            /// Works uniformly for acute (&lt;90), right (90), and obtuse (&gt;90) interior angles.
            /// </summary>
            internal static bool TryComputeWinnerInnerWallSetback(
                double[] wBase, double[] wAxis, double[] wU, double[] wNormal,
                double wPhysMinV, double wPhysMaxV, double wThickness,
                double[] uWToFar, double bendExtraTowardWeb,
                double[] pLNearOuter, double[] uLToFar,
                double loserInnerWallThickness, double loserNearTangencyOffset, double fitGap,
                out double xCutInner)
            {
                xCutInner = 0.0;
                double denom = LayerMath.Dot(wAxis, uLToFar);
                if (denom <= 1e-4) return false;

                double targetFromNear = Math.Min(loserInnerWallThickness, loserNearTangencyOffset - fitGap);
                if (!LayerMath.Finite(targetFromNear)) return false;

                double extra = bendExtraTowardWeb > 1e-9 ? bendExtraTowardWeb : 0.0;
                double normalDotToFar = LayerMath.Dot(wNormal, uWToFar);
                double[] wSamples = extra > 1e-9
                    ? (normalDotToFar >= 0.0
                        ? new[] { 0.0, wThickness, wThickness + extra }
                        : new[] { -extra, 0.0, wThickness })
                    : new[] { 0.0, wThickness };

                double minX = double.PositiveInfinity;
                foreach (double v in new[] { wPhysMinV, wPhysMaxV })
                {
                    foreach (double w in wSamples)
                    {
                        double[] basePt = LayerMath.Add(
                            wBase,
                            LayerMath.Add(LayerMath.Mul(wU, v), LayerMath.Mul(wNormal, w)));
                        double x = (targetFromNear - LayerMath.Dot(LayerMath.Sub(basePt, pLNearOuter), uLToFar)) / denom;
                        if (!LayerMath.Finite(x)) return false;
                        if (x < minX) minX = x;
                    }
                }

                if (!LayerMath.Finite(minX)) return false;
                xCutInner = minX;
                return true;
            }

            /// <summary>
            /// Backward-compatible outward-only stepped-outer wrapper (<c>allowInwardBevel = false</c>).
            /// </summary>
            internal static bool TryComputeSteppedOuterFlushCut(
                double[] wBase, double[] wAxis, double[] wU, double[] wNormal,
                double wPhysMinV, double wPhysMaxV, double wThickness,
                double[] farWorld, double[] uWToFar, double[] nLOuter,
                out double intercept, out double slope, out bool isBeveled)
            {
                return TryComputeFlushPlaneCut(
                    wBase, wAxis, wU, wNormal,
                    wPhysMinV, wPhysMaxV, wThickness,
                    farWorld, uWToFar, nLOuter,
                    false,
                    out intercept, out slope, out isBeveled);
            }

            /// <summary>
            /// Generalized Option 4B flush-plane cut solver for non-orthogonal Winner branch strips
            /// (<c>hops &gt;= 2</c>, e.g. stepped stairs S3/S4/S5, C-channel inward horizontal lips, Hat/Z wings):
            /// - Horizontal / oblique strips (<c>|Dot(wU, uWOutward)| &gt; 0.05</c>) cut beveled strictly along
            ///   the peer reference plane <c>(P - planePointWorld).planeNormal = 0</c>, producing a flush edge
            ///   with <c>NormalCut = true</c> across all angles (including near-90 deg such as 88/92 deg).
            /// - Vertical / parallel walls (<c>|Dot(wU, uWOutward)| &lt;= 0.05</c>):
            ///   * Outward-stepping walls (<c>maxReach &gt; 1 mm</c>, e.g. fr02:S4) align their outermost skin
            ///     flush to the peer plane (<c>slope = 0</c>).
            ///   * Inward-recessed walls (<c>allowInwardBevel &amp;&amp; maxReach &lt;= 1 mm</c>, e.g. a lip hanging
            ///     off an inward beveled flange) use <c>min</c> across thickness <c>[0, t]</c> so neither skin
            ///     protrudes past the peer plane.
            /// </summary>
            internal static bool TryComputeFlushPlaneCut(
                double[] wBase, double[] wAxis, double[] wU, double[] wNormal,
                double wPhysMinV, double wPhysMaxV, double wThickness,
                double[] planePointWorld, double[] uWOutward, double[] planeNormal,
                bool allowInwardBevel,
                out double intercept, out double slope, out bool isBeveled)
            {
                intercept = 0.0;
                slope = 0.0;
                isBeveled = false;

                double denom = LayerMath.Dot(wAxis, planeNormal);
                if (denom <= 1e-4) return false;

                double maxReach = double.NegativeInfinity;
                foreach (double v in new[] { wPhysMinV, wPhysMaxV })
                {
                    foreach (double w in new[] { 0.0, wThickness })
                    {
                        double[] pt = LayerMath.Add(
                            wBase,
                            LayerMath.Add(LayerMath.Mul(wU, v), LayerMath.Mul(wNormal, w)));
                        double reach = LayerMath.Dot(LayerMath.Sub(pt, planePointWorld), uWOutward);
                        if (reach > maxReach) maxReach = reach;
                    }
                }
                if (!LayerMath.Finite(maxReach))
                    return false;

                bool isOutwardStep = maxReach > 1e-3;
                if (!allowInwardBevel && !isOutwardStep)
                    return false;

                // Orientation-invariant horizontal/oblique check (works smoothly even at 88/92 deg where cos(theta) is small).
                bool isHorizontalOrOblique = Math.Abs(LayerMath.Dot(wU, uWOutward)) > 0.05;
                double uDotPlane = LayerMath.Dot(wU, planeNormal);

                if (isHorizontalOrOblique)
                {
                    double b = -uDotPlane / denom;
                    double minA = double.PositiveInfinity;
                    foreach (double w in new[] { 0.0, wThickness })
                    {
                        double[] pt = LayerMath.Add(wBase, LayerMath.Mul(wNormal, w));
                        double a = LayerMath.Dot(LayerMath.Sub(planePointWorld, pt), planeNormal) / denom;
                        if (a < minA) minA = a;
                    }
                    if (!LayerMath.Finite(minA) || !LayerMath.Finite(b))
                        return false;

                    intercept = minA;
                    slope = b;
                    isBeveled = Math.Abs(b) > 1e-6;
                    return true;
                }
                else
                {
                    double[] wSamples = isOutwardStep
                        ? new[] { LayerMath.Dot(wNormal, uWOutward) >= 0.0 ? wThickness : 0.0 }
                        : new[] { 0.0, wThickness };

                    double minX = double.PositiveInfinity;
                    foreach (double v in new[] { wPhysMinV, wPhysMaxV })
                    {
                        foreach (double w in wSamples)
                        {
                            double[] pt = LayerMath.Add(
                                wBase,
                                LayerMath.Add(LayerMath.Mul(wU, v), LayerMath.Mul(wNormal, w)));
                            double x = LayerMath.Dot(LayerMath.Sub(planePointWorld, pt), planeNormal) / denom;
                            if (x < minX) minX = x;
                        }
                    }
                    if (!LayerMath.Finite(minX))
                        return false;

                    intercept = minX;
                    slope = 0.0;
                    isBeveled = false;
                    return true;
                }
            }

            /// <summary>
            /// Computes the exact cut-line slope <c>dx/dv</c> on a Loser strip
            /// (<paramref name="lAxis"/>, <paramref name="lU"/>, <paramref name="lNormal"/>)
            /// that runs strictly collinear/parallel with the Winner frame's longitudinal wall planes
            /// (normal <paramref name="wWallNormal"/>, e.g. Winner's miter-web U vector).
            /// Returns false on orthogonal 90-degree joints or vertical walls (<c>|slope| &lt;= 1e-4</c>).
            /// </summary>
            internal static bool TryComputePeerWallSlope(
                double[] lAxis, double[] lU, double[] lNormal,
                double[] wAxis, double[] wWallNormal,
                out double peerSlope)
            {
                peerSlope = 0.0;
                if (lAxis == null || lU == null || lNormal == null || wAxis == null || wWallNormal == null)
                    return false;

                if (Math.Abs(LayerMath.Dot(wAxis, lAxis)) <= 1e-5)
                    return false;

                double[] dir = LayerMath.Cross(wWallNormal, lNormal);
                double uComp = LayerMath.Dot(dir, lU);
                if (Math.Abs(uComp) <= 1e-4)
                    return false;

                double aComp = LayerMath.Dot(dir, lAxis);
                double slope = aComp / uComp;
                if (!LayerMath.Finite(slope) || Math.Abs(slope) <= 1e-4)
                    return false;

                peerSlope = slope;
                return true;
            }

            internal static bool IsPeerWallSlopeMatch(double slope, double peerSlope)
            {
                if (!LayerMath.Finite(slope) || !LayerMath.Finite(peerSlope) || Math.Abs(peerSlope) <= 1e-4)
                    return false;
                double tol = Math.Max(0.02, 0.05 * Math.Abs(peerSlope));
                return Math.Abs(slope - peerSlope) <= tol;
            }

            internal static List<LayerInterval> SelectPeerAlignedSlopedCandidates(
                IList<LayerInterval> intervals, double peerSlope,
                double vLo, double vHi, double protectedAxialBound, double high)
            {
                var candidates = new List<LayerInterval>();
                if (intervals == null || intervals.Count == 0 || vHi <= vLo + 1e-6)
                    return candidates;

                double vMid = 0.5 * (vLo + vHi);
                var filtered = new List<LayerInterval>();
                foreach (var iv in intervals)
                {
                    if (iv == null || iv.SourceTag == null) continue;
                    if (!iv.SourceTag.StartsWith("WINNER_PLANE", StringComparison.Ordinal)) continue;
                    if (!IsPeerWallSlopeMatch(iv.Slope, peerSlope)) continue;

                    double x0 = iv.At(vLo);
                    double x1 = iv.At(vHi);
                    if (!LayerMath.Finite(x0) || !LayerMath.Finite(x1)) continue;
                    if (Math.Min(x0, x1) <= protectedAxialBound + 1e-5) continue;
                    if (Math.Max(x0, x1) >= high - 1e-4) continue;

                    filtered.Add(iv);
                }

                filtered.Sort((a, b) => b.At(vMid).CompareTo(a.At(vMid)));
                foreach (var cand in filtered)
                {
                    bool dup = candidates.Any(ex =>
                        Math.Abs(ex.Slope - cand.Slope) <= 1e-4 &&
                        Math.Abs(ex.At(vMid) - cand.At(vMid)) <= 1e-5);
                    if (!dup)
                        candidates.Add(cand);
                }
                return candidates;
            }

            internal static bool TryBuildPeerAlignedCornerLine(
                IList<LayerInterval> rawIntervals, double peerSlope,
                double vLo, double vHi, double protectedAxialBound, double high,
                out LayerInterval candidate)
            {
                candidate = null;
                if (rawIntervals == null || rawIntervals.Count == 0 || Math.Abs(peerSlope) <= 1e-4 || vHi <= vLo + 1e-6)
                    return false;

                double minIntercept = double.PositiveInfinity;
                foreach (var iv in rawIntervals)
                {
                    if (iv == null) continue;
                    double iLo = iv.At(iv.Low) - peerSlope * iv.Low;
                    double iHi = iv.At(iv.High) - peerSlope * iv.High;
                    if (LayerMath.Finite(iLo) && iLo < minIntercept) minIntercept = iLo;
                    if (LayerMath.Finite(iHi) && iHi < minIntercept) minIntercept = iHi;
                }
                if (!LayerMath.Finite(minIntercept))
                    return false;

                double x0 = minIntercept + peerSlope * vLo;
                double x1 = minIntercept + peerSlope * vHi;
                if (Math.Min(x0, x1) <= protectedAxialBound + 1e-5 || Math.Max(x0, x1) >= high - 1e-4)
                    return false;

                candidate = new LayerInterval
                {
                    Low = vLo,
                    High = vHi,
                    Intercept = minIntercept,
                    Slope = peerSlope,
                    SourceTag = "PEER_CORNER_SLOPED"
                };
                return true;
            }

            internal static bool CanUnifyIntervalsWithPeerSlopedLine(
                IList<LayerInterval> intervals, LayerInterval cand,
                double vLo, double vHi, double narrowEdgeSliverWidth,
                double microStep, double high)
            {
                if (intervals == null || cand == null) return false;
                const double seamTol = 2e-6;

                foreach (var other in intervals)
                {
                    if (other == null) continue;
                    double oLo = Math.Max(vLo, other.Low);
                    double oHi = Math.Min(vHi, other.High);
                    if (oHi - oLo <= 1e-6) continue;

                    if (other.SourceTag != null &&
                        other.SourceTag.StartsWith("STRAIGHT_CONTACT_CONTINUATION", StringComparison.Ordinal))
                        continue;

                    if (oHi - oLo <= narrowEdgeSliverWidth)
                        continue;

                    if (Math.Abs(other.Slope - cand.Slope) <= 1e-4 &&
                        Math.Abs(other.At(oLo) - cand.At(oLo)) <= 1e-5 &&
                        Math.Abs(other.At(oHi) - cand.At(oHi)) <= 1e-5)
                        continue;

                    if (Math.Max(other.At(oLo), other.At(oHi)) >= high - 0.0005)
                        continue;

                    double maxCutDeeper = Math.Max(other.At(oLo) - cand.At(oLo), other.At(oHi) - cand.At(oHi));
                    double maxShallower = Math.Max(cand.At(oLo) - other.At(oLo), cand.At(oHi) - other.At(oHi));
                    if (maxCutDeeper > microStep || maxShallower > seamTol)
                        return false;
                }
                return true;
            }
        }

        #endregion

        #region Strictly Gated Hooks for AutoFrameJointLayerSolver

        private static bool ResolveMiterNearDirections(
            LayerStrip w, LayerStrip l,
            out bool farAtHighW, out bool farAtHighL,
            out double[] uWToFar, out double[] uLToFar, out double[] pLNearOuter)
        {
            farAtHighW = false;
            farAtHighL = false;
            uWToFar = null;
            uLToFar = null;
            pLNearOuter = null;

            double sigmaW = LayerMath.Dot(LayerMath.Mul(l.WorldAxis, -1.0), w.WorldU);
            double sigmaL = LayerMath.Dot(LayerMath.Mul(w.WorldAxis, -1.0), l.WorldU);
            if (Math.Abs(sigmaW) < 1e-6 || Math.Abs(sigmaL) < 1e-6)
                return false;

            farAtHighW = sigmaW < 0.0;
            farAtHighL = sigmaL < 0.0;
            uWToFar = farAtHighW ? w.WorldU : LayerMath.Mul(w.WorldU, -1.0);
            uLToFar = farAtHighL ? l.WorldU : LayerMath.Mul(l.WorldU, -1.0);
            double vLNear = farAtHighL ? l.PhysicalMinV : l.PhysicalMaxV;
            pLNearOuter = LayerMath.Add(l.WorldBase, LayerMath.Mul(l.WorldU, vLNear));
            return true;
        }

        private static double GetNearTangencyOffset(LayerStrip strip, bool farAtHigh)
        {
            double flatOffset = farAtHigh
                ? (strip.FlatMinV - strip.PhysicalMinV)
                : (strip.PhysicalMaxV - strip.FlatMaxV);
            if (LayerMath.Finite(flatOffset) && flatOffset > 1e-5 && flatOffset < strip.PhysicalWidth - 1e-4)
                return flatOffset;
            return strip.Thickness + strip.DefaultRadius;
        }

        private static double[] StripWorldPoint(LayerStrip strip, double x, double v, double normalOffset = 0.0)
        {
            return LayerMath.Add(
                LayerMath.Add(strip.WorldBase, LayerMath.Mul(strip.WorldAxis, x)),
                LayerMath.Add(LayerMath.Mul(strip.WorldU, v), LayerMath.Mul(strip.WorldNormal, normalOffset)));
        }

        private static bool TryComputeInnerWallSetbackForStrip(
            LayerStrip wStrip, LayerStrip wMiter, LayerStrip lMiter,
            bool farAtHighW, bool farAtHighL, double fitGap, out double xCutInner)
        {
            xCutInner = 0.0;
            double[] uWToFar = farAtHighW ? wMiter.WorldU : LayerMath.Mul(wMiter.WorldU, -1.0);
            double[] uLToFar = farAtHighL ? lMiter.WorldU : LayerMath.Mul(lMiter.WorldU, -1.0);
            double vLNear = farAtHighL ? lMiter.PhysicalMinV : lMiter.PhysicalMaxV;
            double[] pLNearOuter = LayerMath.Add(lMiter.WorldBase, LayerMath.Mul(lMiter.WorldU, vLNear));

            LayerStrip lNearWall = farAtHighL ? lMiter.Previous : lMiter.Next;
            double loserInnerWallThickness = lNearWall != null ? lNearWall.Thickness : lMiter.Thickness;
            double loserNearTanOffset = GetNearTangencyOffset(lMiter, farAtHighL);

            double bendExtra = 0.0;
            LayerBend sharedToMiter = null;
            if (wStrip.Next == wMiter) sharedToMiter = wStrip.BendToNext;
            else if (wStrip.Previous == wMiter) sharedToMiter = wStrip.BendToPrevious;
            if (sharedToMiter != null && sharedToMiter.InnerRadius > 1e-7)
                bendExtra = sharedToMiter.InnerRadius;
            else if (wStrip.Next == wMiter || wStrip.Previous == wMiter)
                bendExtra = wStrip.DefaultRadius;

            return UnequalSteppedMath.TryComputeWinnerInnerWallSetback(
                wStrip.WorldBase, wStrip.WorldAxis, wStrip.WorldU, wStrip.WorldNormal,
                wStrip.PhysicalMinV, wStrip.PhysicalMaxV, wStrip.Thickness,
                uWToFar, bendExtra,
                pLNearOuter, uLToFar,
                loserInnerWallThickness, loserNearTanOffset, fitGap,
                out xCutInner);
        }

        /// <summary>
        /// Step 2 guard: confirms that Winner's immediate near wall can safely be trimmed back before
        /// setting <c>narrowNearInset = t + R</c> for <c>HasButtClosureL</c>. If Winner's near wall
        /// cannot be cut back (e.g. near <c>ProtectedAxialBound</c>), falls back to <c>0.0</c> so
        /// <c>MITER_BUTT_CLOSE</c> never collides with an intact Winner inner wall.
        /// </summary>
        private static double ResolveNarrowNearInsetForUnequalMiter(
            LayerStrip[] winnerStrips, LayerStrip wMiter, LayerStrip lMiter, double fitGap)
        {
            bool farAtHighW, farAtHighL;
            double[] uWToFar, uLToFar, pLNearOuter;
            if (!ResolveMiterNearDirections(wMiter, lMiter, out farAtHighW, out farAtHighL, out uWToFar, out uLToFar, out pLNearOuter))
                return 0.0;

            double defaultInset = GetNearTangencyOffset(wMiter, farAtHighW);
            LayerStrip wNearWall = farAtHighW ? wMiter.Previous : wMiter.Next;
            if (wNearWall == null)
                return defaultInset;

            double xCutInner;
            if (TryComputeInnerWallSetbackForStrip(wNearWall, wMiter, lMiter, farAtHighW, farAtHighL, fitGap, out xCutInner) &&
                xCutInner > wNearWall.ProtectedAxialBound + 1e-5)
            {
                return defaultInset;
            }

            Trace.WriteLine("[AFJ-LAYER] UNEQUAL_INNER_WALL_SETBACK_UNAVAILABLE winner_near=" + wNearWall.Index +
                " fallback_narrowNearInset=0");
            return 0.0;
        }

        private static bool IsStripOnBranch(
            LayerStrip[] strips, LayerStrip miterStrip, bool walkHigh, HashSet<int> miterIndices,
            int targetStripIndex, out int hopsFromMiter)
        {
            hopsFromMiter = 0;
            if (walkHigh)
            {
                for (int i = miterStrip.Index + 1; i < strips.Length; i++)
                {
                    if (strips[i].Previous == null || miterIndices.Contains(i)) break;
                    hopsFromMiter++;
                    if (i == targetStripIndex) return true;
                }
            }
            else
            {
                for (int i = miterStrip.Index - 1; i >= 0; i--)
                {
                    if (strips[i].Next == null || miterIndices.Contains(i)) break;
                    hopsFromMiter++;
                    if (i == targetStripIndex) return true;
                }
            }
            hopsFromMiter = 0;
            return false;
        }

        /// <summary>
        /// Steps 1 &amp; generalized 4B Winner Pass-1 hook:
        /// 1. On the near branch:
        ///    - When <c>HasButtClosureL</c> (<c>lenL &gt; lenW</c>), trims Winner's near wall back to Loser's inner wall
        ///      (and bevels any attached near-branch horizontal lip/wing flush to that same plane).
        ///    - On non-orthogonal joints with <c>hops &gt;= 2</c> horizontal/oblique lips (C-channel inner lip,
        ///      Hat/Z inner wing), bevels flush along Loser's inner wall / butt-closure plane.
        /// 2. On the far (outer) branch of non-orthogonal joints (<c>hops &gt;= 2</c>):
        ///    - Applies generalized Option 4B flush cuts to ALL outer-branch horizontal/oblique strips
        ///      (both outward steps like 2354a S3/S5 AND inward C-channel lips like 2354 fr04:S3 / 2371 fr2-3:S4)
        ///      and outer-branch step walls (e.g. fr02:S4, 2371:S5), staying inside Loser's cross-section bounds.
        /// </summary>
        private static bool TryPlanUnequalOrSteppedWinnerStrip(
            LayerStrip ws, LayerStrip[] winnerStrips, LayerStrip[] loserStrips,
            List<CoplanarMiterPair> miterPairs, HashSet<int> miterWinnerIndices,
            double fitGap, string winnerLabel, out List<LayerSliceSpec> plannedSlices)
        {
            plannedSlices = null;
            if (miterPairs == null || miterPairs.Count == 0)
                return false;

            // 1A. Near-branch setback / flush bevel when HasButtClosureL == true (lenL > lenW):
            double? innerSetback = null;
            CoplanarMiterPair innerMiter = null;
            int innerHops = 0;
            foreach (var mp in miterPairs)
            {
                if (!mp.HasButtClosureL) continue;
                int hops;
                bool nearIsHigh = !mp.FarAtHighW;
                if (!IsStripOnBranch(winnerStrips, mp.WinnerStrip, nearIsHigh, miterWinnerIndices, ws.Index, out hops))
                    continue;

                double xCutInner;
                if (TryComputeInnerWallSetbackForStrip(ws, mp.WinnerStrip, mp.LoserStrip, mp.FarAtHighW, mp.FarAtHighL, fitGap, out xCutInner))
                {
                    if (!innerSetback.HasValue || xCutInner < innerSetback.Value)
                    {
                        innerSetback = xCutInner;
                        innerMiter = mp;
                        innerHops = hops;
                    }
                }
            }

            if (innerSetback.HasValue && innerMiter != null)
            {
                double absAxisDot = Math.Abs(LayerMath.Dot(innerMiter.WinnerStrip.WorldAxis, innerMiter.LoserStrip.WorldAxis));
                double[] uWToFar = innerMiter.FarAtHighW ? innerMiter.WinnerStrip.WorldU : LayerMath.Mul(innerMiter.WinnerStrip.WorldU, -1.0);
                double[] uLToFar = innerMiter.FarAtHighL ? innerMiter.LoserStrip.WorldU : LayerMath.Mul(innerMiter.LoserStrip.WorldU, -1.0);

                // If this is a horizontal/oblique lip attached beyond the setback inner wall (hops >= 2) on a non-90 joint,
                // bevel it cleanly along the exact setback plane vL_fromNear == vTarget.
                if (absAxisDot > 1e-5 && innerHops >= 2 && Math.Abs(LayerMath.Dot(ws.WorldU, uWToFar)) > 0.05)
                {
                    double vLNear = innerMiter.FarAtHighL ? innerMiter.LoserStrip.PhysicalMinV : innerMiter.LoserStrip.PhysicalMaxV;
                    double[] pLNearOuter = LayerMath.Add(innerMiter.LoserStrip.WorldBase, LayerMath.Mul(innerMiter.LoserStrip.WorldU, vLNear));
                    LayerStrip lNearWall = innerMiter.FarAtHighL ? innerMiter.LoserStrip.Previous : innerMiter.LoserStrip.Next;
                    double loserInnerT = lNearWall != null ? lNearWall.Thickness : innerMiter.LoserStrip.Thickness;
                    double vTarget = Math.Min(loserInnerT, GetNearTangencyOffset(innerMiter.LoserStrip, innerMiter.FarAtHighL) - fitGap);
                    double[] planePt = LayerMath.Add(pLNearOuter, LayerMath.Mul(uLToFar, vTarget));

                    double a, b; bool bev;
                    if (UnequalSteppedMath.TryComputeFlushPlaneCut(
                        ws.WorldBase, ws.WorldAxis, ws.WorldU, ws.WorldNormal,
                        ws.PhysicalMinV, ws.PhysicalMaxV, ws.Thickness,
                        planePt, LayerMath.Mul(uWToFar, -1.0), uLToFar, true,
                        out a, out b, out bev))
                    {
                        double x0 = a + b * ws.PhysicalMinV;
                        double x1 = a + b * ws.PhysicalMaxV;
                        double xMin = Math.Min(x0, x1);
                        if (xMin > ws.ProtectedAxialBound)
                        {
                            plannedSlices = xMin >= ws.High - 1e-6
                                ? new List<LayerSliceSpec>()
                                : EmitSkinAwareSlices(ws, winnerLabel, bev ? "INNER_FLUSH_BEVEL" : "STRAIGHT_END_TRIM", false,
                                    ws.PhysicalMinV, ws.PhysicalMaxV, a, b).ToList();
                            Trace.WriteLine(String.Format(
                                CultureInfo.InvariantCulture,
                                "[AFJ-LAYER] INNER_FLUSH_4B frame={0} strip={1} mode=HAS_BUTT_L beveled={2} x0_mm={3:F3} x1_mm={4:F3} slope={5:F4}",
                                winnerLabel, ws.Index, bev, x0 * 1000.0, x1 * 1000.0, b));
                            return true;
                        }
                    }
                }

                double? trimX = ComputeWinnerOverhangTrimStation(ws, loserStrips, innerSetback.Value);
                if (!trimX.HasValue && ws.High - innerSetback.Value > 5e-6 && innerSetback.Value > ws.ProtectedAxialBound)
                    trimX = innerSetback.Value;

                if (trimX.HasValue && trimX.Value > ws.ProtectedAxialBound)
                {
                    plannedSlices = EmitSkinAwareSlices(
                        ws, winnerLabel, "STRAIGHT_END_TRIM", false,
                        ws.PhysicalMinV, ws.PhysicalMaxV, trimX.Value, 0.0).ToList();
                    Trace.WriteLine(String.Format(
                        CultureInfo.InvariantCulture,
                        "[AFJ-LAYER] UNEQUAL_INNER_WALL_SETBACK frame={0} strip={1} miter_w={2} miter_l={3} xCut_mm={4:F3} miterNear_mm={5:F3}",
                        winnerLabel, ws.Index, innerMiter.WinnerStrip.Index, innerMiter.LoserStrip.Index,
                        trimX.Value * 1000.0,
                        (innerMiter.FarAtHighW ? innerMiter.XWinnerAtPhysicalMin : innerMiter.XWinnerAtPhysicalMax) * 1000.0));
                    return true;
                }
            }

            // 1B. Near-branch horizontal/oblique lip flush bevel for equal-width or HasButtClosureW joints (hops >= 2):
            foreach (var mp in miterPairs)
            {
                if (mp.HasButtClosureL) continue;
                double absAxisDot = Math.Abs(LayerMath.Dot(mp.WinnerStrip.WorldAxis, mp.LoserStrip.WorldAxis));
                if (absAxisDot <= 1e-5) continue;

                int hops;
                bool nearIsHigh = !mp.FarAtHighW;
                if (!IsStripOnBranch(winnerStrips, mp.WinnerStrip, nearIsHigh, miterWinnerIndices, ws.Index, out hops))
                    continue;
                if (hops < 2) continue;

                double[] uWToFar = mp.FarAtHighW ? mp.WinnerStrip.WorldU : LayerMath.Mul(mp.WinnerStrip.WorldU, -1.0);
                if (Math.Abs(LayerMath.Dot(ws.WorldU, uWToFar)) <= 0.05) continue; // Only bevel horizontal/oblique lips on near side.

                double[] uLToFar = mp.FarAtHighL ? mp.LoserStrip.WorldU : LayerMath.Mul(mp.LoserStrip.WorldU, -1.0);
                double[] planePt;
                if (mp.HasButtClosureW)
                {
                    double vWNear = mp.FarAtHighW ? mp.WinnerStrip.PhysicalMinV : mp.WinnerStrip.PhysicalMaxV;
                    double xWNear = mp.FarAtHighW ? mp.XWinnerAtPhysicalMin : mp.XWinnerAtPhysicalMax;
                    planePt = StripWorldPoint(mp.WinnerStrip, xWNear, vWNear, 0.0);
                }
                else
                {
                    planePt = mp.NearWorld;
                }
                if (planePt == null) continue;

                double a, b; bool bev;
                if (!UnequalSteppedMath.TryComputeFlushPlaneCut(
                    ws.WorldBase, ws.WorldAxis, ws.WorldU, ws.WorldNormal,
                    ws.PhysicalMinV, ws.PhysicalMaxV, ws.Thickness,
                    planePt, LayerMath.Mul(uWToFar, -1.0), uLToFar, true,
                    out a, out b, out bev))
                {
                    continue;
                }

                double x0 = a + b * ws.PhysicalMinV;
                double x1 = a + b * ws.PhysicalMaxV;
                double xMin = Math.Min(x0, x1);
                if (xMin <= ws.ProtectedAxialBound)
                    continue;

                // Safety: ensure beveled inner lip never pokes past Loser's far outer wall plane.
                double[] pt0 = StripWorldPoint(ws, x0, ws.PhysicalMinV, 0.0);
                double[] pt1 = StripWorldPoint(ws, x1, ws.PhysicalMaxV, 0.0);
                if (LayerMath.Dot(LayerMath.Sub(pt0, mp.FarWorld), uLToFar) > 1e-4 ||
                    LayerMath.Dot(LayerMath.Sub(pt1, mp.FarWorld), uLToFar) > 1e-4)
                {
                    continue;
                }

                plannedSlices = xMin >= ws.High - 1e-6
                    ? new List<LayerSliceSpec>()
                    : EmitSkinAwareSlices(ws, winnerLabel, bev ? "INNER_FLUSH_BEVEL" : "STRAIGHT_END_TRIM", false,
                        ws.PhysicalMinV, ws.PhysicalMaxV, a, b).ToList();
                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER] INNER_FLUSH_4B frame={0} strip={1} mode={2} beveled={3} x0_mm={4:F3} x1_mm={5:F3} slope={6:F4}",
                    winnerLabel, ws.Index, mp.HasButtClosureW ? "HAS_BUTT_W" : "EQUAL", bev,
                    x0 * 1000.0, x1 * 1000.0, b));
                return true;
            }

            // 2. Generalized Option 4B on far (outer) branch for non-orthogonal joints (hops >= 2):
            //    Covers BOTH outward steps (e.g. 2354a fr02:S3/S4/S5) AND inward C-channel lips (e.g. 2354 fr04:S3, 2371 fr2-3:S4/S5)!
            foreach (var mp in miterPairs)
            {
                double absAxisDot = Math.Abs(LayerMath.Dot(mp.WinnerStrip.WorldAxis, mp.LoserStrip.WorldAxis));
                if (absAxisDot <= 1e-5) continue;

                int hops;
                bool farIsHigh = mp.FarAtHighW;
                if (!IsStripOnBranch(winnerStrips, mp.WinnerStrip, farIsHigh, miterWinnerIndices, ws.Index, out hops))
                    continue;
                if (hops < 2) continue; // Keep direct miter outer wall (e.g. S2) on standard branch-cap path.

                double[] uWToFar = mp.FarAtHighW ? mp.WinnerStrip.WorldU : LayerMath.Mul(mp.WinnerStrip.WorldU, -1.0);
                double[] nLOuter = mp.FarAtHighL ? mp.LoserStrip.WorldU : LayerMath.Mul(mp.LoserStrip.WorldU, -1.0);

                double intercept, slope;
                bool isBeveled;
                if (!UnequalSteppedMath.TryComputeFlushPlaneCut(
                    ws.WorldBase, ws.WorldAxis, ws.WorldU, ws.WorldNormal,
                    ws.PhysicalMinV, ws.PhysicalMaxV, ws.Thickness,
                    mp.FarWorld, uWToFar, nLOuter, true,
                    out intercept, out slope, out isBeveled))
                {
                    continue;
                }

                double x0 = intercept + slope * ws.PhysicalMinV;
                double x1 = intercept + slope * ws.PhysicalMaxV;
                double xMin = Math.Min(x0, x1);
                if (xMin <= ws.ProtectedAxialBound)
                    return false;

                // Safety for inward-folding lips: ensure cut stays on Loser's body side of Loser's inner wall plane.
                double vLNear = mp.FarAtHighL ? mp.LoserStrip.PhysicalMinV : mp.LoserStrip.PhysicalMaxV;
                double[] pLNearOuter = LayerMath.Add(mp.LoserStrip.WorldBase, LayerMath.Mul(mp.LoserStrip.WorldU, vLNear));
                double[] pt0 = StripWorldPoint(ws, x0, ws.PhysicalMinV, 0.0);
                double[] pt1 = StripWorldPoint(ws, x1, ws.PhysicalMaxV, 0.0);
                if (LayerMath.Dot(LayerMath.Sub(pt0, pLNearOuter), nLOuter) < -1e-4 ||
                    LayerMath.Dot(LayerMath.Sub(pt1, pLNearOuter), nLOuter) < -1e-4)
                {
                    continue;
                }

                if (xMin >= ws.High - 1e-6)
                {
                    // Raw stock already stops short of Loser's outer wall plane: leave uncut without clamping to S2.
                    plannedSlices = new List<LayerSliceSpec>();
                    Trace.WriteLine(String.Format(
                        CultureInfo.InvariantCulture,
                        "[AFJ-LAYER] STEPPED_OUTER_4B_UNCUT frame={0} strip={1} xMin_mm={2:F3} high_mm={3:F3}",
                        winnerLabel, ws.Index, xMin * 1000.0, ws.High * 1000.0));
                    return true;
                }

                string roleTag = isBeveled ? "STEPPED_OUTER_BEVEL" : "STEPPED_OUTER_TRIM";
                plannedSlices = EmitSkinAwareSlices(
                    ws, winnerLabel, roleTag, false,
                    ws.PhysicalMinV, ws.PhysicalMaxV, intercept, slope).ToList();
                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER] STEPPED_OUTER_4B frame={0} strip={1} beveled={2} x0_mm={3:F3} x1_mm={4:F3} slope={5:F4}",
                    winnerLabel, ws.Index, isBeveled, x0 * 1000.0, x1 * 1000.0, slope));
                return true;
            }

            return false;
        }

        /// <summary>
        /// Step 3 targeted overlap calibration: maps each 3D overlap fragment to the specific non-miter
        /// Loser slice(s) intersecting that region and shifts ONLY those slice(s) rather than globally
        /// pushing every non-miter slice back.
        /// </summary>
        private static void ApplyTargetedOverlapShift(
            LayerStrip[] loserStrips, List<LayerSliceSpec> loserSlices, List<Body2> overlapFragments, double fitGap)
        {
            var nonMiterSlices = loserSlices.Where(s => !s.IsMiter).ToList();
            if (nonMiterSlices.Count == 0) return;

            if (overlapFragments == null || overlapFragments.Count == 0)
            {
                foreach (var sl in nonMiterSlices)
                    ShiftSliceIntercept(loserStrips[sl.StripIndex], sl, -Math.Max(fitGap, 0.0002));
                return;
            }

            var shiftBySlice = new Dictionary<LayerSliceSpec, double>();
            double[] negAxis = LayerMath.Mul(loserStrips[0].WorldAxis, -1.0);
            double[] posAxis = loserStrips[0].WorldAxis;
            double[] invMat = loserStrips[0].InverseMatrix;
            const double matchTol = 0.0005; // 0.5 mm spatial envelope around each slice's actual sheet volume

            foreach (Body2 frag in overlapFragments)
            {
                double lo = -AfjJointSolver.Projection(frag, negAxis);
                double hi = AfjJointSolver.Projection(frag, posAxis);
                double pen = Math.Max(fitGap, (hi - lo) + fitGap);

                double[] box = frag.GetBodyBox() as double[];
                var nativeCorners = new List<double[]>();
                if (box != null && box.Length >= 6)
                {
                    for (int mask = 0; mask < 8; mask++)
                    {
                        double[] wc =
                        {
                            box[(mask & 1) == 0 ? 0 : 3],
                            box[(mask & 2) == 0 ? 1 : 4],
                            box[(mask & 4) == 0 ? 2 : 5]
                        };
                        nativeCorners.Add(TransformPoint(wc, invMat));
                    }
                }

                double[] mp = frag.GetMassProperties(1) as double[];
                double[] centroidNative = (mp != null && mp.Length >= 3 && LayerMath.Finite(mp[0]) && LayerMath.Finite(mp[1]) && LayerMath.Finite(mp[2]))
                    ? TransformPoint(new[] { mp[0], mp[1], mp[2] }, invMat)
                    : (nativeCorners.Count > 0
                        ? new[]
                        {
                            nativeCorners.Average(c => c[0]),
                            nativeCorners.Average(c => c[1]),
                            nativeCorners.Average(c => c[2])
                        }
                        : null);
                if (centroidNative != null)
                    nativeCorners.Add(centroidNative);

                var matchedForFrag = new List<LayerSliceSpec>();
                if (nativeCorners.Count > 0)
                {
                    foreach (var sl in nonMiterSlices)
                    {
                        var st = loserStrips[sl.StripIndex];
                        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
                        double wMin = double.PositiveInfinity, wMax = double.NegativeInfinity;
                        double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
                        foreach (var pt in nativeCorners)
                        {
                            double[] rel = LayerMath.Sub(pt, st.A);
                            double v = LayerMath.Dot(rel, st.U);
                            double w = LayerMath.Dot(rel, st.Normal);
                            double x = LayerMath.Dot(pt, st.Axis);
                            if (v < vMin) vMin = v;
                            if (v > vMax) vMax = v;
                            if (w < wMin) wMin = w;
                            if (w > wMax) wMax = w;
                            if (x < xMin) xMin = x;
                            if (x > xMax) xMax = x;
                        }
                        double cutXMin = Math.Min(sl.Intercept + sl.Slope * sl.LowV, sl.Intercept + sl.Slope * sl.HighV);
                        double cutXMax = Math.Max(sl.Intercept + sl.Slope * sl.LowV, sl.Intercept + sl.Slope * sl.HighV);
                        bool vHits = vMax >= sl.LowV - matchTol && vMin <= sl.HighV + matchTol;
                        bool wHits = wMax >= -matchTol && wMin <= st.Thickness + matchTol;
                        bool xHits = xMax >= cutXMin - 0.002 && xMin <= cutXMax + 0.002;
                        if (vHits && wHits && xHits)
                            matchedForFrag.Add(sl);
                    }
                }

                if (matchedForFrag.Count == 0 && centroidNative != null)
                {
                    var closest = FindClosestSliceToPoint(loserStrips, nonMiterSlices, centroidNative);
                    if (closest != null)
                        matchedForFrag.Add(closest);
                }

                foreach (var sl in matchedForFrag)
                {
                    double existing;
                    if (!shiftBySlice.TryGetValue(sl, out existing) || pen > existing)
                        shiftBySlice[sl] = pen;
                }
            }

            if (shiftBySlice.Count == 0)
            {
                double lo = -AfjJointSolver.Projection(overlapFragments[0], negAxis);
                double hi = AfjJointSolver.Projection(overlapFragments[0], posAxis);
                double pen = Math.Max(fitGap, (hi - lo) + fitGap);
                foreach (var sl in nonMiterSlices)
                    ShiftSliceIntercept(loserStrips[sl.StripIndex], sl, -pen);
                return;
            }

            foreach (var kv in shiftBySlice)
            {
                Trace.WriteLine(String.Format(
                    CultureInfo.InvariantCulture,
                    "[AFJ-LAYER] TARGETED_OVERLAP_CALIBRATE slice={0} shift_mm=-{1:F3}",
                    kv.Key.EvidenceId, kv.Value * 1000.0));
                ShiftSliceIntercept(loserStrips[kv.Key.StripIndex], kv.Key, -kv.Value);
            }
        }

        private static bool TryResolvePeerWallSlopeForLoserStrip(
            LayerStrip sL, List<CoplanarMiterPair> miterPairs, out double peerSlope)
        {
            peerSlope = 0.0;
            if (sL == null || miterPairs == null || miterPairs.Count == 0)
                return false;

            foreach (var mp in miterPairs)
            {
                if (mp == null || mp.WinnerStrip == null) continue;
                if (UnequalSteppedMath.TryComputePeerWallSlope(
                    sL.WorldAxis, sL.WorldU, sL.WorldNormal,
                    mp.WinnerStrip.WorldAxis, mp.WinnerStrip.WorldU,
                    out peerSlope))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// On non-orthogonal joints, extends a terminal horizontal/oblique Loser flange's cut line
        /// strictly collinearly along Winner's longitudinal wall edge (<c>peerSlope</c>) instead of
        /// collapsing to a 90-degree <c>TERMINAL_SQUARE</c> cut, verified by exact 3D B-rep clearance.
        /// </summary>
        private static bool TryPlanPeerAlignedSlopedLoserStrip(
            ISldWorks app, ModelDoc2 assembly, LayerStrip sL,
            List<LayerInterval> rawIntervals, List<CoplanarMiterPair> miterPairs,
            Body2 winnerKeptWorld, double fitGap, out LayerInterval slopedInterval)
        {
            slopedInterval = null;
            double peerSlope;
            if (!TryResolvePeerWallSlopeForLoserStrip(sL, miterPairs, out peerSlope))
                return false;

            var candidates = UnequalSteppedMath.SelectPeerAlignedSlopedCandidates(
                rawIntervals, peerSlope,
                sL.PhysicalMinV, sL.PhysicalMaxV,
                sL.ProtectedAxialBound, sL.High);

            LayerInterval cornerFallback;
            if (UnequalSteppedMath.TryBuildPeerAlignedCornerLine(
                rawIntervals, peerSlope,
                sL.PhysicalMinV, sL.PhysicalMaxV,
                sL.ProtectedAxialBound, sL.High,
                out cornerFallback))
            {
                candidates.Add(cornerFallback);
            }

            foreach (var cand in candidates)
            {
                if (CandidateLineClearsWinner(app, assembly, sL,
                    cand.Intercept, cand.Slope,
                    sL.PhysicalMinV, sL.PhysicalMaxV,
                    winnerKeptWorld, fitGap))
                {
                    slopedInterval = new LayerInterval
                    {
                        Low = sL.PhysicalMinV,
                        High = sL.PhysicalMaxV,
                        Intercept = cand.Intercept,
                        Slope = cand.Slope,
                        SourceTag = "TERMINAL_SLOPED_FLUSH"
                    };
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// On non-orthogonal joints, replaces <c>STRAIGHT_CONTACT_CONTINUATION</c> kinks (and tiny
        /// corner slivers) next to a peer-aligned sloped <c>WINNER_PLANE</c> with a single continuous
        /// slanted cut collinear with Winner's longitudinal wall, verified by exact 3D B-rep clearance.
        /// Preserves wide structural steps and leaves orthogonal 90-degree joints untouched.
        /// </summary>
        private static List<LayerInterval> TryContinuePeerAlignedSlopedIntervals(
            ISldWorks app, ModelDoc2 assembly, LayerStrip sL,
            List<LayerInterval> simplified, List<CoplanarMiterPair> miterPairs,
            Body2 winnerKeptWorld, double fitGap, string loserFrameLabel)
        {
            if (simplified == null || simplified.Count <= 1)
                return simplified;

            double peerSlope;
            if (!TryResolvePeerWallSlopeForLoserStrip(sL, miterPairs, out peerSlope))
                return simplified;

            double microStep = sL.Thickness + sL.DefaultRadius + 0.0005;
            double narrowEdgeSliverWidth = Math.Max(0.003, microStep);

            // Pass A: Full-strip unification when a single peer-aligned WINNER_PLANE clears the entire strip
            // without wiping out any wide structural step.
            var fullCandidates = UnequalSteppedMath.SelectPeerAlignedSlopedCandidates(
                simplified, peerSlope,
                sL.PhysicalMinV, sL.PhysicalMaxV,
                sL.ProtectedAxialBound, sL.High);

            foreach (var cand in fullCandidates)
            {
                if (!UnequalSteppedMath.CanUnifyIntervalsWithPeerSlopedLine(
                    simplified, cand, sL.PhysicalMinV, sL.PhysicalMaxV,
                    narrowEdgeSliverWidth, microStep, sL.High))
                {
                    continue;
                }

                if (CandidateLineClearsWinner(app, assembly, sL,
                    cand.Intercept, cand.Slope,
                    sL.PhysicalMinV, sL.PhysicalMaxV,
                    winnerKeptWorld, fitGap))
                {
                    var unified = new LayerInterval
                    {
                        Low = sL.PhysicalMinV,
                        High = sL.PhysicalMaxV,
                        Intercept = cand.Intercept,
                        Slope = cand.Slope,
                        SourceTag = "SLOPED_CONTACT_CONTINUATION"
                    };
                    Trace.WriteLine("[AFJ-LAYER] SLOPED_CONTACT_UNIFIED frame=" + loserFrameLabel +
                        " strip=" + sL.Index + " line=" + DescribeInterval(unified));
                    return new List<LayerInterval> { unified };
                }
            }

            // Pass B: Local adjacent merge of STRAIGHT_CONTACT_CONTINUATION + peer-aligned WINNER_PLANE
            // when a genuine wide structural step exists elsewhere on the same strip.
            var working = simplified.Select(iv => iv.Clone()).ToList();
            bool changed = true;
            while (changed && working.Count > 1)
            {
                changed = false;
                for (int i = 0; i + 1 < working.Count; i++)
                {
                    var left = working[i];
                    var right = working[i + 1];
                    bool leftGap = left.SourceTag != null && left.SourceTag.StartsWith("STRAIGHT_CONTACT_CONTINUATION", StringComparison.Ordinal);
                    bool rightGap = right.SourceTag != null && right.SourceTag.StartsWith("STRAIGHT_CONTACT_CONTINUATION", StringComparison.Ordinal);
                    bool leftSloped = left.SourceTag != null && left.SourceTag.StartsWith("WINNER_PLANE", StringComparison.Ordinal) && UnequalSteppedMath.IsPeerWallSlopeMatch(left.Slope, peerSlope);
                    bool rightSloped = right.SourceTag != null && right.SourceTag.StartsWith("WINNER_PLANE", StringComparison.Ordinal) && UnequalSteppedMath.IsPeerWallSlopeMatch(right.Slope, peerSlope);

                    LayerInterval sloped = (leftGap && rightSloped) ? right : ((rightGap && leftSloped) ? left : null);
                    if (sloped == null) continue;

                    double mergedLo = left.Low;
                    double mergedHi = right.High;
                    double x0 = sloped.At(mergedLo);
                    double x1 = sloped.At(mergedHi);
                    if (!LayerMath.Finite(x0) || !LayerMath.Finite(x1)) continue;
                    if (Math.Min(x0, x1) <= sL.ProtectedAxialBound + 1e-5 || Math.Max(x0, x1) >= sL.High - 1e-4)
                        continue;

                    if (CandidateLineClearsWinner(app, assembly, sL,
                        sloped.Intercept, sloped.Slope,
                        mergedLo, mergedHi,
                        winnerKeptWorld, fitGap))
                    {
                        var merged = new LayerInterval
                        {
                            Low = mergedLo,
                            High = mergedHi,
                            Intercept = sloped.Intercept,
                            Slope = sloped.Slope,
                            SourceTag = "SLOPED_CONTACT_CONTINUATION"
                        };
                        Trace.WriteLine("[AFJ-LAYER] SLOPED_CONTACT_MERGED frame=" + loserFrameLabel +
                            " strip=" + sL.Index + " line=" + DescribeInterval(merged));
                        working[i] = merged;
                        working.RemoveAt(i + 1);
                        changed = true;
                        break;
                    }
                }
            }

            return working;
        }

        #endregion
    }
}
