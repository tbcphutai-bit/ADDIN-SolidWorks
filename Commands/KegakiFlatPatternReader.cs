using System;
using System.Collections.Generic;
using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    internal sealed class FlatBendMeasurement
    {
        public double? AllowanceMm;
        public double? AngleDeg;
        public double? RadiusMm;
        public double? FlatLengthMm;
        public double? StraightLengthMm;
        public int Samples;
        public string Source;
        public string Error;
        // A ready model can lack available developed geometry. Only this case
        // permits a separately labelled explicit scalar-setting fallback.
        public bool GeometryUnavailable;

        public void Add(double allowanceMm, double angleDeg, double radiusMm, string source,
            double? flatLengthMm = null, double? straightLengthMm = null)
        {
            if (!BendValueMath.IsFinite(allowanceMm) || allowanceMm <= 0
                || !BendValueMath.IsFinite(angleDeg) || angleDeg <= 0 || angleDeg >= 180
                || !BendValueMath.IsFinite(radiusMm) || radiusMm < 0)
            { Error = "Gia tri do tu Flat-Pattern khong hop le."; GeometryUnavailable = false; return; }
            if (AllowanceMm.HasValue && (Math.Abs(AllowanceMm.Value - allowanceMm) > 0.001
                || Math.Abs(AngleDeg.Value - angleDeg) > 0.01 || Math.Abs(RadiusMm.Value - radiusMm) > 0.001))
            { Error = "Cac mau do cua cung bend khong dong nhat; chua xac dinh duoc he so."; GeometryUnavailable = false; return; }
            AllowanceMm = allowanceMm; AngleDeg = angleDeg; RadiusMm = radiusMm;
            Source = source; GeometryUnavailable = false;
            if (flatLengthMm.HasValue && straightLengthMm.HasValue)
            { FlatLengthMm = flatLengthMm; StraightLengthMm = straightLengthMm; }
            Samples++;
        }
    }

    // Pure-geometry 3D Rigid-Face Frame Registration + Rigid-Body Propagation solver.
    // Every folded planar flange face F maps rigidly onto the flat sheet via:
    //   q = R_F * p + t_F,  R_F in SO(3)
    // Once R_F and t_F (along the unfolded bend-entry direction d_flat = R_F * d_B,F)
    // are known, the bend allowance follows directly without parallel-edge pair equations:
    //   BA = 2 * ((c_B - R_F * p_tan) . d_flat - t_F . d_flat)
    internal sealed class RigidBendInput
    {
        public int Row;
        public double AngleDeg;
        public double RadiusMm;
        public double[] FlatCenterPoint;
        public double[] FlatCenterAxis;
        public double[] FlatSheetNormal;
    }

    internal sealed class RigidLineAnchor
    {
        public string EdgeKey;
        // Oriented endpoints on folded flange face (face material is to the LEFT of A->B looking against FoldedNormal).
        public double[] FoldedA, FoldedB;
        // Oriented endpoints on flat sheet face (face material is to the LEFT of A->B looking against FlatNormal).
        public double[] FlatA, FlatB;
        public double[] FlatNormal;
        public bool IsOneToOne;
        // True only when IsOneToOne, neither endpoint touches a bend cylinder, and |L_flat - L_folded| <= 1e-6 m.
        public bool IsIntactRigid;
    }

    internal sealed class RigidCircleAnchor
    {
        public string EdgeKey;
        public double[] FoldedCenter;
        public double[] FlatCenter;
        public double[] FlatNormal;
        public double RadiusMeters;
        public bool IsOneToOne;
    }

    internal sealed class RigidBendTangent
    {
        public int BendRow;
        public string CylinderKey;
        public double[] TangentPoint;
        public double[] FoldedAxis;
        // Unit vector in the folded flange plane, perpendicular to FoldedAxis, pointing FROM flange INTO bend cylinder.
        public double[] BendDirection;
    }

    internal sealed class RigidFaceInput
    {
        public string FaceKey;
        public double[] FoldedNormal;
        public readonly List<RigidLineAnchor> LineAnchors = new List<RigidLineAnchor>();
        public readonly List<RigidCircleAnchor> CircleAnchors = new List<RigidCircleAnchor>();
        public readonly List<RigidBendTangent> Tangents = new List<RigidBendTangent>();
    }

    internal sealed class RigidCylinderLink
    {
        public string CylinderKey;
        public int BendRow;
        public string FaceKeyA;
        public RigidBendTangent TangentA;
        public string FaceKeyB;
        public RigidBendTangent TangentB;
    }

    internal static class RigidFaceBendSolver
    {
        private const double RotationTolerance = 1e-4;
        private const double TranslationToleranceMeters = 1e-6; // 0.001 mm
        private const double ParallelDotMin = 1.0 - 1e-6;
        private const double AxisParallelDotMin = 1.0 - 1e-5;
        private const double PerpendicularDotMax = 1e-5;
        private const double PivotDetMin = 1e-2;
        private const double CirclePairMinSpacingMeters = 1e-4; // 0.1 mm

        private enum ConstraintSourceKind
        {
            Tier1Line,
            Tier1Circle,
            Tier2Aux,
            PropTrans,
            PropAxial
        }

        private sealed class LinearConstraint2D
        {
            public double U1, U2, Rhs;
            public string Label;
            public ConstraintSourceKind Kind;
            public int SourceBendRow = -1;
        }

        private sealed class AxisChannel
        {
            public double U1, U2;
            public double[] Dir3D;
            public bool HasValue;
            public double Rhs;
            public bool Conflicted;
            public string ConflictReason;
            public int SampleCount;
            public bool HasTrustedPropTrans;
            public readonly HashSet<int> SourceBendRows = new HashSet<int>();
        }

        private sealed class FaceRegistration
        {
            public RigidFaceInput Input;
            public bool Inconsistent;
            public string InconsistentReason;
            public readonly HashSet<int> ConflictedBendRows = new HashSet<int>();

            public bool HasRotation;
            public bool HasDirectRotation;
            public readonly HashSet<int> RotationConfirmedByBends = new HashSet<int>();
            public double[] Rotation;
            public double[] FlatNormal;
            public double[] BasisE1, BasisE2;

            public readonly List<LinearConstraint2D> Constraints = new List<LinearConstraint2D>();
            public int Rank;
            public double T1, T2;
            public double Rank1U1, Rank1U2, Rank1Rhs;
            public bool CircleConstraintsApplied;
            public bool UsedSecondaryAnchors;
            public bool AxisDecoupled;
            public AxisChannel AxisA;
            public AxisChannel AxisB;
        }

        public static void Solve(List<RigidBendInput> bends, List<RigidFaceInput> faces,
            List<RigidCylinderLink> cylinderLinks, Dictionary<int, FlatBendMeasurement> result, string source,
            bool hasInPlaceConfigDiffModifier = false)
        {
            if (bends == null || bends.Count == 0 || faces == null || faces.Count == 0 || result == null)
                return;

            var bendByRow = new Dictionary<int, RigidBendInput>();
            foreach (RigidBendInput b in bends) bendByRow[b.Row] = b;

            var regByKey = new Dictionary<string, FaceRegistration>();
            var registrations = new List<FaceRegistration>();
            foreach (RigidFaceInput face in faces)
            {
                if (face == null || string.IsNullOrEmpty(face.FaceKey)) continue;
                var reg = new FaceRegistration { Input = face };
                regByKey[face.FaceKey] = reg;
                registrations.Add(reg);
            }

            // Phase 1: Register every flange face directly from Tier-1 (1-to-1) anchors.
            foreach (FaceRegistration reg in registrations)
                RegisterTier1Face(reg, hasInPlaceConfigDiffModifier);

            // Phase 2: Fixpoint loop — measure bends, propagate rigid frames across solved bends,
            // apply Tier-2 auxiliary anchors, and (if needed) propagate corroborated axial constraints.
            var measuredSamples = new HashSet<string>();
            var propagatedLinks = new HashSet<string>();
            var propagationTargetsByBend = new Dictionary<int, HashSet<string>>();
            bool changed = true;
            while (changed)
            {
                changed = false;

                // Step 2A: Measure every bend from every registered face tangent to it.
                foreach (FaceRegistration reg in registrations)
                {
                    if (reg.Inconsistent || !reg.HasRotation || reg.Rank == 0) continue;
                    foreach (RigidBendTangent tan in reg.Input.Tangents)
                    {
                        if (reg.ConflictedBendRows.Contains(tan.BendRow)) continue;
                        RigidBendInput bend;
                        FlatBendMeasurement measurement;
                        if (!bendByRow.TryGetValue(tan.BendRow, out bend)
                            || !result.TryGetValue(tan.BendRow, out measurement)) continue;

                        string sampleKey = reg.Input.FaceKey + "|" + tan.CylinderKey + "|" + tan.BendRow;
                        if (measuredSamples.Contains(sampleKey)) continue;

                        double[] axisFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(reg.Rotation, tan.FoldedAxis));
                        double[] dFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(reg.Rotation, tan.BendDirection));
                        if (axisFlat == null || dFlat == null) continue;

                        if (Math.Abs(FlatGeometry.Dot(axisFlat, bend.FlatCenterAxis)) < AxisParallelDotMin
                            || Math.Abs(FlatGeometry.Dot(dFlat, bend.FlatCenterAxis)) > PerpendicularDotMax
                            || Math.Abs(FlatGeometry.Dot(dFlat, reg.FlatNormal)) > PerpendicularDotMax)
                        {
                            MarkInconsistent(reg, "Huong truc bend tren tam trai khong khop voi mat gap cua bend row=" + tan.BendRow);
                            break;
                        }

                        double tDotD;
                        if (!TryProjectTranslation(reg, dFlat, out tDotD)) continue;

                        measuredSamples.Add(sampleKey);
                        double[] foldedTanInFlat = FlatGeometry.MulMat3(reg.Rotation, tan.TangentPoint);
                        double halfBaMeters = FlatGeometry.Dot(FlatGeometry.Subtract(bend.FlatCenterPoint, foldedTanInFlat), dFlat) - tDotD;
                        double baMm = 2000.0 * halfBaMeters;

                        bool wasSolved = measurement.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(measurement.Error);
                        measurement.Add(baMm, bend.AngleDeg, bend.RadiusMm, source);
                        bool isSolved = measurement.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(measurement.Error);
                        if (!wasSolved && isSolved) changed = true;
                    }
                }

                // Step 2B: Propagate rigid frames across cleanly solved bends.
                // When an in-place config-diff modifier (such as MoveFace) is present, propagate
                // rotation + clean transverse prop-trans first, deferring prop-axial to Step 2D.
                if (cylinderLinks != null)
                {
                    foreach (RigidCylinderLink link in cylinderLinks)
                    {
                        RigidBendInput bend;
                        FlatBendMeasurement measurement;
                        if (!bendByRow.TryGetValue(link.BendRow, out bend)
                            || !result.TryGetValue(link.BendRow, out measurement)) continue;
                        if (!measurement.AllowanceMm.HasValue || !string.IsNullOrWhiteSpace(measurement.Error)) continue;

                        FaceRegistration regA, regB;
                        if (!regByKey.TryGetValue(link.FaceKeyA, out regA)
                            || !regByKey.TryGetValue(link.FaceKeyB, out regB)) continue;

                        if (PropagateAcrossBend(regA, link.TangentA, regB, link.TangentB, bend, measurement.AllowanceMm.Value,
                            link.CylinderKey + "|A->B", propagatedLinks, propagationTargetsByBend,
                            hasInPlaceConfigDiffModifier, !hasInPlaceConfigDiffModifier, false))
                            changed = true;
                        if (PropagateAcrossBend(regB, link.TangentB, regA, link.TangentA, bend, measurement.AllowanceMm.Value,
                            link.CylinderKey + "|B->A", propagatedLinks, propagationTargetsByBend,
                            hasInPlaceConfigDiffModifier, !hasInPlaceConfigDiffModifier, false))
                            changed = true;
                    }
                }

                // Step 2C: When direct + propagated registration stalls, try Tier-2 auxiliary anchors
                // (merged collinear straight edges or intact rigid non-bend edges) only for unsolved bends.
                if (!changed)
                {
                    HashSet<int> unsolvedBends = CollectUnsolvedBends(bends, result);
                    if (unsolvedBends.Count > 0)
                    {
                        foreach (FaceRegistration reg in registrations)
                        {
                            if (reg.Inconsistent || reg.UsedSecondaryAnchors) continue;
                            if (!reg.AxisDecoupled && reg.Rank >= 2) continue;
                            if (reg.AxisDecoupled && !HasOpenDecoupledChannelForUnsolved(reg, unsolvedBends)) continue;
                            bool touchesUnsolved = false;
                            foreach (RigidBendTangent t in reg.Input.Tangents)
                                if (unsolvedBends.Contains(t.BendRow)) { touchesUnsolved = true; break; }
                            if (!touchesUnsolved) continue;
                            reg.UsedSecondaryAnchors = true;
                            if (TryApplySecondaryAnchors(reg, hasInPlaceConfigDiffModifier, unsolvedBends)) changed = true;
                        }
                    }
                }

                // Step 2D: Fallback corroborated prop-axial propagation only when in-place modifiers
                // are active and bends remain unsolved without direct/transverse registration.
                if (!changed && hasInPlaceConfigDiffModifier && cylinderLinks != null)
                {
                    HashSet<int> unsolvedBends = CollectUnsolvedBends(bends, result);
                    if (unsolvedBends.Count > 0)
                    {
                        foreach (RigidCylinderLink link in cylinderLinks)
                        {
                            RigidBendInput bend;
                            FlatBendMeasurement measurement;
                            if (!bendByRow.TryGetValue(link.BendRow, out bend)
                                || !result.TryGetValue(link.BendRow, out measurement)) continue;
                            if (!measurement.AllowanceMm.HasValue || !string.IsNullOrWhiteSpace(measurement.Error)) continue;

                            FaceRegistration regA, regB;
                            if (!regByKey.TryGetValue(link.FaceKeyA, out regA)
                                || !regByKey.TryGetValue(link.FaceKeyB, out regB)) continue;

                            if (TouchesAnyBend(regB, unsolvedBends)
                                && PropagateAcrossBend(regA, link.TangentA, regB, link.TangentB, bend, measurement.AllowanceMm.Value,
                                    link.CylinderKey + "|A->B", propagatedLinks, propagationTargetsByBend,
                                    true, true, true))
                                changed = true;
                            if (TouchesAnyBend(regA, unsolvedBends)
                                && PropagateAcrossBend(regB, link.TangentB, regA, link.TangentA, bend, measurement.AllowanceMm.Value,
                                    link.CylinderKey + "|B->A", propagatedLinks, propagationTargetsByBend,
                                    true, true, true))
                                changed = true;
                        }
                    }
                }
            }

            // Phase 3: Fail-closed propagation of any face rigid-body inconsistency or tainted
            // bend propagation to all downstream faces and adjacent bends.
            bool taintChanged = true;
            while (taintChanged)
            {
                taintChanged = false;
                foreach (FaceRegistration reg in registrations)
                {
                    if (reg.Inconsistent)
                    {
                        foreach (RigidBendTangent tan in reg.Input.Tangents)
                        {
                            FlatBendMeasurement m;
                            if (!result.TryGetValue(tan.BendRow, out m)) continue;
                            if (m.AllowanceMm.HasValue || string.IsNullOrWhiteSpace(m.Error))
                            {
                                m.AllowanceMm = null;
                                m.Samples = 0;
                                m.GeometryUnavailable = false;
                                m.Error = "Hình học mặt phẳng liền kề cạnh uốn không thống nhất giữa hình gập và tấm trải (> 0.001 mm). Chưa xác nhận được hệ số.";
                                taintChanged = true;
                            }
                        }
                    }
                    else if (reg.ConflictedBendRows.Count > 0)
                    {
                        foreach (int badRow in reg.ConflictedBendRows)
                        {
                            FlatBendMeasurement m;
                            if (!result.TryGetValue(badRow, out m)) continue;
                            if (m.AllowanceMm.HasValue || string.IsNullOrWhiteSpace(m.Error))
                            {
                                m.AllowanceMm = null;
                                m.Samples = 0;
                                m.GeometryUnavailable = false;
                                m.Error = "Hình học mặt phẳng liền kề cạnh uốn không thống nhất theo phương đo cạnh uốn (> 0.001 mm). Chưa xác nhận được hệ số.";
                                taintChanged = true;
                            }
                        }
                    }
                }
                foreach (KeyValuePair<int, HashSet<string>> propEntry in propagationTargetsByBend)
                {
                    FlatBendMeasurement m;
                    if (!result.TryGetValue(propEntry.Key, out m) || string.IsNullOrWhiteSpace(m.Error)) continue;
                    foreach (string dstKey in propEntry.Value)
                    {
                        FaceRegistration dstReg;
                        if (!regByKey.TryGetValue(dstKey, out dstReg) || dstReg.Inconsistent) continue;
                        if (!hasInPlaceConfigDiffModifier)
                        {
                            MarkInconsistent(dstReg, "Lan truyen tu bend co sai lech/khong dong nhat row=" + propEntry.Key);
                            taintChanged = true;
                            continue;
                        }
                        if (!HasIndependentRotationConfirmation(dstReg, propEntry.Key, result))
                        {
                            MarkInconsistent(dstReg, "Lan truyen goc xoay tu bend co sai lech/khong dong nhat row=" + propEntry.Key);
                            taintChanged = true;
                            continue;
                        }
                        if (TaintAxisFromBadBend(dstReg, propEntry.Key))
                            taintChanged = true;
                    }
                }
            }
            foreach (FaceRegistration reg in registrations)
            {
                if (reg.Inconsistent)
                    Debug.WriteLine("[CHECK KEGAKI RIGID] Inconsistent face " + reg.Input.FaceKey + ": " + reg.InconsistentReason);
            }

            foreach (RigidBendInput b in bends)
            {
                FlatBendMeasurement m;
                if (!result.TryGetValue(b.Row, out m) || m.AllowanceMm.HasValue || !string.IsNullOrWhiteSpace(m.Error)) continue;
                int touching = 0, anchored = 0, rank1 = 0, rank2 = 0;
                foreach (FaceRegistration reg in registrations)
                {
                    bool hit = false;
                    foreach (RigidBendTangent tan in reg.Input.Tangents)
                        if (tan.BendRow == b.Row) { hit = true; break; }
                    if (!hit) continue;
                    touching++;
                    if (reg.HasRotation) anchored++;
                    if (reg.Rank == 1) rank1++;
                    if (reg.Rank == 2) rank2++;
                }
                Debug.WriteLine("[CHECK KEGAKI RIGID] Unresolved bend row=" + b.Row
                    + ": touchingFaces=" + touching + ", rotated=" + anchored + ", rank1=" + rank1 + ", rank2=" + rank2);
            }
        }

        private static void RegisterTier1Face(FaceRegistration reg, bool hasInPlaceConfigDiffModifier)
        {
            double[] fN = FlatGeometry.Normalize(reg.Input.FoldedNormal);
            if (fN == null) { MarkInconsistent(reg, "Phap tuyen mat phang gap khong hop le."); return; }

            // 1. Rotation from Tier-1 (1-to-1) straight edges.
            foreach (RigidLineAnchor line in reg.Input.LineAnchors)
            {
                if (!line.IsOneToOne) continue;
                double[] qN;
                double[] candidate = RotationFromLineAnchor(fN, line, out qN);
                if (candidate == null) continue;
                TryApplyRotation(reg, candidate, qN, "line:" + line.EdgeKey, true);
                if (reg.Inconsistent) return;
            }

            // 2. If no Tier-1 straight edge established rotation, try pairs of Tier-1 circles.
            if (!reg.HasRotation && reg.Input.CircleAnchors.Count >= 2)
            {
                for (int i = 0; i < reg.Input.CircleAnchors.Count && !reg.Inconsistent; i++)
                {
                    RigidCircleAnchor c1 = reg.Input.CircleAnchors[i];
                    if (!c1.IsOneToOne) continue;
                    double[] qN1 = FlatGeometry.Normalize(c1.FlatNormal);
                    if (qN1 == null) continue;
                    for (int j = i + 1; j < reg.Input.CircleAnchors.Count && !reg.Inconsistent; j++)
                    {
                        RigidCircleAnchor c2 = reg.Input.CircleAnchors[j];
                        if (!c2.IsOneToOne) continue;
                        double[] qN2 = FlatGeometry.Normalize(c2.FlatNormal);
                        if (qN2 == null) continue;
                        if (FlatGeometry.Dot(qN1, qN2) < ParallelDotMin)
                        {
                            MarkInconsistent(reg, "Hai lo tron tren cung mat co phap tuyen tam trai khac nhau.");
                            return;
                        }
                        double[] fVec = FlatGeometry.Subtract(c2.FoldedCenter, c1.FoldedCenter);
                        double[] qVec = FlatGeometry.Subtract(c2.FlatCenter, c1.FlatCenter);
                        // Remove any tiny out-of-plane component before comparing distance.
                        fVec = FlatGeometry.Subtract(fVec, FlatGeometry.Scale(fN, FlatGeometry.Dot(fVec, fN)));
                        qVec = FlatGeometry.Subtract(qVec, FlatGeometry.Scale(qN1, FlatGeometry.Dot(qVec, qN1)));
                        double fDist = FlatGeometry.Length(fVec);
                        double qDist = FlatGeometry.Length(qVec);
                        if (fDist < CirclePairMinSpacingMeters && qDist < CirclePairMinSpacingMeters) continue;
                        if (Math.Abs(fDist - qDist) > TranslationToleranceMeters)
                        {
                            MarkInconsistent(reg, "Khoang cach giua hai lo tron tren cung mat lech > 0.001 mm (" + (Math.Abs(fDist - qDist) * 1000.0).ToString("0.####") + " mm).");
                            return;
                        }
                        double[] fT = FlatGeometry.Scale(fVec, 1.0 / fDist);
                        double[] qT = FlatGeometry.Scale(qVec, 1.0 / qDist);
                        double[] fW = FlatGeometry.Normalize(FlatGeometry.Cross(fN, fT));
                        double[] qW = FlatGeometry.Normalize(FlatGeometry.Cross(qN1, qT));
                        if (fW == null || qW == null) continue;
                        double[] candidate = FlatGeometry.RotationFromBases(fT, fW, fN, qT, qW, qN1);
                        TryApplyRotation(reg, candidate, qN1, "circles:" + c1.EdgeKey + "+" + c2.EdgeKey, true);
                    }
                }
            }

            if (!reg.HasRotation || reg.Inconsistent) return;

            // 3. Infinite-line translation constraints from Tier-1 straight edges.
            foreach (RigidLineAnchor line in reg.Input.LineAnchors)
            {
                if (!line.IsOneToOne) continue;
                AddLineTranslationConstraint(reg, line, true, ConstraintSourceKind.Tier1Line);
                if (reg.Inconsistent) return;
            }

            // 4. Point translation constraints from Tier-1 circles.
            ApplyTier1CircleConstraints(reg);
            if (reg.Inconsistent) return;

            ResolveTranslation(reg, hasInPlaceConfigDiffModifier);
        }

        private static HashSet<int> CollectUnsolvedBends(List<RigidBendInput> bends, Dictionary<int, FlatBendMeasurement> result)
        {
            var unsolved = new HashSet<int>();
            foreach (RigidBendInput b in bends)
            {
                FlatBendMeasurement m;
                if (result.TryGetValue(b.Row, out m) && !m.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(m.Error))
                    unsolved.Add(b.Row);
            }
            return unsolved;
        }

        private static bool TouchesAnyBend(FaceRegistration reg, HashSet<int> bendRows)
        {
            if (reg == null || bendRows == null || bendRows.Count == 0) return false;
            foreach (RigidBendTangent t in reg.Input.Tangents)
                if (bendRows.Contains(t.BendRow)) return true;
            return false;
        }

        private static bool HasOpenDecoupledChannelForUnsolved(FaceRegistration reg, HashSet<int> unsolvedBends)
        {
            if (reg == null || !reg.AxisDecoupled || !reg.HasRotation || reg.AxisA == null || reg.AxisB == null) return false;
            foreach (RigidBendTangent t in reg.Input.Tangents)
            {
                if (!unsolvedBends.Contains(t.BendRow)) continue;
                double[] dFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(reg.Rotation, t.BendDirection));
                if (dFlat == null) continue;
                if (Math.Abs(FlatGeometry.Dot(dFlat, reg.AxisA.Dir3D)) >= ParallelDotMin
                    && !reg.AxisA.HasValue && !reg.AxisA.Conflicted) return true;
                if (Math.Abs(FlatGeometry.Dot(dFlat, reg.AxisB.Dir3D)) >= ParallelDotMin
                    && !reg.AxisB.HasValue && !reg.AxisB.Conflicted) return true;
            }
            return false;
        }

        private static bool TryApplySecondaryAnchors(FaceRegistration reg, bool hasInPlaceConfigDiffModifier,
            HashSet<int> unsolvedBends)
        {
            double[] fN = FlatGeometry.Normalize(reg.Input.FoldedNormal);
            if (fN == null) return false;

            bool hadRotation = reg.HasRotation;
            int prevRank = reg.Rank;
            bool gainedDecoupledValue = false;

            // Case A: Face has no rotation yet, has >= 1 Tier-1 circle, and has Tier-2 merged straight edges.
            if (!reg.HasRotation && reg.Input.CircleAnchors.Count > 0)
            {
                double[] mergedRot = null;
                double[] mergedNormal = null;
                bool rotConflict = false;
                foreach (RigidLineAnchor line in reg.Input.LineAnchors)
                {
                    if (line.IsOneToOne) continue;
                    double[] qN;
                    double[] candidate = RotationFromLineAnchor(fN, line, out qN);
                    if (candidate == null) continue;
                    if (mergedRot == null) { mergedRot = candidate; mergedNormal = qN; }
                    else if (FlatGeometry.Dot(mergedNormal, qN) < ParallelDotMin
                        || MaxMatrixDiff(mergedRot, candidate) > RotationTolerance)
                    { rotConflict = true; break; }
                }
                if (mergedRot != null && !rotConflict)
                {
                    // Verify all Tier-1 circles share the same flat normal before adopting merged rotation.
                    bool circlesAgree = true;
                    foreach (RigidCircleAnchor c in reg.Input.CircleAnchors)
                    {
                        if (!c.IsOneToOne) continue;
                        double[] cn = FlatGeometry.Normalize(c.FlatNormal);
                        if (cn == null || FlatGeometry.Dot(cn, mergedNormal) < ParallelDotMin) { circlesAgree = false; break; }
                    }
                    if (circlesAgree)
                    {
                        TryApplyRotation(reg, mergedRot, mergedNormal, "tier2-merged", true);
                        if (!reg.Inconsistent)
                        {
                            ApplyTier1CircleConstraints(reg);
                            if (!reg.Inconsistent) ResolveTranslation(reg, hasInPlaceConfigDiffModifier);
                        }
                    }
                }
            }

            if (!reg.HasRotation || reg.Inconsistent) return false;

            // Case B: Face has rotation and needs additional translation constraints — try Tier-2 merged
            // straight edges or intact rigid 1-to-1 straight edges that match R_F.
            if (!reg.AxisDecoupled && reg.Rank < 2 || (reg.AxisDecoupled && HasOpenDecoupledChannelForUnsolved(reg, unsolvedBends)))
            {
                var candidateConstraints = new List<LinearConstraint2D>();
                foreach (RigidLineAnchor line in reg.Input.LineAnchors)
                {
                    if (line.IsOneToOne) continue;
                    double[] qN;
                    double[] candidate = RotationFromLineAnchor(fN, line, out qN);
                    if (candidate == null) continue;
                    if (FlatGeometry.Dot(reg.FlatNormal, qN) < ParallelDotMin
                        || MaxMatrixDiff(reg.Rotation, candidate) > RotationTolerance) continue;
                    LinearConstraint2D c = BuildLineConstraint(reg, line, ConstraintSourceKind.Tier2Aux);
                    if (c != null) candidateConstraints.Add(c);
                }

                // Also consider intact rigid 1-to-1 straight edges (neither vertex touches a bend cylinder
                // and |L_flat - L_folded| <= 1e-6 m) to supply an axial midpoint constraint along qT.
                foreach (RigidLineAnchor line in reg.Input.LineAnchors)
                {
                    if (!line.IsIntactRigid) continue;
                    double[] qT = FlatGeometry.Normalize(FlatGeometry.Subtract(line.FlatB, line.FlatA));
                    if (qT == null) continue;
                    double[] fMid = FlatGeometry.Scale(FlatGeometry.Add(line.FoldedA, line.FoldedB), 0.5);
                    double[] qMid = FlatGeometry.Scale(FlatGeometry.Add(line.FlatA, line.FlatB), 0.5);
                    double[] delta = FlatGeometry.Subtract(qMid, FlatGeometry.MulMat3(reg.Rotation, fMid));
                    LinearConstraint2D c = BuildDirectionalConstraint(reg, qT, FlatGeometry.Dot(qT, delta),
                        "intact:" + line.EdgeKey, ConstraintSourceKind.Tier2Aux);
                    if (c != null) candidateConstraints.Add(c);
                }

                if (candidateConstraints.Count > 0)
                {
                    if (reg.AxisDecoupled)
                    {
                        var candsA = new List<LinearConstraint2D>();
                        var candsB = new List<LinearConstraint2D>();
                        foreach (LinearConstraint2D c in candidateConstraints)
                        {
                            double dotA = c.U1 * reg.AxisA.U1 + c.U2 * reg.AxisA.U2;
                            double dotB = c.U1 * reg.AxisB.U1 + c.U2 * reg.AxisB.U2;
                            if (Math.Abs(dotA) >= ParallelDotMin && Math.Abs(dotB) <= PerpendicularDotMax)
                            {
                                if (!reg.AxisA.HasValue && !reg.AxisA.Conflicted) candsA.Add(c);
                            }
                            else if (Math.Abs(dotB) >= ParallelDotMin && Math.Abs(dotA) <= PerpendicularDotMax)
                            {
                                if (!reg.AxisB.HasValue && !reg.AxisB.Conflicted) candsB.Add(c);
                            }
                        }
                        if (TryApplyConsistentSecondaryBucket(reg, reg.AxisA, candsA)) gainedDecoupledValue = true;
                        if (TryApplyConsistentSecondaryBucket(reg, reg.AxisB, candsB)) gainedDecoupledValue = true;
                    }
                    else
                    {
                        // Validate ALL secondary constraints together with existing constraints before committing;
                        // if any secondary constraint contradicts, do not commit (fail-closed without corrupting Tier-1).
                        var trial = new List<LinearConstraint2D>(reg.Constraints.Count + candidateConstraints.Count);
                        trial.AddRange(reg.Constraints);
                        trial.AddRange(candidateConstraints);
                        int trialRank;
                        double t1, t2, r1u1, r1u2, r1rhs;
                        string err;
                        if (TrySolveConstraints(trial, out trialRank, out t1, out t2, out r1u1, out r1u2, out r1rhs, out err)
                            && trialRank > reg.Rank)
                        {
                            reg.Constraints.AddRange(candidateConstraints);
                            reg.Rank = trialRank;
                            reg.T1 = t1; reg.T2 = t2;
                            reg.Rank1U1 = r1u1; reg.Rank1U2 = r1u2; reg.Rank1Rhs = r1rhs;
                        }
                        else if (err != null)
                        {
                            Debug.WriteLine("[CHECK KEGAKI RIGID] Rejected secondary anchors on face " + reg.Input.FaceKey + ": " + err);
                        }
                    }
                }
            }

            return (!hadRotation && reg.HasRotation) || gainedDecoupledValue || (!reg.AxisDecoupled && reg.Rank > prevRank);
        }

        private static bool TryApplyConsistentSecondaryBucket(FaceRegistration reg, AxisChannel channel,
            List<LinearConstraint2D> cands)
        {
            if (channel == null || channel.HasValue || channel.Conflicted || cands == null || cands.Count == 0)
                return false;
            double? refVal = null;
            foreach (LinearConstraint2D c in cands)
            {
                double dot = c.U1 * channel.U1 + c.U2 * channel.U2;
                double val = (dot >= 0 ? 1.0 : -1.0) * c.Rhs;
                if (!refVal.HasValue) refVal = val;
                else if (Math.Abs(refVal.Value - val) > TranslationToleranceMeters)
                {
                    Debug.WriteLine("[CHECK KEGAKI RIGID] Rejected conflicting secondary anchors on decoupled face " + reg.Input.FaceKey);
                    return false;
                }
            }
            bool gained = false;
            foreach (LinearConstraint2D c in cands)
                if (TryAddConstraintToDecoupledFace(reg, c)) gained = true;
            return gained;
        }

        private static bool PropagateAcrossBend(FaceRegistration src, RigidBendTangent tanSrc,
            FaceRegistration dst, RigidBendTangent tanDst, RigidBendInput bend, double baMm,
            string linkKey, HashSet<string> propagatedLinks, Dictionary<int, HashSet<string>> propagationTargetsByBend,
            bool hasInPlaceConfigDiffModifier, bool allowAxial, bool requireCorroboratedAxial)
        {
            if (src.Inconsistent || !src.HasRotation || dst.Inconsistent) return false;
            if (src.ConflictedBendRows.Contains(bend.Row)) return false;

            double[] dSrcFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(src.Rotation, tanSrc.BendDirection));
            double[] aSrcFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(src.Rotation, tanSrc.FoldedAxis));
            if (dSrcFlat == null || aSrcFlat == null) return false;

            double srcAxialT = 0;
            bool hasAxial = allowAxial && TryProjectTranslation(src, aSrcFlat, out srcAxialT)
                && (!requireCorroboratedAxial || HasCorroboratedTranslationAlong(src, aSrcFlat, srcAxialT));
            string stepKey = linkKey + (hasAxial ? "|AX" : "|TR");
            if (propagatedLinks.Contains(stepKey)) return false;

            double[] fDstN = FlatGeometry.Normalize(dst.Input.FoldedNormal);
            double[] dDst = FlatGeometry.Normalize(tanDst.BendDirection);
            if (fDstN == null || dDst == null) return false;

            double[] dDstFlat = FlatGeometry.Scale(dSrcFlat, -1.0);
            double[] qN = src.FlatNormal;
            double[] f2 = FlatGeometry.Normalize(FlatGeometry.Cross(fDstN, dDst));
            double[] q2 = FlatGeometry.Normalize(FlatGeometry.Cross(qN, dDstFlat));
            if (f2 == null || q2 == null) return false;

            double[] candidateRot = FlatGeometry.RotationFromBases(dDst, f2, fDstN, dDstFlat, q2, qN);

            bool hadRotation = dst.HasRotation;
            int prevRank = dst.Rank;
            bool wasDecoupled = dst.AxisDecoupled;

            TryApplyRotation(dst, candidateRot, qN, "prop:" + bend.Row, false, bend.Row);
            if (dst.Inconsistent) return false;

            HashSet<string> propTargets;
            if (!propagationTargetsByBend.TryGetValue(bend.Row, out propTargets))
                propagationTargetsByBend.Add(bend.Row, propTargets = new HashSet<string>());
            propTargets.Add(dst.Input.FaceKey);

            // If dst just acquired rotation and has Tier-1 circles (e.g. a flange with 1 circular hole), apply them now.
            ApplyTier1CircleConstraints(dst);
            if (dst.Inconsistent) return false;

            propagatedLinks.Add(stepKey);
            bool gainedDecoupledValue = false;

            // Transverse translation constraint along dDstFlat across the solved bend.
            string transKey = linkKey + "|TR";
            if (!propagatedLinks.Contains(transKey + "|DONE"))
            {
                propagatedLinks.Add(transKey + "|DONE");
                double[] foldedTanInFlat = FlatGeometry.MulMat3(dst.Rotation, tanDst.TangentPoint);
                double rhsTrans = FlatGeometry.Dot(FlatGeometry.Subtract(bend.FlatCenterPoint, foldedTanInFlat), dDstFlat)
                    - 0.5 * (baMm / 1000.0);
                LinearConstraint2D cTrans = BuildDirectionalConstraint(dst, dDstFlat, rhsTrans,
                    "prop-trans:" + bend.Row, ConstraintSourceKind.PropTrans, bend.Row);
                if (cTrans != null)
                {
                    if (dst.AxisDecoupled)
                    {
                        if (TryAddConstraintToDecoupledFace(dst, cTrans)) gainedDecoupledValue = true;
                    }
                    else
                        dst.Constraints.Add(cTrans);
                }
            }

            // Axial translation constraint along aSrcFlat (no shear along bend axis).
            if (hasAxial && !propagatedLinks.Contains(linkKey + "|AX|DONE"))
            {
                propagatedLinks.Add(linkKey + "|AX|DONE");
                double[] pSrc = tanSrc.TangentPoint;
                double[] axis = FlatGeometry.Normalize(tanSrc.FoldedAxis);
                if (axis != null)
                {
                    double along = FlatGeometry.Dot(FlatGeometry.Subtract(pSrc, tanDst.TangentPoint), axis);
                    double[] pDst = FlatGeometry.Add(tanDst.TangentPoint, FlatGeometry.Scale(axis, along));
                    double rhsAxial = FlatGeometry.Dot(
                        FlatGeometry.Subtract(FlatGeometry.MulMat3(src.Rotation, pSrc), FlatGeometry.MulMat3(dst.Rotation, pDst)),
                        aSrcFlat) + srcAxialT;
                    LinearConstraint2D cAxial = BuildDirectionalConstraint(dst, aSrcFlat, rhsAxial,
                        "prop-axial:" + bend.Row, ConstraintSourceKind.PropAxial, bend.Row);
                    if (cAxial != null)
                    {
                        if (dst.AxisDecoupled)
                        {
                            if (TryAddConstraintToDecoupledFace(dst, cAxial)) gainedDecoupledValue = true;
                        }
                        else
                            dst.Constraints.Add(cAxial);
                    }
                }
            }

            if (!dst.AxisDecoupled)
                ResolveTranslation(dst, hasInPlaceConfigDiffModifier);
            return !dst.Inconsistent
                && ((!hadRotation && dst.HasRotation)
                    || gainedDecoupledValue
                    || (!wasDecoupled && !dst.AxisDecoupled && dst.Rank > prevRank));
        }

        private static bool HasCorroboratedTranslationAlong(FaceRegistration src, double[] unitDir3D, double projectedValue)
        {
            if (src == null || src.Inconsistent || !src.HasRotation || unitDir3D == null) return false;
            double[] fN = FlatGeometry.Normalize(src.Input.FoldedNormal);
            if (fN == null) return false;

            // Reject if any rotation-compatible Tier-2 straight edge contradicts projectedValue along unitDir3D.
            int agreeingTier2Edges = 0;
            var distinctFlatPositions = new List<double>();
            foreach (RigidLineAnchor line in src.Input.LineAnchors)
            {
                double[] qT = FlatGeometry.Normalize(FlatGeometry.Subtract(line.FlatB, line.FlatA));
                double[] qW = qT == null ? null : FlatGeometry.Normalize(FlatGeometry.Cross(src.FlatNormal, qT));
                if (qW == null) continue;
                double align = FlatGeometry.Dot(qW, unitDir3D);
                if (Math.Abs(align) < ParallelDotMin) continue;

                if (!line.IsOneToOne)
                {
                    double[] qN;
                    double[] candidate = RotationFromLineAnchor(fN, line, out qN);
                    if (candidate == null || FlatGeometry.Dot(src.FlatNormal, qN) < ParallelDotMin
                        || MaxMatrixDiff(src.Rotation, candidate) > RotationTolerance) continue;
                }

                double sign = align >= 0 ? 1.0 : -1.0;
                double[] delta = FlatGeometry.Subtract(line.FlatA, FlatGeometry.MulMat3(src.Rotation, line.FoldedA));
                double val = sign * FlatGeometry.Dot(qW, delta);
                if (!BendValueMath.IsFinite(val)) continue;
                if (Math.Abs(val - projectedValue) > TranslationToleranceMeters)
                    return false;

                if (!line.IsOneToOne) agreeingTier2Edges++;

                double flatPos = FlatGeometry.Dot(unitDir3D, line.FlatA);
                bool seenPos = false;
                for (int i = 0; i < distinctFlatPositions.Count; i++)
                {
                    if (Math.Abs(distinctFlatPositions[i] - flatPos) <= CirclePairMinSpacingMeters)
                    { seenPos = true; break; }
                }
                if (!seenPos) distinctFlatPositions.Add(flatPos);
            }

            if (src.AxisDecoupled)
            {
                AxisChannel ch = null;
                if (src.AxisA != null && Math.Abs(FlatGeometry.Dot(src.AxisA.Dir3D, unitDir3D)) >= ParallelDotMin)
                    ch = src.AxisA;
                else if (src.AxisB != null && Math.Abs(FlatGeometry.Dot(src.AxisB.Dir3D, unitDir3D)) >= ParallelDotMin)
                    ch = src.AxisB;
                if (ch == null || ch.Conflicted || !ch.HasValue) return false;
                if (ch.HasTrustedPropTrans) return true;
            }

            foreach (RigidCircleAnchor c in src.Input.CircleAnchors)
                if (c.IsOneToOne) return true;

            int propTransCount = 0;
            foreach (LinearConstraint2D c in src.Constraints)
            {
                if (c.Kind == ConstraintSourceKind.Tier1Circle) continue;
                double[] u3D = FlatGeometry.Add(FlatGeometry.Scale(src.BasisE1, c.U1), FlatGeometry.Scale(src.BasisE2, c.U2));
                double dot = FlatGeometry.Dot(u3D, unitDir3D);
                if (Math.Abs(dot) < ParallelDotMin) continue;
                double val = (dot >= 0 ? 1.0 : -1.0) * c.Rhs;
                if (Math.Abs(val - projectedValue) > TranslationToleranceMeters) return false;
                if (c.Kind == ConstraintSourceKind.PropTrans) propTransCount++;
            }

            return propTransCount >= 1 || distinctFlatPositions.Count >= 2 || agreeingTier2Edges >= 2;
        }

        private static bool HasIndependentRotationConfirmation(FaceRegistration reg, int badBendRow,
            Dictionary<int, FlatBendMeasurement> result)
        {
            if (reg.HasDirectRotation) return true;
            foreach (int rotRow in reg.RotationConfirmedByBends)
            {
                if (rotRow == badBendRow) continue;
                FlatBendMeasurement m;
                if (result.TryGetValue(rotRow, out m) && m.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(m.Error))
                    return true;
            }
            return false;
        }

        private static bool TaintAxisFromBadBend(FaceRegistration dstReg, int badBendRow)
        {
            if (dstReg.AxisDecoupled)
            {
                bool channelTainted = false;
                foreach (AxisChannel ch in new[] { dstReg.AxisA, dstReg.AxisB })
                {
                    if (ch != null && !ch.Conflicted && ch.SourceBendRows.Contains(badBendRow))
                    {
                        ch.Conflicted = true;
                        ch.HasValue = false;
                        ch.ConflictReason = "Lan truyen tu bend khong dong nhat row=" + badBendRow;
                        channelTainted = true;
                    }
                }
                if (!channelTainted) return false;
                int beforeCount = dstReg.ConflictedBendRows.Count;
                SyncConflictedBendRowsFromAxes(dstReg);
                dstReg.Rank = (dstReg.AxisA.HasValue ? 1 : 0) + (dstReg.AxisB.HasValue ? 1 : 0);
                if (dstReg.AxisA.Conflicted && dstReg.AxisB.Conflicted)
                {
                    MarkInconsistent(dstReg, "Ca hai truc truc giao tren mat deu bi lan truyen loi (row=" + badBendRow + ").");
                    return true;
                }
                return dstReg.ConflictedBendRows.Count > beforeCount;
            }

            var taintedDirs = new List<LinearConstraint2D>();
            foreach (LinearConstraint2D c in dstReg.Constraints)
                if (c.SourceBendRow == badBendRow) taintedDirs.Add(c);
            if (taintedDirs.Count == 0) return false;

            foreach (LinearConstraint2D tc in taintedDirs)
            {
                foreach (LinearConstraint2D other in dstReg.Constraints)
                {
                    if (other.Kind == ConstraintSourceKind.Tier1Circle) continue;
                    double dot = Math.Abs(tc.U1 * other.U1 + tc.U2 * other.U2);
                    if (dot > PerpendicularDotMax && dot < ParallelDotMin)
                    {
                        MarkInconsistent(dstReg, "Lan truyen tu bend khong dong nhat row=" + badBendRow + " tren mat co rang buoc xien.");
                        return true;
                    }
                }
            }

            bool addedNew = false;
            foreach (RigidBendTangent tan in dstReg.Input.Tangents)
            {
                double[] dFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(dstReg.Rotation, tan.BendDirection));
                if (dFlat == null) continue;
                double d1 = FlatGeometry.Dot(dFlat, dstReg.BasisE1);
                double d2 = FlatGeometry.Dot(dFlat, dstReg.BasisE2);
                double dLen = Math.Sqrt(d1 * d1 + d2 * d2);
                if (dLen < 1e-6) continue;
                d1 /= dLen; d2 /= dLen;
                foreach (LinearConstraint2D tc in taintedDirs)
                {
                    double dot = Math.Abs(tc.U1 * d1 + tc.U2 * d2);
                    if (dot > PerpendicularDotMax && dot < ParallelDotMin)
                    {
                        MarkInconsistent(dstReg, "Lan truyen tu bend khong dong nhat row=" + badBendRow + " lech truc bend.");
                        return true;
                    }
                    if (dot >= ParallelDotMin && dstReg.ConflictedBendRows.Add(tan.BendRow))
                        addedNew = true;
                }
            }
            return addedNew;
        }

        private static double[] RotationFromLineAnchor(double[] fN, RigidLineAnchor line, out double[] qN)
        {
            qN = FlatGeometry.Normalize(line.FlatNormal);
            double[] fT = FlatGeometry.Normalize(FlatGeometry.Subtract(line.FoldedB, line.FoldedA));
            double[] qT = FlatGeometry.Normalize(FlatGeometry.Subtract(line.FlatB, line.FlatA));
            if (qN == null || fT == null || qT == null) return null;
            if (Math.Abs(FlatGeometry.Dot(fT, fN)) > 1e-4 || Math.Abs(FlatGeometry.Dot(qT, qN)) > 1e-4) return null;
            double[] fW = FlatGeometry.Normalize(FlatGeometry.Cross(fN, fT));
            double[] qW = FlatGeometry.Normalize(FlatGeometry.Cross(qN, qT));
            if (fW == null || qW == null) return null;
            return FlatGeometry.RotationFromBases(fT, fW, fN, qT, qW, qN);
        }

        private static void TryApplyRotation(FaceRegistration reg, double[] candidate, double[] qN, string label,
            bool isDirectAnchor = false, int sourceBendRow = -1)
        {
            if (reg.Inconsistent || candidate == null || qN == null) return;
            if (!reg.HasRotation)
            {
                reg.HasRotation = true;
                reg.Rotation = candidate;
                reg.FlatNormal = qN;
                BuildPlaneBasis(qN, out reg.BasisE1, out reg.BasisE2);
                if (isDirectAnchor) reg.HasDirectRotation = true;
                if (sourceBendRow >= 0) reg.RotationConfirmedByBends.Add(sourceBendRow);
                return;
            }
            if (FlatGeometry.Dot(reg.FlatNormal, qN) < ParallelDotMin)
            {
                MarkInconsistent(reg, "Phap tuyen tam trai khong dong nhat (" + label + ").");
                return;
            }
            double diff = MaxMatrixDiff(reg.Rotation, candidate);
            if (diff > RotationTolerance)
            {
                MarkInconsistent(reg, "Goc xoay 3D cua mat phang khong dong nhat (" + label + ", dR=" + diff.ToString("0.######") + ").");
                return;
            }
            if (isDirectAnchor) reg.HasDirectRotation = true;
            if (sourceBendRow >= 0) reg.RotationConfirmedByBends.Add(sourceBendRow);
        }

        private static void ApplyTier1CircleConstraints(FaceRegistration reg)
        {
            if (reg.Inconsistent || !reg.HasRotation || reg.CircleConstraintsApplied) return;
            reg.CircleConstraintsApplied = true;
            foreach (RigidCircleAnchor c in reg.Input.CircleAnchors)
            {
                if (!c.IsOneToOne) continue;
                double[] qN = FlatGeometry.Normalize(c.FlatNormal);
                if (qN == null || FlatGeometry.Dot(reg.FlatNormal, qN) < ParallelDotMin)
                {
                    MarkInconsistent(reg, "Phap tuyen duong tron khong khop phap tuyen mat trai (" + c.EdgeKey + ").");
                    return;
                }
                double[] delta = FlatGeometry.Subtract(c.FlatCenter, FlatGeometry.MulMat3(reg.Rotation, c.FoldedCenter));
                reg.Constraints.Add(new LinearConstraint2D
                {
                    U1 = 1.0,
                    U2 = 0.0,
                    Rhs = FlatGeometry.Dot(reg.BasisE1, delta),
                    Label = "circle-e1:" + c.EdgeKey,
                    Kind = ConstraintSourceKind.Tier1Circle
                });
                reg.Constraints.Add(new LinearConstraint2D
                {
                    U1 = 0.0,
                    U2 = 1.0,
                    Rhs = FlatGeometry.Dot(reg.BasisE2, delta),
                    Label = "circle-e2:" + c.EdgeKey,
                    Kind = ConstraintSourceKind.Tier1Circle
                });
            }
        }

        private static void AddLineTranslationConstraint(FaceRegistration reg, RigidLineAnchor line, bool strictEndpointCheck,
            ConstraintSourceKind kind)
        {
            LinearConstraint2D c = BuildLineConstraint(reg, line, kind);
            if (c == null) return;
            if (strictEndpointCheck)
            {
                double[] qT = FlatGeometry.Normalize(FlatGeometry.Subtract(line.FlatB, line.FlatA));
                double[] qW = qT == null ? null : FlatGeometry.Normalize(FlatGeometry.Cross(reg.FlatNormal, qT));
                if (qW != null)
                {
                    double rhsB = FlatGeometry.Dot(qW, FlatGeometry.Subtract(line.FlatB, FlatGeometry.MulMat3(reg.Rotation, line.FoldedB)));
                    if (Math.Abs(rhsB - c.Rhs) > TranslationToleranceMeters)
                    {
                        MarkInconsistent(reg, "Hai dau canh khong thang hang sau phep xoay (" + line.EdgeKey + ").");
                        return;
                    }
                }
            }
            reg.Constraints.Add(c);
        }

        private static LinearConstraint2D BuildLineConstraint(FaceRegistration reg, RigidLineAnchor line, ConstraintSourceKind kind)
        {
            double[] qT = FlatGeometry.Normalize(FlatGeometry.Subtract(line.FlatB, line.FlatA));
            if (qT == null) return null;
            double[] qW = FlatGeometry.Normalize(FlatGeometry.Cross(reg.FlatNormal, qT));
            if (qW == null) return null;
            double[] delta = FlatGeometry.Subtract(line.FlatA, FlatGeometry.MulMat3(reg.Rotation, line.FoldedA));
            return BuildDirectionalConstraint(reg, qW, FlatGeometry.Dot(qW, delta), "line:" + line.EdgeKey, kind);
        }

        private static LinearConstraint2D BuildDirectionalConstraint(FaceRegistration reg, double[] unitDir3D, double rhs,
            string label, ConstraintSourceKind kind, int sourceBendRow = -1)
        {
            if (unitDir3D == null || !BendValueMath.IsFinite(rhs)) return null;
            double u1 = FlatGeometry.Dot(unitDir3D, reg.BasisE1);
            double u2 = FlatGeometry.Dot(unitDir3D, reg.BasisE2);
            double len = Math.Sqrt(u1 * u1 + u2 * u2);
            if (len < 1e-6) return null;
            return new LinearConstraint2D
            {
                U1 = u1 / len,
                U2 = u2 / len,
                Rhs = rhs / len,
                Label = label,
                Kind = kind,
                SourceBendRow = sourceBendRow
            };
        }

        private static void ResolveTranslation(FaceRegistration reg, bool allowOrthogonalAxisFallback = false)
        {
            if (reg.Inconsistent || !reg.HasRotation || reg.Constraints.Count == 0 || reg.AxisDecoupled) return;
            int rank;
            double t1, t2, r1u1, r1u2, r1rhs;
            string err;
            if (!TrySolveConstraints(reg.Constraints, out rank, out t1, out t2, out r1u1, out r1u2, out r1rhs, out err))
            {
                if (allowOrthogonalAxisFallback && TryDecoupleOrthogonalAxes(reg, err))
                    return;
                MarkInconsistent(reg, err);
                return;
            }
            reg.Rank = rank;
            reg.T1 = t1; reg.T2 = t2;
            reg.Rank1U1 = r1u1; reg.Rank1U2 = r1u2; reg.Rank1Rhs = r1rhs;
        }

        // When the model contains an active configuration-differential in-place modifier
        // (such as MoveFace / 面の移動 inside Flat-Pattern) whose GetFaces() is empty in SOLIDWORKS,
        // decouple translation into two canonical orthogonal channels aligned with the face's bend
        // directions (AxisA, AxisB), keeping each channel independent and fail-closed.
        private static bool TryDecoupleOrthogonalAxes(FaceRegistration reg, string full2DError)
        {
            if (reg.Input.Tangents.Count == 0 || !reg.HasRotation) return false;

            double[] seedDir = null;
            foreach (RigidBendTangent tan in reg.Input.Tangents)
            {
                double[] dFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(reg.Rotation, tan.BendDirection));
                if (dFlat != null) { seedDir = dFlat; break; }
            }
            if (seedDir == null) return false;

            double ua1 = FlatGeometry.Dot(seedDir, reg.BasisE1);
            double ua2 = FlatGeometry.Dot(seedDir, reg.BasisE2);
            double uaLen = Math.Sqrt(ua1 * ua1 + ua2 * ua2);
            if (uaLen < 1.0 - 1e-4) return false;
            ua1 /= uaLen; ua2 /= uaLen;
            double ub1 = -ua2, ub2 = ua1;

            double[] ua3D = FlatGeometry.Normalize(FlatGeometry.Add(FlatGeometry.Scale(reg.BasisE1, ua1), FlatGeometry.Scale(reg.BasisE2, ua2)));
            double[] ub3D = FlatGeometry.Normalize(FlatGeometry.Add(FlatGeometry.Scale(reg.BasisE1, ub1), FlatGeometry.Scale(reg.BasisE2, ub2)));
            if (ua3D == null || ub3D == null) return false;

            // Every bend tangent on this face must lie purely along AxisA or AxisB.
            foreach (RigidBendTangent tan in reg.Input.Tangents)
            {
                double[] dFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(reg.Rotation, tan.BendDirection));
                if (dFlat == null) return false;
                double alignA = Math.Abs(FlatGeometry.Dot(dFlat, ua3D));
                double alignB = Math.Abs(FlatGeometry.Dot(dFlat, ub3D));
                if (!((alignA >= ParallelDotMin && alignB <= PerpendicularDotMax)
                    || (alignB >= ParallelDotMin && alignA <= PerpendicularDotMax)))
                    return false;
            }

            var samplesA = new List<double>();
            var samplesB = new List<double>();
            var sourcesA = new HashSet<int>();
            var sourcesB = new HashSet<int>();
            bool propTransA = false, propTransB = false;

            foreach (LinearConstraint2D c in reg.Constraints)
            {
                // Circles are stored along arbitrary (BasisE1, BasisE2); project CircleAnchors directly below.
                if (c.Kind == ConstraintSourceKind.Tier1Circle) continue;
                double dotA = c.U1 * ua1 + c.U2 * ua2;
                double dotB = c.U1 * ub1 + c.U2 * ub2;
                if (Math.Abs(dotA) >= ParallelDotMin && Math.Abs(dotB) <= PerpendicularDotMax)
                {
                    double val = (dotA >= 0 ? 1.0 : -1.0) * c.Rhs;
                    if (!BendValueMath.IsFinite(val)) return false;
                    samplesA.Add(val);
                    if (c.SourceBendRow >= 0) sourcesA.Add(c.SourceBendRow);
                    if (c.Kind == ConstraintSourceKind.PropTrans) propTransA = true;
                }
                else if (Math.Abs(dotB) >= ParallelDotMin && Math.Abs(dotA) <= PerpendicularDotMax)
                {
                    double val = (dotB >= 0 ? 1.0 : -1.0) * c.Rhs;
                    if (!BendValueMath.IsFinite(val)) return false;
                    samplesB.Add(val);
                    if (c.SourceBendRow >= 0) sourcesB.Add(c.SourceBendRow);
                    if (c.Kind == ConstraintSourceKind.PropTrans) propTransB = true;
                }
                else
                {
                    // Oblique constraint couples the two axes; fail closed.
                    return false;
                }
            }

            foreach (RigidCircleAnchor c in reg.Input.CircleAnchors)
            {
                if (!c.IsOneToOne) continue;
                double[] delta = FlatGeometry.Subtract(c.FlatCenter, FlatGeometry.MulMat3(reg.Rotation, c.FoldedCenter));
                double valA = FlatGeometry.Dot(ua3D, delta);
                double valB = FlatGeometry.Dot(ub3D, delta);
                if (!BendValueMath.IsFinite(valA) || !BendValueMath.IsFinite(valB)) return false;
                samplesA.Add(valA);
                samplesB.Add(valB);
            }

            AxisChannel chA = BuildAxisChannel(ua1, ua2, ua3D, samplesA, sourcesA, propTransA, "AxisA");
            AxisChannel chB = BuildAxisChannel(ub1, ub2, ub3D, samplesB, sourcesB, propTransB, "AxisB");

            if (!chA.Conflicted && !chB.Conflicted) return false;
            if (chA.Conflicted && chB.Conflicted) return false;

            reg.AxisDecoupled = true;
            reg.AxisA = chA;
            reg.AxisB = chB;
            reg.Rank = (chA.HasValue ? 1 : 0) + (chB.HasValue ? 1 : 0);
            SyncConflictedBendRowsFromAxes(reg);

            Debug.WriteLine("[CHECK KEGAKI RIGID] Decoupled orthogonal axes on face " + reg.Input.FaceKey
                + " (A=" + DescribeChannel(chA) + ", B=" + DescribeChannel(chB) + ") despite config-diff modifier: " + full2DError);
            return true;
        }

        private static AxisChannel BuildAxisChannel(double u1, double u2, double[] dir3D,
            List<double> samples, HashSet<int> sourceRows, bool hasPropTrans, string name)
        {
            var ch = new AxisChannel { U1 = u1, U2 = u2, Dir3D = dir3D };
            if (sourceRows != null)
                foreach (int r in sourceRows) ch.SourceBendRows.Add(r);
            if (samples == null || samples.Count == 0)
                return ch;

            double minV = samples[0], maxV = samples[0];
            for (int i = 1; i < samples.Count; i++)
            {
                if (samples[i] < minV) minV = samples[i];
                if (samples[i] > maxV) maxV = samples[i];
            }
            double spread = maxV - minV;
            ch.SampleCount = samples.Count;
            if (spread > TranslationToleranceMeters)
            {
                ch.Conflicted = true;
                ch.HasValue = false;
                ch.ConflictReason = name + " spread=" + (spread * 1000.0).ToString("0.####") + " mm across " + samples.Count + " anchors.";
                return ch;
            }
            ch.HasValue = true;
            ch.Rhs = samples[0];
            ch.HasTrustedPropTrans = hasPropTrans;
            return ch;
        }

        private static string DescribeChannel(AxisChannel ch)
        {
            if (ch.Conflicted) return "Conflicted(" + ch.SampleCount + ")";
            if (ch.HasValue) return "Clean(" + ch.SampleCount + ")";
            return "Unresolved";
        }

        private static bool TryAddConstraintToDecoupledFace(FaceRegistration reg, LinearConstraint2D c)
        {
            if (reg == null || c == null || !reg.AxisDecoupled || reg.AxisA == null || reg.AxisB == null)
                return false;
            reg.Constraints.Add(c);
            double dotA = c.U1 * reg.AxisA.U1 + c.U2 * reg.AxisA.U2;
            double dotB = c.U1 * reg.AxisB.U1 + c.U2 * reg.AxisB.U2;
            AxisChannel target = null;
            double sign = 1.0;
            if (Math.Abs(dotA) >= ParallelDotMin && Math.Abs(dotB) <= PerpendicularDotMax)
            { target = reg.AxisA; sign = dotA >= 0 ? 1.0 : -1.0; }
            else if (Math.Abs(dotB) >= ParallelDotMin && Math.Abs(dotA) <= PerpendicularDotMax)
            { target = reg.AxisB; sign = dotB >= 0 ? 1.0 : -1.0; }
            else
            {
                if (c.Kind == ConstraintSourceKind.PropTrans)
                    MarkInconsistent(reg, "Rang buoc xien tren mat da tach truc (" + c.Label + ").");
                return false;
            }

            double val = sign * c.Rhs;
            if (!BendValueMath.IsFinite(val)) return false;
            if (c.SourceBendRow >= 0) target.SourceBendRows.Add(c.SourceBendRow);
            if (target.Conflicted) return false;

            if (!target.HasValue)
            {
                target.HasValue = true;
                target.Rhs = val;
                target.SampleCount = 1;
                if (c.Kind == ConstraintSourceKind.PropTrans) target.HasTrustedPropTrans = true;
                reg.Rank = (reg.AxisA.HasValue ? 1 : 0) + (reg.AxisB.HasValue ? 1 : 0);
                return true;
            }

            if (Math.Abs(target.Rhs - val) > TranslationToleranceMeters)
            {
                target.Conflicted = true;
                target.HasValue = false;
                target.ConflictReason = "Sai lech doc truc khi doi chieu (" + c.Label + ", lech="
                    + (Math.Abs(target.Rhs - val) * 1000.0).ToString("0.####") + " mm).";
                SyncConflictedBendRowsFromAxes(reg);
                if (reg.AxisA.Conflicted && reg.AxisB.Conflicted)
                    MarkInconsistent(reg, "Ca hai truc truc giao tren mat deu xung dot (" + c.Label + ").");
                reg.Rank = (reg.AxisA.HasValue ? 1 : 0) + (reg.AxisB.HasValue ? 1 : 0);
                return false;
            }

            target.SampleCount++;
            if (c.Kind == ConstraintSourceKind.PropTrans) target.HasTrustedPropTrans = true;
            return false;
        }

        private static void SyncConflictedBendRowsFromAxes(FaceRegistration reg)
        {
            if (reg == null || !reg.AxisDecoupled || !reg.HasRotation) return;
            foreach (RigidBendTangent tan in reg.Input.Tangents)
            {
                double[] dFlat = FlatGeometry.Normalize(FlatGeometry.MulMat3(reg.Rotation, tan.BendDirection));
                if (dFlat == null) continue;
                if (reg.AxisA != null && reg.AxisA.Conflicted
                    && Math.Abs(FlatGeometry.Dot(dFlat, reg.AxisA.Dir3D)) >= ParallelDotMin)
                    reg.ConflictedBendRows.Add(tan.BendRow);
                if (reg.AxisB != null && reg.AxisB.Conflicted
                    && Math.Abs(FlatGeometry.Dot(dFlat, reg.AxisB.Dir3D)) >= ParallelDotMin)
                    reg.ConflictedBendRows.Add(tan.BendRow);
            }
        }

        private static bool TrySolveConstraints(List<LinearConstraint2D> constraints,
            out int rank, out double t1, out double t2, out double r1u1, out double r1u2, out double r1rhs, out string error)
        {
            rank = 0; t1 = 0; t2 = 0; r1u1 = 0; r1u2 = 0; r1rhs = 0; error = null;
            if (constraints == null || constraints.Count == 0) return true;

            // Find the best-conditioned pair of constraints (largest |det|).
            int bestI = -1, bestJ = -1;
            double bestAbsDet = 0;
            for (int i = 0; i < constraints.Count; i++)
            {
                LinearConstraint2D a = constraints[i];
                for (int j = i + 1; j < constraints.Count; j++)
                {
                    LinearConstraint2D b = constraints[j];
                    double absDet = Math.Abs(a.U1 * b.U2 - a.U2 * b.U1);
                    if (absDet > bestAbsDet) { bestAbsDet = absDet; bestI = i; bestJ = j; }
                }
            }

            if (bestAbsDet >= PivotDetMin)
            {
                LinearConstraint2D a = constraints[bestI];
                LinearConstraint2D b = constraints[bestJ];
                double det = a.U1 * b.U2 - a.U2 * b.U1;
                double sol1 = (a.Rhs * b.U2 - b.Rhs * a.U2) / det;
                double sol2 = (a.U1 * b.Rhs - b.U1 * a.Rhs) / det;
                if (!BendValueMath.IsFinite(sol1) || !BendValueMath.IsFinite(sol2))
                { error = "Nghiem tinh tien mat phang khong huu han."; return false; }

                foreach (LinearConstraint2D c in constraints)
                {
                    double residual = Math.Abs(c.U1 * sol1 + c.U2 * sol2 - c.Rhs);
                    if (residual > TranslationToleranceMeters)
                    {
                        error = "Sai lech tinh tien mat phang vuot 0.001 mm (" + c.Label + ", lech="
                            + (residual * 1000.0).ToString("0.####") + " mm).";
                        return false;
                    }
                }
                rank = 2;
                t1 = sol1;
                t2 = sol2;
                return true;
            }

            // Rank 1: all constraints must be parallel (otherwise reject near-singular inconsistent angles).
            LinearConstraint2D first = constraints[0];
            foreach (LinearConstraint2D c in constraints)
            {
                double dot = first.U1 * c.U1 + first.U2 * c.U2;
                if (Math.Abs(dot) < ParallelDotMin)
                {
                    error = "Cac rang buoc tinh tien gan song song khong du dieu kien giai (" + c.Label + ").";
                    return false;
                }
                double sign = dot >= 0 ? 1.0 : -1.0;
                double diff = Math.Abs(first.Rhs - sign * c.Rhs);
                if (diff > TranslationToleranceMeters)
                {
                    error = "Hai canh song song tren cung mat phang lech > 0.001 mm (" + c.Label + ", lech="
                        + (diff * 1000.0).ToString("0.####") + " mm).";
                    return false;
                }
            }
            rank = 1;
            r1u1 = first.U1;
            r1u2 = first.U2;
            r1rhs = first.Rhs;
            return true;
        }

        private static bool TryProjectTranslation(FaceRegistration reg, double[] unitDir3D, out double tDotDir)
        {
            tDotDir = 0;
            if (reg.Inconsistent || !reg.HasRotation || reg.Rank == 0 || unitDir3D == null) return false;
            double d1 = FlatGeometry.Dot(unitDir3D, reg.BasisE1);
            double d2 = FlatGeometry.Dot(unitDir3D, reg.BasisE2);
            double dLen = Math.Sqrt(d1 * d1 + d2 * d2);
            if (dLen < 1.0 - 1e-4) return false;
            if (reg.AxisDecoupled)
            {
                d1 /= dLen; d2 /= dLen;
                foreach (AxisChannel ch in new[] { reg.AxisA, reg.AxisB })
                {
                    if (ch == null || ch.Conflicted || !ch.HasValue) continue;
                    double alignCh = ch.U1 * d1 + ch.U2 * d2;
                    if (Math.Abs(alignCh) >= ParallelDotMin)
                    {
                        tDotDir = (alignCh >= 0 ? 1.0 : -1.0) * ch.Rhs;
                        return BendValueMath.IsFinite(tDotDir);
                    }
                }
                return false;
            }
            if (reg.Rank == 2)
            {
                tDotDir = reg.T1 * d1 + reg.T2 * d2;
                return BendValueMath.IsFinite(tDotDir);
            }
            double align = (reg.Rank1U1 * d1 + reg.Rank1U2 * d2) / dLen;
            if (Math.Abs(align) < ParallelDotMin) return false;
            tDotDir = (align >= 0 ? 1.0 : -1.0) * reg.Rank1Rhs;
            return BendValueMath.IsFinite(tDotDir);
        }

        private static void BuildPlaneBasis(double[] normal, out double[] e1, out double[] e2)
        {
            double[] seed = Math.Abs(normal[0]) < 0.9 ? new[] { 1.0, 0.0, 0.0 } : new[] { 0.0, 1.0, 0.0 };
            e1 = FlatGeometry.Normalize(FlatGeometry.Cross(normal, seed));
            e2 = FlatGeometry.Normalize(FlatGeometry.Cross(normal, e1));
        }

        private static double MaxMatrixDiff(double[] a, double[] b)
        {
            double max = 0;
            for (int i = 0; i < 9; i++) max = Math.Max(max, Math.Abs(a[i] - b[i]));
            return max;
        }

        private static void MarkInconsistent(FaceRegistration reg, string reason)
        {
            if (reg.Inconsistent) return;
            reg.Inconsistent = true;
            reg.InconsistentReason = reason;
            reg.Rank = 0;
        }
    }

    // Measure the geometry already saved in the folded and flat configurations.
    internal static class KegakiFlatPatternReader
    {
        private sealed class SavedLine
        {
            public double[] A, B, Normal;
        }

        private sealed class SavedBend
        {
            public int Row;
            public readonly List<SavedLine> Centers = new List<SavedLine>();
            public double Angle, Radius;
        }

        private sealed class ExtractedEdgeInfo
        {
            public Edge Edge;
            public string EdgeKey;
            public bool IsLine;
            public bool IsCircle;
            public double[] Start, End;
            public double[] Center;
            public double Radius;
            public bool IsFullCircle;
            public bool IsBendTangent;
            public bool TouchesBend;
            public bool Ambiguous;
        }

        private sealed class SavedFlange
        {
            public string FaceKey;
            public Face2 Face;
            public double[] OutwardNormal;
            public RigidFaceInput Input;
            public readonly Dictionary<string, ExtractedEdgeInfo> EdgesByKey = new Dictionary<string, ExtractedEdgeInfo>();
            public readonly List<double[]> BendVertices = new List<double[]>();
        }

        private sealed class CylinderTangentEntry
        {
            public SavedFlange Flange;
            public RigidBendTangent Tangent;
            public double[] RadialHat;
            public readonly List<string> EdgeKeys = new List<string>();
        }

        // Unified read-only working-copy guard applied identically to both folded and flat models.
        // Never allows dirty/needs-rebuild configurations or unsaved user documents;
        // on disposable read-only working copies, proves zero geometry/body mutation via
        // active configuration name, update stamp, and body stamps.
        private sealed class SavedModelGuard
        {
            private readonly ISldWorks app;
            private readonly ModelDoc2 model;
            private readonly Configuration configuration;
            private readonly string configurationName;
            private readonly bool readOnlyWorkingCopy;
            private readonly bool initialSaveFlag;
            private int updateStamp;
            private readonly Dictionary<Body2, int> bodyStamps;

            private SavedModelGuard(ISldWorks app, ModelDoc2 model, Configuration configuration, string configurationName,
                bool readOnlyWorkingCopy, bool initialSaveFlag, int updateStamp, Dictionary<Body2, int> bodyStamps)
            {
                this.app = app;
                this.model = model;
                this.configuration = configuration;
                this.configurationName = configurationName;
                this.readOnlyWorkingCopy = readOnlyWorkingCopy;
                this.initialSaveFlag = initialSaveFlag;
                this.updateStamp = updateStamp;
                this.bodyStamps = bodyStamps;
            }

            public bool HadSaveFlag { get { return initialSaveFlag || model.GetSaveFlag(); } }

            public static SavedModelGuard Capture(ISldWorks app, ModelDoc2 model)
            {
                if (model == null)
                    throw new InvalidOperationException("Thiếu model để đọc hình học đã lưu.");
                Configuration config = model.ConfigurationManager == null
                    ? null : model.ConfigurationManager.ActiveConfiguration;
                bool readOnlyWorkingCopy = IsProtectedReadOnlyCopy(model);
                EnsureReady(model, config, readOnlyWorkingCopy);
                var bodyStamps = ReadSavedBodyStamps(model);
                if (bodyStamps.Count == 0)
                    throw new InvalidOperationException("Không tìm thấy thân solid đã lưu trong cấu hình đang kiểm tra.");
                return new SavedModelGuard(app, model, config, config.Name ?? "", readOnlyWorkingCopy,
                    model.GetSaveFlag(), model.GetUpdateStamp(), bodyStamps);
            }

            public bool HasUpdateStampChanged()
            {
                return model.GetUpdateStamp() != updateStamp;
            }

            public void AcceptStabilizedSketchRead()
            {
                EnsureReady(model, configuration, readOnlyWorkingCopy);
                if (app != null && !SameSavedBodyStamps(app, bodyStamps, ReadSavedBodyStamps(model)))
                    throw new InvalidOperationException("Đường uốn hoặc thân tấm trải thay đổi khi đọc. Chưa xác nhận được hệ số.");
                updateStamp = model.GetUpdateStamp();
            }

            public void VerifyUnchanged()
            {
                EnsureReady(model, configuration, readOnlyWorkingCopy);
                Configuration active = model.ConfigurationManager == null
                    ? null : model.ConfigurationManager.ActiveConfiguration;
                if (active == null || !string.Equals(active.Name ?? "", configurationName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Cấu hình đã lưu thay đổi trong lúc đọc. Chưa xác nhận được hệ số.");
                if (!readOnlyWorkingCopy && model.GetSaveFlag() != initialSaveFlag)
                    throw new InvalidOperationException("SolidWorks báo cấu hình đang mở có thay đổi cần lưu. Chưa xác nhận được hệ số.");
                if (model.GetUpdateStamp() != updateStamp)
                    throw new InvalidOperationException("Hình học đã lưu thay đổi trong lúc đọc. Chưa xác nhận được hệ số.");
                if (app != null && !SameSavedBodyStamps(app, bodyStamps, ReadSavedBodyStamps(model)))
                    throw new InvalidOperationException("Thân hình học đã lưu thay đổi trong lúc đọc. Chưa xác nhận được hệ số.");
            }
        }

        // Open an already saved flat configuration in a second protected copy.
        // Neither document is switched, rebuilt, unsuppressed, edited or saved.
        public static Dictionary<int, FlatBendMeasurement> MeasureSaved(ISldWorks app, ModelDoc2 folded,
            List<Feature> all, List<Feature> features, List<KegakiBendResult> rows)
        {
            var result = new Dictionary<int, FlatBendMeasurement>();
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].HasBendGeometry && !rows[i].IsLargeRadiusBend
                    && !KegakiChecker.IsAlpolicMaterial(rows[i].MaterialName)) result.Add(i, new FlatBendMeasurement());
            if (result.Count == 0) return result;
            try
            {
                SavedModelGuard primaryGuard = SavedModelGuard.Capture(app, folded);
                string source = CheckPartWorkingCopy.GetSourcePath(folded);
                if (app == null || string.IsNullOrWhiteSpace(source))
                    throw new InvalidOperationException("Chưa mở được bản sao an toàn để đọc tấm trải đã lưu.");
                if (HasActiveFlat(all))
                {
                    Configuration parent = folded.ConfigurationManager.ActiveConfiguration.GetParent() as Configuration;
                    if (parent == null) return Measure(folded, all, features, rows);
                    using (CheckPartWorkingCopy foldedCopy = CheckPartWorkingCopy.OpenSavedConfiguration(folded, parent.Name))
                    {
                        ModelDoc2 foldedModel = foldedCopy.Model;
                        SavedModelGuard foldedGuard = SavedModelGuard.Capture(app, foldedModel);
                        var foldedAll = CollectSavedFeatures(foldedModel);
                        if (HasActiveFlat(foldedAll))
                            throw new InvalidOperationException("Chưa tìm được hình gập đã lưu tương ứng với tấm trải đang kiểm tra.");
                        var byId = new Dictionary<int, Feature>();
                        foreach (Feature f in foldedAll) byId[f.GetID()] = f;
                        var paired = new List<Feature>();
                        foreach (Feature f in features)
                        {
                            Feature match;
                            if (!byId.TryGetValue(f.GetID(), out match))
                                throw new InvalidOperationException("Chưa ghép được cạnh uốn giữa hình gập và tấm trải đã lưu.");
                            paired.Add(match);
                        }
                        var physical = CaptureStabilizedSavedBends(folded, primaryGuard, all, paired, rows, result);
                        MeasureSavedPair(foldedModel, foldedAll, folded, all, physical, paired, rows, result,
                            primaryGuard.HadSaveFlag || foldedGuard.HadSaveFlag);
                        foldedGuard.VerifyUnchanged();
                        primaryGuard.VerifyUnchanged();
                        foldedCopy.ValidateSource();
                    }
                    return result;
                }
                string configName = FindSavedFlatConfiguration(folded);
                if (configName == null)
                {
                    MarkUnavailable(result, "Chi tiết chưa có cấu hình trải đã lưu tương ứng. Hãy mở tấm trải, rebuild và lưu bằng tay rồi kiểm tra lại.");
                    return result;
                }
                using (CheckPartWorkingCopy flatCopy = CheckPartWorkingCopy.OpenSavedConfiguration(folded, configName))
                {
                    ModelDoc2 flat = flatCopy.Model;
                    SavedModelGuard flatGuard = SavedModelGuard.Capture(app, flat);
                    var flatFeatures = CollectSavedFeatures(flat);
                    if (!HasActiveFlat(flatFeatures))
                        throw new InvalidOperationException("Cấu hình trải đã lưu chưa có hình học trải. Hãy cập nhật và lưu tấm trải bằng tay rồi kiểm tra lại.");
                    var physical = CaptureStabilizedSavedBends(flat, flatGuard, flatFeatures, features, rows, result);
                    MeasureSavedPair(folded, all, flat, flatFeatures, physical, features, rows, result,
                        primaryGuard.HadSaveFlag || flatGuard.HadSaveFlag);
                    flatGuard.VerifyUnchanged();
                    primaryGuard.VerifyUnchanged();
                    flatCopy.ValidateSource();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK KEGAKI SAVED FLAT] " + ex);
                foreach (FlatBendMeasurement measurement in result.Values)
                {
                    measurement.AllowanceMm = null; measurement.Samples = 0;
                    measurement.GeometryUnavailable = false; measurement.Error = ex is InvalidOperationException ? ex.Message
                        : "Chưa đọc được hình học tấm trải đã lưu để xác định hệ số của cạnh uốn.";
                }
            }
            foreach (FlatBendMeasurement measurement in result.Values)
                if (!measurement.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(measurement.Error))
                { measurement.Error = "Chưa nối được cạnh uốn với đủ số đo trên tấm trải đã lưu. Chưa xác định được hệ số của cạnh này."; measurement.GeometryUnavailable = true; }
            return result;
        }

        private static List<SavedBend> CaptureStabilizedSavedBends(ModelDoc2 flatModel, SavedModelGuard flatGuard,
            List<Feature> flatFeatures, List<Feature> foldedFeatures, List<KegakiBendResult> rows,
            Dictionary<int, FlatBendMeasurement> wanted)
        {
            var physical = CaptureSavedBends(flatFeatures, foldedFeatures, rows, wanted);
            if (flatGuard.HasUpdateStampChanged())
            {
                // Reading bend sketches can move the document stamp on load.
                // Require the exact same bend centerlines and body stamps on a second read.
                var repeated = CaptureSavedBends(CollectSavedFeatures(flatModel), foldedFeatures, rows, wanted);
                if (!SameSavedBendCenters(physical, repeated))
                    throw new InvalidOperationException("Đường uốn hoặc thân tấm trải thay đổi khi đọc. Chưa xác nhận được hệ số.");
                flatGuard.AcceptStabilizedSketchRead();
                Debug.WriteLine("[CHECK KEGAKI SAVED FLAT] Bend sketches reread with identical centers and body stamps.");
                physical = repeated;
            }
            return physical;
        }

        private static void MeasureSavedPair(ModelDoc2 folded, List<Feature> foldedAllFeatures,
            ModelDoc2 flat, List<Feature> flatAllFeatures, List<SavedBend> physical,
            List<Feature> foldedFeatures, List<KegakiBendResult> rows, Dictionary<int, FlatBendMeasurement> result,
            bool loadedWithSaveFlag = false)
        {
            if (physical.Count == 0)
            {
                ApplyParentMeasurements(foldedFeatures, rows, result);
                return;
            }

            // Build flat bend inputs and verify all flat bend lines share the same sheet normal.
            var bendInputs = new List<RigidBendInput>();
            double[] sheetNormal = null;
            foreach (SavedBend b in physical)
            {
                SavedLine c0 = b.Centers[0];
                double[] cAxis = FlatGeometry.Normalize(FlatGeometry.Subtract(c0.B, c0.A));
                double[] cNormal = FlatGeometry.Normalize(c0.Normal);
                if (cAxis == null || cNormal == null) continue;
                if (sheetNormal == null) sheetNormal = cNormal;
                else if (!FlatGeometry.Parallel(sheetNormal, cNormal))
                    throw new InvalidOperationException("Các đường uốn trên tấm trải không cùng mặt phẳng trải. Chưa xác nhận được hệ số.");
                bendInputs.Add(new RigidBendInput
                {
                    Row = b.Row,
                    AngleDeg = b.Angle,
                    RadiusMm = b.Radius,
                    FlatCenterPoint = c0.A,
                    FlatCenterAxis = cAxis,
                    FlatSheetNormal = cNormal
                });
            }

            if (bendInputs.Count == 0 || sheetNormal == null)
            {
                ApplyParentMeasurements(foldedFeatures, rows, result);
                return;
            }

            HashSet<string> flatModifiedFaceKeys, foldedModifiedFaceKeys;
            bool hasInPlaceConfigDiffModifier;
            CollectConfigDiffModifiedFaces(folded, foldedAllFeatures, flat, flatAllFeatures,
                out flatModifiedFaceKeys, out foldedModifiedFaceKeys, out hasInPlaceConfigDiffModifier);

            HashSet<string> bendCylinderKeys;
            List<RigidCylinderLink> cylinderLinks;
            var flanges = CaptureSavedFlanges(folded, physical, foldedFeatures, rows, out bendCylinderKeys, out cylinderLinks);
            var edgeToFlanges = BuildFoldedFlangeEdgeIndex(folded, flanges, bendCylinderKeys);
            MapSavedFlatFeatures(flat, folded, sheetNormal, edgeToFlanges, flatModifiedFaceKeys, foldedModifiedFaceKeys);

            var faceInputs = new List<RigidFaceInput>(flanges.Count);
            foreach (SavedFlange flange in flanges.Values) faceInputs.Add(flange.Input);

            string source = loadedWithSaveFlag
                ? "Đo hình gập và tấm trải SolidWorks vừa nạp trên bản sao"
                : "Đo từ hình gập và tấm trải đã lưu; không rebuild";
            RigidFaceBendSolver.Solve(bendInputs, faceInputs, cylinderLinks, result, source, hasInPlaceConfigDiffModifier);

            ApplyParentMeasurements(foldedFeatures, rows, result);
            foreach (FlatBendMeasurement measurement in result.Values)
                if (!measurement.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(measurement.Error))
                { measurement.Error = "Chưa nối được cạnh uốn với đủ số đo trên tấm trải đã lưu. Chưa xác định được hệ số của cạnh này."; measurement.GeometryUnavailable = true; }
        }

        // Identify faces created or modified by configuration-differential features
        // (active in only one of folded/flat, such as MoveFace / CornerTrim / flat-only Cut-Extrude).
        // Edges bounded by such faces are non-rigid flat-pattern edits, not pure folded->flat unfoldings.
        private static void CollectConfigDiffModifiedFaces(ModelDoc2 folded, List<Feature> foldedAll,
            ModelDoc2 flat, List<Feature> flatAll,
            out HashSet<string> flatModifiedFaceKeys, out HashSet<string> foldedModifiedFaceKeys,
            out bool hasInPlaceConfigDiffModifier)
        {
            flatModifiedFaceKeys = new HashSet<string>();
            foldedModifiedFaceKeys = new HashSet<string>();
            hasInPlaceConfigDiffModifier = false;
            if (foldedAll == null || flatAll == null) return;

            var activeFoldedIds = new HashSet<int>();
            foreach (Feature f in foldedAll)
            {
                bool suppressed;
                if (TryIsFeatureSuppressed(f, out suppressed) && !suppressed)
                    activeFoldedIds.Add(f.GetID());
            }

            var activeFlatIds = new HashSet<int>();
            foreach (Feature f in flatAll)
            {
                bool suppressed;
                if (TryIsFeatureSuppressed(f, out suppressed) && !suppressed)
                    activeFlatIds.Add(f.GetID());
            }

            foreach (Feature f in flatAll)
            {
                int id = f.GetID();
                if (!activeFlatIds.Contains(id) || activeFoldedIds.Contains(id)) continue;
                string type = f.GetTypeName2() ?? "";
                if (IsExpectedFlatSystemFeature(type)) continue;

                int added = AddFeatureFaceKeys(flat, f, flatModifiedFaceKeys);
                if (added == 0 || IsInPlaceModifierFeatureType(type))
                    hasInPlaceConfigDiffModifier = true;
                Debug.WriteLine("[CHECK KEGAKI RIGID] Flat-only modifier feature: " + f.Name + " [" + type + "], faces=" + added);
            }

            foreach (Feature f in foldedAll)
            {
                int id = f.GetID();
                if (!activeFoldedIds.Contains(id) || activeFlatIds.Contains(id)) continue;
                string type = f.GetTypeName2() ?? "";
                if (IsExpectedFlatSystemFeature(type)) continue;

                int added = AddFeatureFaceKeys(folded, f, foldedModifiedFaceKeys);
                if (added == 0 || IsInPlaceModifierFeatureType(type))
                    hasInPlaceConfigDiffModifier = true;
                Debug.WriteLine("[CHECK KEGAKI RIGID] Folded-only modifier feature: " + f.Name + " [" + type + "], faces=" + added);
            }
        }

        private static bool IsInPlaceModifierFeatureType(string type)
        {
            return string.Equals(type, "MoveFace", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "DeleteFace", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "ReplaceFace", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryIsFeatureSuppressed(Feature f, out bool suppressed)
        {
            suppressed = false;
            if (f == null) return false;
            try
            {
                Array flags = f.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null) as Array;
                if (flags == null || flags.Length != 1) return false;
                suppressed = Convert.ToBoolean(flags.GetValue(flags.GetLowerBound(0)));
                return true;
            }
            catch { return false; }
        }

        private static bool IsExpectedFlatSystemFeature(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName)) return true;
            if (typeName.EndsWith("Folder", StringComparison.OrdinalIgnoreCase)) return true;
            switch (typeName)
            {
                case "FlatPattern":
                case "UiBend":
                case "FlatBend":
                case "FlattenBends":
                case "ProcessBends":
                case "OneBend":
                case "ProfileFeature":
                case "3DProfileFeature":
                case "RefPlane":
                case "RefAxis":
                case "RefPoint":
                case "OriginProfileFeature":
                case "CoordSys":
                case "DetailCabinet":
                case "BendLines":
                case "BoundingBox":
                case "SketchPicture":
                case "Attribute":
                case "CosmeticThread":
                    return true;
                default:
                    return false;
            }
        }

        private static int AddFeatureFaceKeys(ModelDoc2 model, Feature feature, HashSet<string> target)
        {
            int count = 0;
            try
            {
                Array faces = feature.GetFaces() as Array;
                if (faces == null) return 0;
                foreach (object item in faces)
                {
                    Face2 face = item as Face2;
                    if (face == null) continue;
                    string key = SavedId(model, face);
                    if (key != null && target.Add(key)) count++;
                }
            }
            catch { }
            return count;
        }

        private static bool EdgeOtherFaceInSet(ModelDoc2 model, Edge edge, string currentFaceKey, HashSet<string> faceKeys)
        {
            if (edge == null || faceKeys == null || faceKeys.Count == 0) return false;
            Array adj = edge.GetTwoAdjacentFaces2() as Array;
            if (adj == null) return false;
            foreach (object item in adj)
            {
                Face2 f = item as Face2;
                if (f == null) continue;
                string key = SavedId(model, f);
                if (key == null || string.Equals(key, currentFaceKey, StringComparison.Ordinal)) continue;
                if (faceKeys.Contains(key)) return true;
            }
            return false;
        }

        private static bool IsProtectedReadOnlyCopy(ModelDoc2 model)
        {
            return model != null && model.IsOpenedReadOnly()
                && !string.IsNullOrWhiteSpace(CheckPartWorkingCopy.GetSourcePath(model));
        }

        private static Dictionary<Body2, int> ReadSavedBodyStamps(ModelDoc2 model)
        {
            var stamps = new Dictionary<Body2, int>();
            Array bodies = ((PartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody, false) as Array;
            if (bodies != null)
                foreach (Body2 body in bodies)
                    stamps.Add(body, ((IBody2)body).GetUpdateStamp());
            return stamps;
        }

        private static bool SameSavedBodyStamps(ISldWorks app, Dictionary<Body2, int> before, Dictionary<Body2, int> after)
        {
            if (before.Count == 0 || before.Count != after.Count) return false;
            var matched = new HashSet<Body2>();
            foreach (var body in before)
            {
                bool found = false;
                foreach (var candidate in after)
                {
                    if (body.Value != candidate.Value || matched.Contains(candidate.Key)
                        || app.IsSame(body.Key, candidate.Key) != (int)swObjectEquality.swObjectSame) continue;
                    matched.Add(candidate.Key);
                    found = true;
                    break;
                }
                if (!found) return false;
            }
            return true;
        }

        private static bool SameSavedBendCenters(List<SavedBend> before, List<SavedBend> after)
        {
            const double tolerance = 1e-9;
            if (before.Count == 0 || before.Count != after.Count) return false;
            for (int i = 0; i < before.Count; i++)
            {
                var first = before[i];
                var second = after[i];
                if (first.Row != second.Row || first.Centers.Count != second.Centers.Count) return false;
                for (int j = 0; j < first.Centers.Count; j++)
                {
                    SavedLine a = first.Centers[j], b = second.Centers[j];
                    if (FlatGeometry.Distance(a.A, b.A) > tolerance || FlatGeometry.Distance(a.B, b.B) > tolerance
                        || FlatGeometry.Distance(a.Normal, b.Normal) > tolerance) return false;
                }
            }
            return true;
        }

        private static List<Feature> CollectSavedFeatures(ModelDoc2 model)
        {
            var result = new List<Feature>(); var seen = new HashSet<int>();
            for (Feature f = model.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
                AddSavedFeature(f, result, seen);
            return result;
        }

        private static void AddSavedFeature(Feature f, List<Feature> result, HashSet<int> seen)
        {
            if (!seen.Add(f.GetID())) return;
            result.Add(f);
            for (Feature child = f.GetFirstSubFeature() as Feature; child != null; child = child.GetNextSubFeature() as Feature)
                AddSavedFeature(child, result, seen);
        }

        private static bool HasActiveFlat(List<Feature> features)
        {
            foreach (Feature f in features)
            {
                if (f.GetTypeName2() != "FlatPattern") continue;
                Array suppressed = f.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null) as Array;
                if (suppressed == null || suppressed.Length != 1) throw new InvalidOperationException("Chưa xác định được trạng thái tấm trải đã lưu.");
                if (!Convert.ToBoolean(suppressed.GetValue(suppressed.GetLowerBound(0)))) return true;
            }
            return false;
        }

        private static string FindSavedFlatConfiguration(ModelDoc2 model)
        {
            Configuration active = model.ConfigurationManager.ActiveConfiguration;
            Array names = model.GetConfigurationNames() as Array;
            var matches = new List<string>();
            if (names != null) foreach (string name in names)
            {
                Configuration c = model.GetConfigurationByName(name) as Configuration;
                Configuration parent = c == null ? null : c.GetParent() as Configuration;
                if (parent != null && parent.Name == active.Name
                    && name.IndexOf("SM-FLAT-PATTERN", StringComparison.OrdinalIgnoreCase) >= 0) matches.Add(name);
            }
            // Multiple saved flats may represent different bodies or states.
            return matches.Count == 1 ? matches[0] : null;
        }

        private static List<SavedBend> CaptureSavedBends(List<Feature> flatFeatures,
            List<Feature> foldedFeatures, List<KegakiBendResult> rows, Dictionary<int, FlatBendMeasurement> wanted)
        {
            var byId = new Dictionary<int, Feature>();
            foreach (Feature f in flatFeatures) byId[f.GetID()] = f;
            var bends = new List<SavedBend>();
            foreach (int i in wanted.Keys)
            {
                Feature f;
                if (!byId.TryGetValue(foldedFeatures[i].GetID(), out f)) continue;
                IOneBendFeatureData d = f.GetDefinition() as IOneBendFeatureData;
                Array segments = d == null ? null : d.FlatPatternSketchSegments2 as Array;
                if (segments == null || segments.Length == 0) continue;
                var bend = new SavedBend { Row = i, Angle = rows[i].AngleDeg, Radius = rows[i].RadiusMm };
                foreach (object item in segments)
                {
                    SavedLine center = ReadSavedBendCenter(item as SketchSegment);
                    if (center == null || (bend.Centers.Count != 0 && !SameSavedBendAxis(bend.Centers[0], center)))
                        break;
                    bend.Centers.Add(center);
                }
                if (bend.Centers.Count == segments.Length) bends.Add(bend);
            }
            return bends;
        }

        private static SavedLine ReadSavedBendCenter(SketchSegment segment)
        {
            SketchLine line = segment as SketchLine;
            if (line == null || !segment.IsBendLine()) return null;
            Sketch sketch = segment.GetSketch();
            MathTransform transform = sketch == null ? null : sketch.ModelToSketchTransform as MathTransform;
            MathTransform inverse = transform == null ? null : transform.IInverse();
            double[] matrix = inverse == null ? null : inverse.ArrayData as double[];
            SketchPoint a = line.GetStartPoint2() as SketchPoint, b = line.GetEndPoint2() as SketchPoint;
            if (matrix == null || matrix.Length < 13 || a == null || b == null) return null;
            double[] origin = FlatGeometry.Transform(new double[] { 0, 0, 0 }, matrix);
            double[] z = FlatGeometry.Transform(new double[] { 0, 0, 1 }, matrix);
            var center = new SavedLine { A = FlatGeometry.Transform(new[] { a.X, a.Y, a.Z }, matrix),
                B = FlatGeometry.Transform(new[] { b.X, b.Y, b.Z }, matrix), Normal = FlatGeometry.Subtract(z, origin) };
            return ValidPoint(center.A) && ValidPoint(center.B) && ValidPoint(center.Normal)
                && FlatGeometry.Distance(center.A, center.B) >= 1e-7 ? center : null;
        }

        private static bool SameSavedBendAxis(SavedLine first, SavedLine second)
        {
            double[] axis = FlatGeometry.Subtract(first.B, first.A);
            double lengthSquared = FlatGeometry.Dot(axis, axis);
            if (!FlatGeometry.Parallel(axis, FlatGeometry.Subtract(second.B, second.A))
                || !FlatGeometry.Parallel(first.Normal, second.Normal)) return false;
            foreach (double[] end in new[] { second.A, second.B })
            {
                double[] delta = FlatGeometry.Subtract(end, first.A);
                double along = FlatGeometry.Dot(delta, axis) / lengthSquared;
                double[] offAxis = { delta[0] - along * axis[0], delta[1] - along * axis[1], delta[2] - along * axis[2] };
                if (FlatGeometry.Dot(offAxis, offAxis) > 1e-12) return false;
            }
            return true;
        }

        private static Dictionary<string, SavedFlange> CaptureSavedFlanges(ModelDoc2 model,
            List<SavedBend> bends, List<Feature> features, List<KegakiBendResult> rows,
            out HashSet<string> bendCylinderKeys, out List<RigidCylinderLink> cylinderLinks)
        {
            var flanges = new Dictionary<string, SavedFlange>();
            bendCylinderKeys = new HashSet<string>();
            cylinderLinks = new List<RigidCylinderLink>();

            foreach (SavedBend bend in bends)
            {
                Array faces = features[bend.Row].GetFaces() as Array;
                if (faces == null) continue;
                foreach (Face2 cylFace in faces)
                {
                    Surface s = cylFace.GetSurface() as Surface;
                    if (s == null || !s.IsCylinder()) continue;
                    double[] data = s.CylinderParams as double[];
                    if (data == null || data.Length < 7) continue;
                    double cylRadiusMeters = Math.Abs(data[6]);
                    double radiusMm = cylRadiusMeters * 1000.0;
                    if (Math.Abs(radiusMm - bend.Radius) > .001
                        && Math.Abs(radiusMm - bend.Radius - rows[bend.Row].SheetThicknessMm) > .001) continue;
                    // Confirm the geometric cylinder's sweep rather than silently
                    // applying the definition's angle to unrelated cylindrical faces.
                    double[] uv = cylFace.GetUVBounds() as double[];
                    if (uv == null || uv.Length < 4) continue;
                    double thetaRad = Math.Abs(uv[1] - uv[0]);
                    if (Math.Abs(thetaRad * 180.0 / Math.PI - bend.Angle) > .01) continue;

                    string cylKey = SavedId(model, cylFace);
                    if (cylKey == null) continue;
                    bendCylinderKeys.Add(cylKey);

                    double[] cylOrigin = { data[0], data[1], data[2] };
                    double[] cylAxis = FlatGeometry.Normalize(new[] { data[3], data[4], data[5] });
                    if (cylAxis == null) continue;

                    double[] pMid = EvaluateSurfacePoint(s, 0.5 * (uv[0] + uv[1]), 0.5 * (uv[2] + uv[3]));
                    if (!ValidPoint(pMid)) continue;

                    double expectedSin = cylRadiusMeters * Math.Sin(0.5 * thetaRad);
                    double expectedCos = cylRadiusMeters * (1.0 - Math.Cos(0.5 * thetaRad));
                    double sinTol = Math.Max(1e-6, Math.Min(1e-5, 0.1 * expectedSin));
                    double cosTol = 1e-5;

                    Array edges = cylFace.GetEdges() as Array;
                    if (edges == null) continue;

                    var entriesByFlange = new Dictionary<string, CylinderTangentEntry>();
                    foreach (Edge edge in edges)
                    {
                        SavedLine tangent = ReadSavedLine(edge);
                        if (tangent == null || !FlatGeometry.Parallel(FlatGeometry.Subtract(tangent.B, tangent.A), cylAxis)) continue;
                        string edgeKey = SavedId(model, edge);
                        Array adjacent = edge.GetTwoAdjacentFaces2() as Array;
                        if (adjacent == null) continue;

                        foreach (Face2 flangeFace in adjacent)
                        {
                            Surface planeSurface = flangeFace.GetSurface() as Surface;
                            if (planeSurface == null || !planeSurface.IsPlane()) continue;
                            double[] plane = planeSurface.PlaneParams as double[];
                            if (plane == null || Math.Abs(FlatGeometry.PlaneDistance(cylOrigin, plane) * 1000.0 - radiusMm) > .001) continue;

                            double[] outwardNormal = ReadFaceOutwardNormal(flangeFace, plane);
                            if (outwardNormal == null) continue;

                            // Compute radial vector from cylinder axis to tangent edge.
                            double[] relTan = FlatGeometry.Subtract(tangent.A, cylOrigin);
                            double[] radial = FlatGeometry.Subtract(relTan, FlatGeometry.Scale(cylAxis, FlatGeometry.Dot(relTan, cylAxis)));
                            double radialLen = FlatGeometry.Length(radial);
                            if (Math.Abs(radialLen - cylRadiusMeters) > 1e-5) continue;
                            double[] rHat = FlatGeometry.Scale(radial, 1.0 / radialLen);
                            if (!FlatGeometry.Parallel(rHat, outwardNormal)) continue;

                            // Exact 3D bend-entry direction from flange plane into cylinder midpoint.
                            double[] delta = FlatGeometry.Subtract(pMid, tangent.A);
                            double[] deltaPerp = FlatGeometry.Subtract(delta, FlatGeometry.Scale(cylAxis, FlatGeometry.Dot(delta, cylAxis)));
                            double deltaRad = FlatGeometry.Dot(deltaPerp, rHat);
                            double[] deltaDir = FlatGeometry.Subtract(deltaPerp, FlatGeometry.Scale(rHat, deltaRad));
                            double dirLen = FlatGeometry.Length(deltaDir);
                            if (dirLen < 1e-8
                                || Math.Abs(dirLen - expectedSin) > sinTol
                                || Math.Abs(deltaRad + expectedCos) > cosTol) continue;

                            double[] bendDir = FlatGeometry.Scale(deltaDir, 1.0 / dirLen);
                            if (!FlatGeometry.Perpendicular(bendDir, cylAxis)
                                || !FlatGeometry.Perpendicular(bendDir, outwardNormal)) continue;

                            string flangeKey = SavedId(model, flangeFace);
                            if (flangeKey == null) continue;
                            SavedFlange flange;
                            if (!flanges.TryGetValue(flangeKey, out flange))
                            {
                                flange = new SavedFlange
                                {
                                    FaceKey = flangeKey,
                                    Face = flangeFace,
                                    OutwardNormal = outwardNormal,
                                    Input = new RigidFaceInput { FaceKey = flangeKey, FoldedNormal = outwardNormal }
                                };
                                flanges.Add(flangeKey, flange);
                            }
                            flange.BendVertices.Add(tangent.A);
                            flange.BendVertices.Add(tangent.B);

                            CylinderTangentEntry existing;
                            if (!entriesByFlange.TryGetValue(flangeKey, out existing))
                            {
                                var rigidTan = new RigidBendTangent
                                {
                                    BendRow = bend.Row,
                                    CylinderKey = cylKey,
                                    TangentPoint = tangent.A,
                                    FoldedAxis = cylAxis,
                                    BendDirection = bendDir
                                };
                                existing = new CylinderTangentEntry
                                {
                                    Flange = flange,
                                    Tangent = rigidTan,
                                    RadialHat = rHat
                                };
                                if (edgeKey != null) existing.EdgeKeys.Add(edgeKey);
                                entriesByFlange.Add(flangeKey, existing);
                                flange.Input.Tangents.Add(rigidTan);
                            }
                            else
                            {
                                // Multiple collinear tangent segments on the same (cylinder, flange) pair
                                // (e.g., a notch cutting the bend edge) must share identical direction and line.
                                if (FlatGeometry.Dot(existing.Tangent.BendDirection, bendDir) < 1.0 - 1e-5
                                    || Math.Abs(FlatGeometry.Dot(FlatGeometry.Subtract(tangent.A, existing.Tangent.TangentPoint), bendDir)) > 1e-6)
                                {
                                    Debug.WriteLine("[CHECK KEGAKI RIGID] Conflicting split tangent edges on flange " + flangeKey);
                                }
                                if (edgeKey != null) existing.EdgeKeys.Add(edgeKey);
                            }
                        }
                    }

                    // Link every opposite-flange pair across this cylindrical bend face for rigid propagation.
                    var entries = new List<CylinderTangentEntry>(entriesByFlange.Values);
                    double expectedCosTheta = Math.Cos(thetaRad);
                    for (int i = 0; i < entries.Count; i++)
                    {
                        for (int j = i + 1; j < entries.Count; j++)
                        {
                            double rDot = FlatGeometry.Dot(entries[i].RadialHat, entries[j].RadialHat);
                            if (Math.Abs(rDot - expectedCosTheta) > 0.01) continue;
                            cylinderLinks.Add(new RigidCylinderLink
                            {
                                CylinderKey = cylKey,
                                BendRow = bend.Row,
                                FaceKeyA = entries[i].Flange.FaceKey,
                                TangentA = entries[i].Tangent,
                                FaceKeyB = entries[j].Flange.FaceKey,
                                TangentB = entries[j].Tangent
                            });
                        }
                    }
                }
            }
            return flanges;
        }

        private static Dictionary<string, List<SavedFlange>> BuildFoldedFlangeEdgeIndex(ModelDoc2 folded,
            Dictionary<string, SavedFlange> flanges, HashSet<string> bendCylinderKeys)
        {
            var edgeToFlanges = new Dictionary<string, List<SavedFlange>>();
            foreach (SavedFlange flange in flanges.Values)
            {
                var extracted = ExtractFaceEdges(folded, flange.Face, flange.OutwardNormal, bendCylinderKeys, flange.BendVertices);
                foreach (ExtractedEdgeInfo info in extracted)
                {
                    if (string.IsNullOrEmpty(info.EdgeKey)) continue;
                    ExtractedEdgeInfo prev;
                    if (flange.EdgesByKey.TryGetValue(info.EdgeKey, out prev))
                    {
                        prev.Ambiguous = true;
                        continue;
                    }
                    flange.EdgesByKey.Add(info.EdgeKey, info);

                    List<SavedFlange> owners;
                    if (!edgeToFlanges.TryGetValue(info.EdgeKey, out owners))
                        edgeToFlanges.Add(info.EdgeKey, owners = new List<SavedFlange>());
                    owners.Add(flange);
                }
            }
            return edgeToFlanges;
        }

        private static void MapSavedFlatFeatures(ModelDoc2 flat, ModelDoc2 folded, double[] sheetNormal,
            Dictionary<string, List<SavedFlange>> edgeToFlanges,
            HashSet<string> flatModifiedFaceKeys, HashSet<string> foldedModifiedFaceKeys)
        {
            if (edgeToFlanges.Count == 0) return;
            Array bodies = ((PartDoc)flat).GetBodies2((int)swBodyType_e.swSolidBody, false) as Array;
            if (bodies == null) return;

            foreach (Body2 body in bodies)
            {
                Array faces = body.GetFaces() as Array;
                if (faces == null) continue;
                foreach (Face2 flatFace in faces)
                {
                    Surface s = flatFace.GetSurface() as Surface;
                    if (s == null || !s.IsPlane()) continue;
                    double[] plane = s.PlaneParams as double[];
                    double[] flatNormal = ReadFaceOutwardNormal(flatFace, plane);
                    if (flatNormal == null || !FlatGeometry.Parallel(flatNormal, sheetNormal)) continue;
                    string flatFaceKey = SavedId(flat, flatFace);

                    var flatEdges = ExtractFaceEdges(flat, flatFace, flatNormal, null, null);
                    foreach (ExtractedEdgeInfo flatInfo in flatEdges)
                    {
                        if (flatInfo.Edge == null || (!flatInfo.IsLine && !flatInfo.IsCircle)) continue;
                        if (IsInternalCoplanarFlatEdge(flatInfo.Edge, sheetNormal)) continue;
                        if (EdgeOtherFaceInSet(flat, flatInfo.Edge, flatFaceKey, flatModifiedFaceKeys)) continue;
                        byte[] reference = flat.Extension.GetFlattenSheetMetalPersistReference(flatInfo.Edge) as byte[];
                        if (reference == null || reference.Length == 0) continue;

                        int error;
                        Array mapped = folded.Extension.GetSheetMetalObjectsByPersistReference(reference, out error) as Array;
                        if (error != 0 || mapped == null || mapped.Length == 0) continue;

                        bool isOneToOne = mapped.Length == 1;
                        foreach (object item in mapped)
                        {
                            Edge foldedEdge = item as Edge;
                            if (foldedEdge == null) continue;
                            string foldedEdgeKey = SavedId(folded, foldedEdge);
                            if (foldedEdgeKey == null) continue;

                            List<SavedFlange> owners;
                            if (!edgeToFlanges.TryGetValue(foldedEdgeKey, out owners) || owners.Count != 1) continue;
                            SavedFlange flange = owners[0];
                            if (EdgeOtherFaceInSet(folded, foldedEdge, flange.FaceKey, foldedModifiedFaceKeys)) continue;
                            ExtractedEdgeInfo foldedInfo;
                            if (!flange.EdgesByKey.TryGetValue(foldedEdgeKey, out foldedInfo)
                                || foldedInfo.Ambiguous || foldedInfo.IsBendTangent) continue;

                            if (flatInfo.IsLine && foldedInfo.IsLine)
                            {
                                double fLen = FlatGeometry.Distance(foldedInfo.Start, foldedInfo.End);
                                double qLen = FlatGeometry.Distance(flatInfo.Start, flatInfo.End);
                                if (fLen < 1e-6 || qLen < 1e-6) continue;
                                bool isIntact = isOneToOne && !foldedInfo.TouchesBend && Math.Abs(fLen - qLen) <= 1e-6;
                                flange.Input.LineAnchors.Add(new RigidLineAnchor
                                {
                                    EdgeKey = foldedEdgeKey,
                                    FoldedA = foldedInfo.Start,
                                    FoldedB = foldedInfo.End,
                                    FlatA = flatInfo.Start,
                                    FlatB = flatInfo.End,
                                    FlatNormal = flatNormal,
                                    IsOneToOne = isOneToOne,
                                    IsIntactRigid = isIntact
                                });
                            }
                            else if (isOneToOne && flatInfo.IsCircle && foldedInfo.IsCircle)
                            {
                                if (Math.Abs(flatInfo.Radius - foldedInfo.Radius) > 1e-6) continue;
                                if (!foldedInfo.IsFullCircle && foldedInfo.TouchesBend) continue;
                                flange.Input.CircleAnchors.Add(new RigidCircleAnchor
                                {
                                    EdgeKey = foldedEdgeKey,
                                    FoldedCenter = foldedInfo.Center,
                                    FlatCenter = flatInfo.Center,
                                    FlatNormal = flatNormal,
                                    RadiusMeters = foldedInfo.Radius,
                                    IsOneToOne = true
                                });
                            }
                        }
                    }
                }
            }
        }

        private sealed class LoopSegmentSample
        {
            public Edge Edge;
            public Curve Curve;
            public CurveParamData Params;
            public bool CoEdgeSense;
            public bool IsLine;
            public bool IsCircle;
            public double[] CircleCenter;
            public double CircleRadius;
            public bool IsBendTangent;
            public double[] Start, End;
            public List<double[]> SamplePoints;
        }

        private static List<ExtractedEdgeInfo> ExtractFaceEdges(ModelDoc2 model, Face2 face, double[] outwardNormal,
            HashSet<string> bendCylinderKeys, List<double[]> bendVertices)
        {
            var results = new List<ExtractedEdgeInfo>();
            Array loops = face.GetLoops() as Array;
            if (loops == null) return results;

            foreach (object loopObj in loops)
            {
                Loop2 loop = loopObj as Loop2;
                if (loop == null) continue;
                Array coedges = loop.GetCoEdges() as Array;
                if (coedges == null || coedges.Length == 0) continue;

                // Single-edge closed loop (typically a full circular hole).
                if (coedges.Length == 1)
                {
                    CoEdge ce = coedges.GetValue(coedges.GetLowerBound(0)) as CoEdge;
                    Edge edge = ce == null ? null : ce.GetEdge() as Edge;
                    double[] center;
                    double radius;
                    if (edge != null && TryReadPlanarCircle(edge, outwardNormal, out center, out radius))
                    {
                        string key = SavedId(model, edge);
                        if (key != null)
                        {
                            results.Add(new ExtractedEdgeInfo
                            {
                                Edge = edge,
                                EdgeKey = key,
                                IsCircle = true,
                                Center = center,
                                Radius = radius,
                                IsFullCircle = true,
                                IsBendTangent = EdgeTouchesBendFace(model, edge, bendCylinderKeys),
                                TouchesBend = false
                            });
                        }
                    }
                    continue;
                }

                // Multi-edge closed loop: collect metadata, then verify BOTH head-to-tail chaining
                // AND signed area against (outwardNormal, loop.IsOuter()) so coedge sense is mathematically proven.
                var segments = new List<LoopSegmentSample>(coedges.Length);
                bool metadataComplete = true;
                foreach (object ceObj in coedges)
                {
                    CoEdge ce = ceObj as CoEdge;
                    Edge edge = ce == null ? null : ce.GetEdge() as Edge;
                    Curve curve = edge == null ? null : edge.GetCurve() as Curve;
                    CurveParamData cp = edge == null ? null : edge.GetCurveParams3();
                    if (ce == null || edge == null || curve == null || cp == null)
                    { metadataComplete = false; break; }

                    bool isLine = curve.IsLine();
                    double[] circleCenter = null;
                    double circleRadius = 0;
                    bool isCircle = !isLine && TryReadPlanarCircle(edge, outwardNormal, out circleCenter, out circleRadius);
                    segments.Add(new LoopSegmentSample
                    {
                        Edge = edge,
                        Curve = curve,
                        Params = cp,
                        CoEdgeSense = ce.GetSense(),
                        IsLine = isLine,
                        IsCircle = isCircle,
                        CircleCenter = circleCenter,
                        CircleRadius = circleRadius,
                        IsBendTangent = EdgeTouchesBendFace(model, edge, bendCylinderKeys)
                    });
                }

                if (!metadataComplete || segments.Count < 2) continue;

                bool isOuter = loop.IsOuter();
                // Mode 0: standard SOLIDWORKS convention (uMin->uMax when CoEdgeSense==true).
                // Mode 1: fallback if CurveParamData.Sense flips parameter space relative to CoEdgeSense.
                // Mode 2: pure geometric vertex chaining + global signed-area orientation.
                bool oriented = TryOrientLoopBySense(segments, outwardNormal, isOuter, false)
                    || TryOrientLoopBySense(segments, outwardNormal, isOuter, true)
                    || TryOrientLoopByChaining(segments, outwardNormal, isOuter);
                if (!oriented)
                {
                    Debug.WriteLine("[CHECK KEGAKI RIGID] Skipping loop whose coedge orientation could not be verified.");
                    continue;
                }

                int m = segments.Count;
                for (int i = 0; i < m; i++)
                {
                    LoopSegmentSample seg = segments[i];
                    if (!seg.IsLine && !seg.IsCircle) continue;
                    string key = SavedId(model, seg.Edge);
                    if (key == null) continue;

                    bool touchesBend = seg.IsBendTangent
                        || segments[(i - 1 + m) % m].IsBendTangent
                        || segments[(i + 1) % m].IsBendTangent
                        || PointNearAny(seg.Start, bendVertices, 1e-5)
                        || PointNearAny(seg.End, bendVertices, 1e-5);

                    results.Add(new ExtractedEdgeInfo
                    {
                        Edge = seg.Edge,
                        EdgeKey = key,
                        IsLine = seg.IsLine,
                        IsCircle = seg.IsCircle,
                        Start = seg.Start,
                        End = seg.End,
                        Center = seg.CircleCenter,
                        Radius = seg.CircleRadius,
                        IsFullCircle = false,
                        IsBendTangent = seg.IsBendTangent,
                        TouchesBend = touchesBend
                    });
                }
            }
            return results;
        }

        private static bool TryOrientLoopBySense(List<LoopSegmentSample> segments, double[] outwardNormal,
            bool isOuter, bool xorParamSense)
        {
            foreach (LoopSegmentSample seg in segments)
            {
                bool forward = xorParamSense ? (seg.CoEdgeSense == seg.Params.Sense) : seg.CoEdgeSense;
                if (!SampleSegment(seg, forward)) return false;
            }
            return VerifyChainingAndArea(segments, outwardNormal, isOuter);
        }

        private static bool TryOrientLoopByChaining(List<LoopSegmentSample> segments, double[] outwardNormal, bool isOuter)
        {
            int m = segments.Count;
            if (m < 2) return false;
            for (int firstDir = 0; firstDir < 2; firstDir++)
            {
                if (!SampleSegment(segments[0], firstDir == 0)) continue;
                bool chainOk = true;
                for (int i = 1; i < m; i++)
                {
                    double[] prevEnd = segments[i - 1].End;
                    if (!SampleSegment(segments[i], true)) { chainOk = false; break; }
                    double dFwd = FlatGeometry.Distance(prevEnd, segments[i].Start);
                    double dRev = FlatGeometry.Distance(prevEnd, segments[i].End);
                    if (dFwd <= 1e-5 && dRev > 1e-5) continue;
                    if (dRev <= 1e-5 && dFwd > 1e-5)
                    {
                        if (!SampleSegment(segments[i], false)) { chainOk = false; break; }
                        continue;
                    }
                    // Ambiguous (e.g. symmetric 2-edge D-loop) or broken chain.
                    if (dFwd <= 1e-5) continue;
                    chainOk = false; break;
                }
                if (!chainOk) continue;
                if (VerifyChainingAndArea(segments, outwardNormal, isOuter)) return true;
            }
            return false;
        }

        private static bool SampleSegment(LoopSegmentSample seg, bool forward)
        {
            double u0 = forward ? seg.Params.UMinValue : seg.Params.UMaxValue;
            double u1 = forward ? seg.Params.UMaxValue : seg.Params.UMinValue;
            double[] start = EvaluateEdgePoint(seg.Edge, u0);
            double[] end = EvaluateEdgePoint(seg.Edge, u1);
            if (!ValidPoint(start) || !ValidPoint(end)) return false;
            seg.Start = start;
            seg.End = end;
            var pts = new List<double[]> { start };
            if (!seg.IsLine)
            {
                for (int k = 1; k <= 3; k++)
                {
                    double u = u0 + (u1 - u0) * (k * 0.25);
                    double[] mid = EvaluateEdgePoint(seg.Edge, u);
                    if (!ValidPoint(mid)) return false;
                    pts.Add(mid);
                }
            }
            seg.SamplePoints = pts;
            return true;
        }

        private static bool VerifyChainingAndArea(List<LoopSegmentSample> segments, double[] outwardNormal, bool isOuter)
        {
            int m = segments.Count;
            for (int i = 0; i < m; i++)
            {
                if (FlatGeometry.Distance(segments[i].End, segments[(i + 1) % m].Start) > 1e-5)
                    return false;
            }
            var poly = new List<double[]>();
            foreach (LoopSegmentSample seg in segments)
                poly.AddRange(seg.SamplePoints);
            if (poly.Count < 3) return false;

            double[] origin = poly[0];
            double twiceArea = 0;
            for (int i = 1; i < poly.Count - 1; i++)
            {
                double[] v1 = FlatGeometry.Subtract(poly[i], origin);
                double[] v2 = FlatGeometry.Subtract(poly[i + 1], origin);
                twiceArea += FlatGeometry.Dot(outwardNormal, FlatGeometry.Cross(v1, v2));
            }
            return isOuter ? twiceArea > 1e-11 : twiceArea < -1e-11;
        }

        private static bool TryReadPlanarCircle(Edge edge, double[] faceNormal, out double[] center, out double radius)
        {
            center = null;
            radius = 0;
            Curve curve = edge == null ? null : edge.GetCurve() as Curve;
            if (curve == null || !curve.IsCircle()) return false;
            double[] cp = curve.CircleParams as double[];
            if (cp == null || cp.Length < 7) return false;
            center = new[] { cp[0], cp[1], cp[2] };
            double[] axis = new[] { cp[3], cp[4], cp[5] };
            radius = Math.Abs(cp[6]);
            return ValidPoint(center) && ValidPoint(axis) && BendValueMath.IsFinite(radius) && radius >= 1e-6
                && FlatGeometry.Parallel(axis, faceNormal);
        }

        private static bool IsInternalCoplanarFlatEdge(Edge edge, double[] sheetNormal)
        {
            if (edge == null || sheetNormal == null) return false;
            Array adj = edge.GetTwoAdjacentFaces2() as Array;
            if (adj == null || adj.Length < 2) return false;
            int parallelPlanarCount = 0;
            foreach (object item in adj)
            {
                Face2 f = item as Face2;
                Surface s = f == null ? null : f.GetSurface() as Surface;
                if (s == null || !s.IsPlane()) continue;
                double[] plane = s.PlaneParams as double[];
                double[] n = ReadFaceOutwardNormal(f, plane);
                if (n != null && FlatGeometry.Parallel(n, sheetNormal))
                    parallelPlanarCount++;
            }
            return parallelPlanarCount >= 2;
        }

        private static bool EdgeTouchesBendFace(ModelDoc2 model, Edge edge, HashSet<string> bendCylinderKeys)
        {
            if (bendCylinderKeys == null || bendCylinderKeys.Count == 0 || edge == null) return false;
            Array adj = edge.GetTwoAdjacentFaces2() as Array;
            if (adj == null) return false;
            foreach (Face2 f in adj)
            {
                string key = SavedId(model, f);
                if (key != null && bendCylinderKeys.Contains(key)) return true;
            }
            return false;
        }

        private static bool PointNearAny(double[] point, List<double[]> targets, double tol)
        {
            if (point == null || targets == null || targets.Count == 0) return false;
            for (int i = 0; i < targets.Count; i++)
                if (FlatGeometry.Distance(point, targets[i]) <= tol) return true;
            return false;
        }

        private static double[] ReadFaceOutwardNormal(Face2 face, double[] planeParams)
        {
            double[] n = face == null ? null : face.Normal as double[];
            if (!ValidPoint(n)) return null;
            double[] unitN = FlatGeometry.Normalize(n);
            if (unitN == null) return null;
            if (planeParams != null && planeParams.Length >= 3)
            {
                double[] pn = new[] { planeParams[0], planeParams[1], planeParams[2] };
                if (!FlatGeometry.Parallel(unitN, pn)) return null;
            }
            return unitN;
        }

        private static double[] EvaluateSurfacePoint(Surface surface, double u, double v)
        {
            try
            {
                double[] values = surface.Evaluate(u, v, 0, 0) as double[];
                return values != null && values.Length >= 3 ? new[] { values[0], values[1], values[2] } : null;
            }
            catch { return null; }
        }

        private static double[] EvaluateEdgePoint(Edge edge, double u)
        {
            try
            {
                double[] values = edge.Evaluate2(u, 0) as double[];
                return values != null && values.Length >= 3 ? new[] { values[0], values[1], values[2] } : null;
            }
            catch { return null; }
        }

        private static SavedLine ReadSavedLine(Edge edge)
        {
            Curve curve = edge == null ? null : edge.GetCurve() as Curve;
            if (curve == null || !curve.IsLine()) return null;
            Vertex a = edge.GetStartVertex() as Vertex, b = edge.GetEndVertex() as Vertex;
            return a == null || b == null ? null
                : new SavedLine { A = a.GetPoint() as double[], B = b.GetPoint() as double[] };
        }

        private static string SavedId(ModelDoc2 model, object entity)
        {
            byte[] reference = model.Extension.GetPersistReference3(entity) as byte[];
            return reference == null || reference.Length == 0 ? null : Convert.ToBase64String(reference);
        }

        // When no folded parent is available, use only a separately owned flat strip.
        public static Dictionary<int, FlatBendMeasurement> Measure(ModelDoc2 model,
            List<Feature> allFeatures, List<Feature> bendFeatures, List<KegakiBendResult> rows)
        {
            var result = new Dictionary<int, FlatBendMeasurement>();
            if (rows == null) return result;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].HasBendGeometry && !rows[i].IsLargeRadiusBend
                    && !KegakiChecker.IsAlpolicMaterial(rows[i].MaterialName))
                    result.Add(i, new FlatBendMeasurement());
            if (result.Count == 0) return result;
            try
            {
                if (model == null || allFeatures == null || bendFeatures == null || bendFeatures.Count != rows.Count)
                    throw new InvalidOperationException("Thieu model/anh xa feature de doc hinh hoc trai hien co.");
                SavedModelGuard guard = SavedModelGuard.Capture(null, model);
                int activeFlatCount = 0;
                foreach (Feature feature in allFeatures)
                {
                    if (!string.Equals(feature.GetTypeName2(), "FlatPattern", StringComparison.OrdinalIgnoreCase)) continue;
                    Array flags = feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null) as Array;
                    if (flags == null || flags.Length != 1)
                        throw new InvalidOperationException("Khong doc duoc trang thai Flat-Pattern hien tai.");
                    if (Convert.ToBoolean(flags.GetValue(flags.GetLowerBound(0)))) continue;
                    activeFlatCount++;
                    FlatPatternFeatureData definition = feature.GetDefinition() as FlatPatternFeatureData;
                    if (definition == null)
                        throw new InvalidOperationException("Khong doc duoc dinh nghia Flat-Pattern hien tai.");
                    if (definition.MergeFace || definition.SimplifyBends)
                    {
                        MarkUnavailable(result, "Flat-Pattern hien co gop mat/don gian bend; chua tach duoc vung bend rieng. CHECK khong doi feature va khong rebuild.");
                        guard.VerifyUnchanged();
                        return result;
                    }
                }
                if (activeFlatCount == 0)
                {
                    MarkUnavailable(result, "Khong co hinh hoc trai san trong configuration hien tai; CHECK khong mo Flat-Pattern va khong rebuild.");
                    guard.VerifyUnchanged();
                    return result;
                }
                var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (Feature feature in allFeatures)
                {
                    string name = feature.Name ?? "";
                    if (!nameCounts.ContainsKey(name)) nameCounts.Add(name, 0);
                    nameCounts[name]++;
                }
                foreach (KeyValuePair<int, FlatBendMeasurement> entry in result)
                {
                    Feature feature = bendFeatures[entry.Key];
                    if (string.Equals(feature.GetTypeName2(), "EdgeFlange", StringComparison.OrdinalIgnoreCase)) continue;
                    MeasureOwnedStrip(feature, rows[entry.Key], entry.Value, nameCounts);
                }
                ApplyParentMeasurements(bendFeatures, rows, result);
                foreach (FlatBendMeasurement measurement in result.Values)
                    if (!measurement.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(measurement.Error))
                    {
                        measurement.GeometryUnavailable = true;
                        measurement.Error = "Khong co vung trai rieng cua bend nay de do; CHECK khong rebuild va khong suy doan he so tu ten bang.";
                    }
                // Detect a concurrent edit or an API read that exposed pending
                // configuration data. Never accept a sample from that snapshot.
                guard.VerifyUnchanged();
            }
            catch (Exception ex)
            {
                foreach (FlatBendMeasurement measurement in result.Values)
                {
                    measurement.AllowanceMm = null; measurement.Samples = 0;
                    measurement.Error = ex.Message; measurement.GeometryUnavailable = false;
                }
                Debug.WriteLine("[CHECK KEGAKI FLAT READ ONLY] " + ex);
            }
            return result;
        }

        private static void MarkUnavailable(Dictionary<int, FlatBendMeasurement> result, string detail)
        {
            foreach (FlatBendMeasurement measurement in result.Values)
            { measurement.Error = detail; measurement.GeometryUnavailable = true; }
        }

        private static void EnsureReady(ModelDoc2 model, Configuration configuration, bool allowReadOnlySaveFlag = false)
        {
            if (configuration == null || configuration.IsDirty() || configuration.NeedsRebuild
                || model.Extension.NeedsRebuild2 != 0)
                throw new InvalidOperationException("Cấu hình cần cập nhật. Chưa thể đo hệ số từ hình học hiện tại.");
            if (!allowReadOnlySaveFlag && model.GetSaveFlag())
                throw new InvalidOperationException("SolidWorks báo cấu hình đang mở có thay đổi cần lưu. Chưa xác nhận được hệ số.");
        }

        private static void MeasureOwnedStrip(Feature feature, KegakiBendResult row,
            FlatBendMeasurement measurement, Dictionary<string, int> nameCounts)
        {
            string name = feature.Name ?? "";
            int ownerCount;
            if (string.IsNullOrWhiteSpace(name) || !nameCounts.TryGetValue(name, out ownerCount) || ownerCount != 1)
            { Unavailable(measurement, "Ten feature bend khong duy nhat; khong anh xa vung trai bang suy doan."); return; }
            IOneBendFeatureData data = feature.GetDefinition() as IOneBendFeatureData;
            Array segments = data == null ? null : data.FlatPatternSketchSegments2 as Array;
            if (segments == null || segments.Length != 1)
            { Unavailable(measurement, "Khong co mot bend line rieng trong Flat-Pattern hien co."); return; }
            SketchSegment segment = segments.GetValue(segments.GetLowerBound(0)) as SketchSegment;
            SketchLine center = segment as SketchLine;
            if (center == null || !segment.IsBendLine())
            { Unavailable(measurement, "Bend line hien co khong phai duong thang rieng."); return; }
            Sketch sketch = segment.GetSketch();
            MathTransform transform = sketch == null ? null : sketch.ModelToSketchTransform as MathTransform;
            MathTransform inverse = transform == null ? null : transform.IInverse();
            double[] matrix = inverse == null ? null : inverse.ArrayData as double[];
            SketchPoint a = center.GetStartPoint2() as SketchPoint, b = center.GetEndPoint2() as SketchPoint;
            if (matrix == null || matrix.Length < 13 || a == null || b == null)
            { Unavailable(measurement, "Khong doc duoc toa do bend line hien co."); return; }
            double[] centerStart = FlatGeometry.Transform(new[] { a.X, a.Y, a.Z }, matrix);
            double[] centerEnd = FlatGeometry.Transform(new[] { b.X, b.Y, b.Z }, matrix);
            double[] planeNormal = FlatGeometry.Subtract(FlatGeometry.Transform(new double[] { 0, 0, 1 }, matrix),
                FlatGeometry.Transform(new double[] { 0, 0, 0 }, matrix));
            if (!ValidPoint(centerStart) || !ValidPoint(centerEnd) || !ValidPoint(planeNormal))
                throw new InvalidOperationException("Toa do bend line/plane hien co khong hop le.");
            Array faces = feature.GetFaces() as Array;
            if (faces == null)
            { Unavailable(measurement, "Feature bend khong co mat trai hien co."); return; }
            foreach (object item in faces)
            {
                Face2 face = item as Face2;
                Surface surface = face == null ? null : face.GetSurface() as Surface;
                if (surface == null || !surface.IsPlane()) continue;
                Feature owner = face.GetFeature() as Feature;
                if (owner == null || !string.Equals(owner.Name, name, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(owner.GetTypeName2(), feature.GetTypeName2(), StringComparison.OrdinalIgnoreCase)) continue;
                double[] plane = surface.PlaneParams as double[];
                if (plane == null || plane.Length < 6
                    || !FlatGeometry.Parallel(new[] { plane[0], plane[1], plane[2] }, planeNormal)) continue;
                Array edges = face.GetEdges() as Array;
                // Only a separate rectangular strip is safe without folded
                // topology. Holes, curved boundaries and merged faces need CHECK.
                if (edges == null || edges.Length != 4) continue;
                var starts = new List<double[]>(); var ends = new List<double[]>();
                foreach (object edgeItem in edges)
                {
                    Edge edge = edgeItem as Edge;
                    Curve curve = edge == null ? null : edge.GetCurve() as Curve;
                    Vertex first = edge == null ? null : edge.GetStartVertex() as Vertex;
                    Vertex last = edge == null ? null : edge.GetEndVertex() as Vertex;
                    if (curve == null || !curve.IsLine() || first == null || last == null) break;
                    double[] start = first.GetPoint() as double[], end = last.GetPoint() as double[];
                    if (!ValidPoint(start) || !ValidPoint(end))
                        throw new InvalidOperationException("Toa do canh vung bend hien co khong hop le.");
                    starts.Add(start); ends.Add(end);
                }
                double width;
                if (!TryBendStripWidth(centerStart, centerEnd, planeNormal, starts, ends, out width)) continue;
                measurement.Add(width * 1000.0, row.AngleDeg, row.RadiusMm,
                    "Do vung bend rieng trong Flat-Pattern hien co; goc/R tu feature; khong rebuild");
            }
            if (!measurement.AllowanceMm.HasValue && string.IsNullOrWhiteSpace(measurement.Error))
                Unavailable(measurement, "Chua co vung bend hinh chu nhat rieng, doi xung theo bend line va dung feature chu; CHECK khong rebuild.");
        }

        private static void Unavailable(FlatBendMeasurement measurement, string detail)
        { measurement.GeometryUnavailable = true; measurement.Error = detail; }

        // Geometry is in metres. Reject a flange rectangle, a thickness-side
        // face or an irregular/shared region rather than treating its span as BA.
        internal static bool TryBendStripWidth(double[] centerStart, double[] centerEnd, double[] normal,
            List<double[]> starts, List<double[]> ends, out double width)
        {
            width = 0;
            const double tolerance = 0.000001;
            if (!ValidPoint(centerStart) || !ValidPoint(centerEnd) || !ValidPoint(normal)
                || starts == null || ends == null || starts.Count != 4 || ends.Count != 4) return false;
            normal = (double[])normal.Clone();
            double[] axis = FlatGeometry.Subtract(centerEnd, centerStart);
            double length = Math.Sqrt(FlatGeometry.Dot(axis, axis));
            double normalLength = Math.Sqrt(FlatGeometry.Dot(normal, normal));
            if (length <= tolerance || normalLength <= 1e-12 || !FlatGeometry.Perpendicular(axis, normal)) return false;
            for (int i = 0; i < 3; i++) { axis[i] /= length; normal[i] /= normalLength; }
            double[] transverse = new[] { normal[1] * axis[2] - normal[2] * axis[1],
                normal[2] * axis[0] - normal[0] * axis[2], normal[0] * axis[1] - normal[1] * axis[0] };
            var u = new List<double>(); var v = new List<double>(); var planeOffsets = new List<double>();
            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            for (int i = 0; i < 4; i++)
            {
                if (!ValidPoint(starts[i]) || !ValidPoint(ends[i])) return false;
                foreach (double[] point in new[] { starts[i], ends[i] })
                {
                    double[] delta = FlatGeometry.Subtract(point, centerStart);
                    double along = FlatGeometry.Dot(delta, axis), across = FlatGeometry.Dot(delta, transverse);
                    u.Add(along); v.Add(across); planeOffsets.Add(FlatGeometry.Dot(delta, normal));
                    minU = Math.Min(minU, along); maxU = Math.Max(maxU, along);
                    minV = Math.Min(minV, across); maxV = Math.Max(maxV, across);
                }
            }
            if (Math.Abs(minU) > tolerance || Math.Abs(maxU - length) > tolerance
                || minV >= -tolerance || maxV <= tolerance || Math.Abs(minV + maxV) > tolerance) return false;
            var corners = new int[4]; var edgeKeys = new HashSet<string>();
            int alongEdges = 0, acrossEdges = 0;
            for (int i = 0; i < 8; i++)
            {
                if (Math.Abs(planeOffsets[i] - planeOffsets[0]) > tolerance) return false;
                int cu = Math.Abs(u[i] - minU) <= tolerance ? 0 : Math.Abs(u[i] - maxU) <= tolerance ? 1 : -1;
                int cv = Math.Abs(v[i] - minV) <= tolerance ? 0 : Math.Abs(v[i] - maxV) <= tolerance ? 1 : -1;
                if (cu < 0 || cv < 0) return false;
                corners[cu * 2 + cv]++;
                if (i % 2 == 0) continue;
                int previousU = Math.Abs(u[i - 1] - minU) <= tolerance ? 0 : 1;
                int previousV = Math.Abs(v[i - 1] - minV) <= tolerance ? 0 : 1;
                int previous = previousU * 2 + previousV, current = cu * 2 + cv;
                if (previous == current || !edgeKeys.Add(Math.Min(previous, current) + ":" + Math.Max(previous, current))) return false;
                if (previousV == cv && previousU != cu) alongEdges++;
                else if (previousU == cu && previousV != cv) acrossEdges++;
                else return false;
            }
            foreach (int count in corners) if (count != 2) return false;
            if (alongEdges != 2 || acrossEdges != 2) return false;
            width = maxV - minV;
            return BendValueMath.IsFinite(width) && width > 2 * tolerance;
        }

        private static bool ValidPoint(double[] point)
        { return point != null && point.Length >= 3 && BendValueMath.IsFinite(point[0])
            && BendValueMath.IsFinite(point[1]) && BendValueMath.IsFinite(point[2]); }

        private static void ApplyParentMeasurements(List<Feature> features, List<KegakiBendResult> rows,
            Dictionary<int, FlatBendMeasurement> measurements)
        {
            foreach (KeyValuePair<int, FlatBendMeasurement> entry in measurements)
            {
                int index = entry.Key;
                if (!string.Equals(features[index].GetTypeName2(), "EdgeFlange", StringComparison.OrdinalIgnoreCase)) continue;
                var children = new List<int>();
                Feature child = features[index].GetFirstSubFeature() as Feature;
                while (child != null)
                {
                    string type = child.GetTypeName2();
                    if (string.Equals(type, "3DToroidalBend", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Value.Error = "Bend cong 3D: chua co phep do/quy doi rieng duoc xac nhan; CHECK khong rebuild.";
                        entry.Value.GeometryUnavailable = false;
                        children.Clear(); break;
                    }
                    if (string.Equals(type, "OneBend", StringComparison.OrdinalIgnoreCase))
                        for (int i = 0; i < features.Count; i++)
                            if (string.Equals(features[i].Name, child.Name, StringComparison.OrdinalIgnoreCase)) { children.Add(i); break; }
                    child = child.GetNextSubFeature() as Feature;
                }
                if (children.Count == 0) continue;
                var aggregate = new FlatBendMeasurement(); bool complete = true, unavailable = true;
                foreach (int childIndex in children)
                {
                    FlatBendMeasurement measurement;
                    if (!measurements.TryGetValue(childIndex, out measurement))
                    { complete = false; continue; }
                    if (!measurement.GeometryUnavailable && !string.IsNullOrWhiteSpace(measurement.Error)) unavailable = false;
                    if (!measurement.AllowanceMm.HasValue || !string.IsNullOrWhiteSpace(measurement.Error)
                        || !measurement.AngleDeg.HasValue || !measurement.RadiusMm.HasValue
                        || Math.Abs(rows[index].AngleDeg - measurement.AngleDeg.Value) > 0.01
                        || Math.Abs(rows[index].RadiusMm - measurement.RadiusMm.Value) > 0.001)
                    { complete = false; if (measurement.AllowanceMm.HasValue) unavailable = false; continue; }
                    aggregate.Add(measurement.AllowanceMm.Value, measurement.AngleDeg.Value, measurement.RadiusMm.Value,
                        "Do cac bend con hien co cua " + features[index].Name + "; khong rebuild");
                }
                if (complete && string.IsNullOrWhiteSpace(aggregate.Error) && aggregate.AllowanceMm.HasValue)
                    entry.Value.Add(aggregate.AllowanceMm.Value, aggregate.AngleDeg.Value, aggregate.RadiusMm.Value, aggregate.Source);
                else
                {
                    entry.Value.Error = string.IsNullOrWhiteSpace(aggregate.Error)
                        ? "Khong du mau hinh hoc rieng va dong nhat cua cac bend con." : aggregate.Error;
                    entry.Value.GeometryUnavailable = unavailable && string.IsNullOrWhiteSpace(aggregate.Error);
                }
            }
        }
    }

    internal static class FlatGeometry
    {
        public static double[] Add(double[] a, double[] b)
        { return new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] }; }
        public static double[] Subtract(double[] a, double[] b)
        { return new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] }; }
        public static double[] Scale(double[] v, double s)
        { return new[] { v[0] * s, v[1] * s, v[2] * s }; }
        public static double[] Cross(double[] a, double[] b)
        { return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        public static double Length(double[] v)
        { return Math.Sqrt(Dot(v, v)); }
        public static double[] Normalize(double[] v)
        {
            if (v == null || v.Length < 3) return null;
            double len = Length(v);
            if (!BendValueMath.IsFinite(len) || len <= 1e-12) return null;
            return new[] { v[0] / len, v[1] / len, v[2] / len };
        }
        // Build 3x3 proper rotation matrix (row-major) mapping orthonormal basis (f1,f2,f3) -> (q1,q2,q3).
        // R = q1*f1^T + q2*f2^T + q3*f3^T.
        public static double[] RotationFromBases(double[] f1, double[] f2, double[] f3,
            double[] q1, double[] q2, double[] q3)
        {
            return new[]
            {
                q1[0]*f1[0] + q2[0]*f2[0] + q3[0]*f3[0], q1[0]*f1[1] + q2[0]*f2[1] + q3[0]*f3[1], q1[0]*f1[2] + q2[0]*f2[2] + q3[0]*f3[2],
                q1[1]*f1[0] + q2[1]*f2[0] + q3[1]*f3[0], q1[1]*f1[1] + q2[1]*f2[1] + q3[1]*f3[1], q1[1]*f1[2] + q2[1]*f2[2] + q3[1]*f3[2],
                q1[2]*f1[0] + q2[2]*f2[0] + q3[2]*f3[0], q1[2]*f1[1] + q2[2]*f2[1] + q3[2]*f3[1], q1[2]*f1[2] + q2[2]*f2[2] + q3[2]*f3[2]
            };
        }
        public static double[] MulMat3(double[] m, double[] v)
        {
            return new[]
            {
                m[0]*v[0] + m[1]*v[1] + m[2]*v[2],
                m[3]*v[0] + m[4]*v[1] + m[5]*v[2],
                m[6]*v[0] + m[7]*v[1] + m[8]*v[2]
            };
        }
        public static double[] Transform(double[] point, double[] matrix)
        {
            return new[] { matrix[12] * (point[0] * matrix[0] + point[1] * matrix[3] + point[2] * matrix[6]) + matrix[9],
                matrix[12] * (point[0] * matrix[1] + point[1] * matrix[4] + point[2] * matrix[7]) + matrix[10],
                matrix[12] * (point[0] * matrix[2] + point[1] * matrix[5] + point[2] * matrix[8]) + matrix[11] };
        }
        public static double[] Project(double[] point, double[] origin, double[] normal)
        {
            double distance = Dot(Subtract(point, origin), normal) / Dot(normal, normal);
            return new[] { point[0] - distance * normal[0], point[1] - distance * normal[1], point[2] - distance * normal[2] };
        }
        public static double Dot(double[] a, double[] b)
        { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        public static double Angle(double[] a, double[] b)
        {
            double scale = Math.Sqrt(Dot(a, a) * Dot(b, b));
            return scale < 1e-20 ? double.NaN : Math.Acos(Math.Max(-1, Math.Min(1, Dot(a, b) / scale))) * 180.0 / Math.PI;
        }
        public static double Distance(double[] a, double[] b)
        { double[] d = Subtract(a, b); return Math.Sqrt(Dot(d, d)); }
        public static bool Parallel(double[] a, double[] b)
        { double scale = Math.Sqrt(Dot(a, a) * Dot(b, b)); return scale > 1e-16 && Math.Abs(Dot(a, b)) / scale >= 1 - 1e-8; }
        public static bool Perpendicular(double[] a, double[] b)
        { double scale = Math.Sqrt(Dot(a, a) * Dot(b, b)); return scale > 1e-16 && Math.Abs(Dot(a, b)) / scale < 1e-6; }
        public static double PlaneDistance(double[] point, double[] plane)
        {
            double[] normal = new[] { plane[0], plane[1], plane[2] };
            double[] origin = new[] { plane[3], plane[4], plane[5] };
            return Math.Abs(Dot(Subtract(point, origin), normal)) / Math.Sqrt(Dot(normal, normal));
        }
        public static bool TryStripWidth(List<double[]> starts, List<double[]> ends, out double width)
        {
            width = 0;
            if (starts.Count < 2 || starts.Count != ends.Count) return false;
            double[] axis = Subtract(ends[0], starts[0]); double axisLength = Math.Sqrt(Dot(axis, axis));
            if (axisLength <= 1e-12) return false;
            double[] transverse = null;
            double min = 0, max = 0;
            for (int i = 1; i < starts.Count; i++)
            {
                if (!Parallel(axis, Subtract(ends[i], starts[i]))) return false;
                double[] delta = Subtract(starts[i], starts[0]);
                double projection = Dot(delta, axis) / (axisLength * axisLength);
                double[] offset = new[] { delta[0] - projection * axis[0], delta[1] - projection * axis[1], delta[2] - projection * axis[2] };
                double distance = Math.Sqrt(Dot(offset, offset));
                if (distance < 1e-9) continue;
                if (transverse == null) transverse = new[] { offset[0] / distance, offset[1] / distance, offset[2] / distance };
                if (!Parallel(offset, transverse)) return false;
                double value = Dot(offset, transverse); min = Math.Min(min, value); max = Math.Max(max, value);
            }
            width = max - min;
            return BendValueMath.IsFinite(width) && width > 1e-9;
        }
        public static bool IsOpenChain(List<double[]> starts, List<double[]> ends)
        {
            if (starts.Count < 3 || starts.Count != ends.Count) return false;
            var vertices = new List<double[]>(); var degree = new List<int>(); var connections = new List<List<int>>();
            for (int i = 0; i < starts.Count; i++)
            {
                int a = FindVertex(vertices, starts[i]), b = FindVertex(vertices, ends[i]);
                while (degree.Count < vertices.Count) { degree.Add(0); connections.Add(new List<int>()); }
                if (a == b || ++degree[a] > 2 || ++degree[b] > 2) return false;
                connections[a].Add(b); connections[b].Add(a);
            }
            int endpoints = 0; foreach (int d in degree) if (d == 1) endpoints++;
            if (endpoints != 2) return false;
            var seen = new HashSet<int>(); var pending = new Queue<int>(); pending.Enqueue(0);
            while (pending.Count > 0) { int next = pending.Dequeue(); if (!seen.Add(next)) continue; foreach (int n in connections[next]) pending.Enqueue(n); }
            return seen.Count == vertices.Count;
        }
        private static int FindVertex(List<double[]> vertices, double[] point)
        { for (int i = 0; i < vertices.Count; i++) if (Distance(vertices[i], point) < 1e-7) return i; vertices.Add(point); return vertices.Count - 1; }
    }
}
