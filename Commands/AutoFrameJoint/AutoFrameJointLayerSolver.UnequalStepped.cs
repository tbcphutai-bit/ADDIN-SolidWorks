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
    /// unequal-width (<c>lenL &gt; lenW</c>) and stepped-outer-stair profiles (Option 4B).
    /// Zero changes to orthogonal 90-degree solver (<see cref="AutoFrameJointGhostPreview"/>)
    /// and strictly gated so existing <c>lenW &gt;= lenL</c> / C-U-L-Z profiles follow their exact
    /// unmodified execution path.
    /// </summary>
    internal static partial class AutoFrameJointLayerSolver
    {
        #region Pure-Math Kernel for Unequal Inner-Wall Setback & Stepped-Outer 4B Flush (COM-Free)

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
            /// Option 4B stepped-outer flush cut solver for Winner far-branch strips that step OUTWARD
            /// beyond the miter's far edge (<c>maxReach &gt; 1.0 mm</c>, e.g. stair steps S3, S4, S5):
            /// - Horizontal / oblique step strips (<c>|Dot(wU, nLOuter)| &gt; 0.05</c>, e.g. S3, S5) cut
            ///   beveled strictly along Loser's outer wall plane (<c>(P - farWorld).nLOuter = 0</c>).
            /// - Parallel vertical outer step walls (<c>|Dot(wU, nLOuter)| &lt;= 0.05</c>, e.g. S4) cut
            ///   straight 90 degrees (<c>slope = 0</c>) with their outer skin aligned flush to Loser's outer wall plane.
            /// Returns <c>false</c> for inward-folding lips (e.g. C-channels) where <c>maxReach &lt;= 1.0 mm</c>.
            /// </summary>
            internal static bool TryComputeSteppedOuterFlushCut(
                double[] wBase, double[] wAxis, double[] wU, double[] wNormal,
                double wPhysMinV, double wPhysMaxV, double wThickness,
                double[] farWorld, double[] uWToFar, double[] nLOuter,
                out double intercept, out double slope, out bool isBeveled)
            {
                intercept = 0.0;
                slope = 0.0;
                isBeveled = false;

                double denom = LayerMath.Dot(wAxis, nLOuter);
                if (denom <= 1e-4) return false;

                // Strict stepped-outer gate: require strip to actually extend outward past FarWorld (> 1.0 mm).
                // C-channel inward lips have maxReach <= 0 and stay 100% on the unmodified standard path.
                double maxReach = double.NegativeInfinity;
                foreach (double v in new[] { wPhysMinV, wPhysMaxV })
                {
                    foreach (double w in new[] { 0.0, wThickness })
                    {
                        double[] pt = LayerMath.Add(
                            wBase,
                            LayerMath.Add(LayerMath.Mul(wU, v), LayerMath.Mul(wNormal, w)));
                        double reach = LayerMath.Dot(LayerMath.Sub(pt, farWorld), uWToFar);
                        if (reach > maxReach) maxReach = reach;
                    }
                }
                if (!LayerMath.Finite(maxReach) || maxReach <= 1e-3)
                    return false;

                double uDotOuter = LayerMath.Dot(wU, nLOuter);
                if (Math.Abs(uDotOuter) > 0.05)
                {
                    // Horizontal / oblique step strip (e.g. S3, S5): bevel flush along Loser outer wall plane.
                    double b = -uDotOuter / denom;
                    double minA = double.PositiveInfinity;
                    foreach (double w in new[] { 0.0, wThickness })
                    {
                        double[] pt = LayerMath.Add(wBase, LayerMath.Mul(wNormal, w));
                        double a = LayerMath.Dot(LayerMath.Sub(farWorld, pt), nLOuter) / denom;
                        if (a < minA) minA = a;
                    }
                    if (!LayerMath.Finite(minA) || !LayerMath.Finite(b))
                        return false;

                    intercept = minA;
                    slope = b;
                    isBeveled = true;
                    return true;
                }
                else
                {
                    // Vertical / parallel outer step wall (e.g. S4): straight 90-degree cut flush at outer skin.
                    double wOuter = LayerMath.Dot(wNormal, uWToFar) >= 0.0 ? wThickness : 0.0;
                    double minX = double.PositiveInfinity;
                    foreach (double v in new[] { wPhysMinV, wPhysMaxV })
                    {
                        double[] pt = LayerMath.Add(
                            wBase,
                            LayerMath.Add(LayerMath.Mul(wU, v), LayerMath.Mul(wNormal, wOuter)));
                        double x = LayerMath.Dot(LayerMath.Sub(farWorld, pt), nLOuter) / denom;
                        if (x < minX) minX = x;
                    }
                    if (!LayerMath.Finite(minX))
                        return false;

                    intercept = minX;
                    slope = 0.0;
                    isBeveled = false;
                    return true;
                }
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
            double defaultInset = GetNearTangencyOffset(wMiter, true);
            bool farAtHighW, farAtHighL;
            double[] uWToFar, uLToFar, pLNearOuter;
            if (!ResolveMiterNearDirections(wMiter, lMiter, out farAtHighW, out farAtHighL, out uWToFar, out uLToFar, out pLNearOuter))
                return 0.0;

            defaultInset = GetNearTangencyOffset(wMiter, farAtHighW);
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
        /// Steps 1 &amp; 4B Winner Pass-1 hook:
        /// 1. When <c>mp.HasButtClosureL</c> (<c>lenL &gt; lenW</c>), trims Winner's near-branch strip(s)
        ///    (e.g. inner wall S0) back to Loser's inner wall so <c>MITER_BUTT_CLOSE</c> clears cleanly.
        /// 2. On non-orthogonal joints with a stepped-outer branch (<c>hops &gt;= 2</c> and <c>maxReach &gt; 1 mm</c>),
        ///    applies Option 4B flush cuts (beveled S3/S5, straight outer-skin-aligned S4) along Loser's outer wall plane.
        /// Returns <c>false</c> for all standard / equal-width / C-U-L-Z strips so existing logic runs unchanged.
        /// </summary>
        private static bool TryPlanUnequalOrSteppedWinnerStrip(
            LayerStrip ws, LayerStrip[] winnerStrips, LayerStrip[] loserStrips,
            List<CoplanarMiterPair> miterPairs, HashSet<int> miterWinnerIndices,
            double fitGap, string winnerLabel, out List<LayerSliceSpec> plannedSlices)
        {
            plannedSlices = null;
            if (miterPairs == null || miterPairs.Count == 0)
                return false;

            // 1. Check near-branch setback when HasButtClosureL == true (lenL > lenW):
            double? innerSetback = null;
            CoplanarMiterPair innerMiter = null;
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
                    }
                }
            }

            if (innerSetback.HasValue)
            {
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

            // 2. Check stepped-outer far branch (Option 4B) on non-orthogonal joints:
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
                if (!UnequalSteppedMath.TryComputeSteppedOuterFlushCut(
                    ws.WorldBase, ws.WorldAxis, ws.WorldU, ws.WorldNormal,
                    ws.PhysicalMinV, ws.PhysicalMaxV, ws.Thickness,
                    mp.FarWorld, uWToFar, nLOuter,
                    out intercept, out slope, out isBeveled))
                {
                    continue;
                }

                double x0 = intercept + slope * ws.PhysicalMinV;
                double x1 = intercept + slope * ws.PhysicalMaxV;
                double xMin = Math.Min(x0, x1);
                if (xMin <= ws.ProtectedAxialBound)
                    return false;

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

        #endregion
    }
}
