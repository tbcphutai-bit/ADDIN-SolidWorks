using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

internal static class KegakiRigidSolverTests
{
    private static int passed, failed;
    private static Assembly addinAsm;
    private static Type tRigidBendInput, tRigidLineAnchor, tRigidCircleAnchor, tRigidBendTangent, tRigidFaceInput, tRigidCylinderLink;
    private static Type tFlatBendMeasurement, tRigidFaceBendSolver, tGrooveCandidate, tKegakiChecker;
    private static MethodInfo mSolve, mSelectGroove;

    private static void InitReflection(string dllPath)
    {
        addinAsm = Assembly.LoadFrom(dllPath);
        tRigidBendInput = addinAsm.GetType("ADDIN.Commands.RigidBendInput", true);
        tRigidLineAnchor = addinAsm.GetType("ADDIN.Commands.RigidLineAnchor", true);
        tRigidCircleAnchor = addinAsm.GetType("ADDIN.Commands.RigidCircleAnchor", true);
        tRigidBendTangent = addinAsm.GetType("ADDIN.Commands.RigidBendTangent", true);
        tRigidFaceInput = addinAsm.GetType("ADDIN.Commands.RigidFaceInput", true);
        tRigidCylinderLink = addinAsm.GetType("ADDIN.Commands.RigidCylinderLink", true);
        tFlatBendMeasurement = addinAsm.GetType("ADDIN.Commands.FlatBendMeasurement", true);
        tRigidFaceBendSolver = addinAsm.GetType("ADDIN.Commands.RigidFaceBendSolver", true);
        tGrooveCandidate = addinAsm.GetType("ADDIN.Commands.GrooveBendValueCandidate", true);
        tKegakiChecker = addinAsm.GetType("ADDIN.Commands.KegakiChecker", true);

        mSolve = tRigidFaceBendSolver.GetMethod("Solve", BindingFlags.Public | BindingFlags.Static);
        mSelectGroove = tKegakiChecker.GetMethod("SelectIntendedGrooveValue", BindingFlags.NonPublic | BindingFlags.Static);
        if (mSolve == null || mSelectGroove == null)
            throw new Exception("Could not locate target methods via reflection.");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("Assertion failed: " + msg);
    }

    private static void AssertNear(double actual, double expected, double tol, string msg)
    {
        if (double.IsNaN(actual) || double.IsInfinity(actual) || Math.Abs(actual - expected) > tol)
            throw new Exception(msg + " expected=" + expected + ", actual=" + actual);
    }

    private static void Case(string name, Action body)
    {
        try
        {
            body();
            passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine("FAIL " + name + ": " + ex);
        }
    }

    // Vector helpers
    private static double[] V(double x, double y, double z) { return new[] { x, y, z }; }
    private static double[] Add(double[] a, double[] b) { return V(a[0] + b[0], a[1] + b[1], a[2] + b[2]); }
    private static double[] Sub(double[] a, double[] b) { return V(a[0] - b[0], a[1] - b[1], a[2] - b[2]); }
    private static double[] Scale(double[] a, double s) { return V(a[0] * s, a[1] * s, a[2] * s); }
    private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
    private static double[] Cross(double[] a, double[] b) { return V(a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]); }
    private static double[] Norm(double[] a) { double l = Math.Sqrt(Dot(a, a)); return V(a[0] / l, a[1] / l, a[2] / l); }

    private static double[] RotFromBases(double[] f1, double[] f2, double[] f3, double[] q1, double[] q2, double[] q3)
    {
        return new[]
        {
            q1[0]*f1[0] + q2[0]*f2[0] + q3[0]*f3[0], q1[0]*f1[1] + q2[0]*f2[1] + q3[0]*f3[1], q1[0]*f1[2] + q2[0]*f2[2] + q3[0]*f3[2],
            q1[1]*f1[0] + q2[1]*f2[0] + q3[1]*f3[0], q1[1]*f1[1] + q2[1]*f2[1] + q3[1]*f3[1], q1[1]*f1[2] + q2[1]*f2[2] + q3[1]*f3[2],
            q1[2]*f1[0] + q2[2]*f2[0] + q3[2]*f3[0], q1[2]*f1[1] + q2[2]*f2[1] + q3[2]*f3[1], q1[2]*f1[2] + q2[2]*f2[2] + q3[2]*f3[2]
        };
    }

    private static double[] Mul(double[] m, double[] v)
    {
        return V(m[0] * v[0] + m[1] * v[1] + m[2] * v[2],
                 m[3] * v[0] + m[4] * v[1] + m[5] * v[2],
                 m[6] * v[0] + m[7] * v[1] + m[8] * v[2]);
    }

    // Solve inverse rigid map p = R^T * (q - t)
    private static double[] Transpose(double[] m)
    {
        return new[] { m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8] };
    }

    private sealed class FaceFrame
    {
        public string Key;
        public double[] R; // folded -> flat rotation (FlatNormal = (0,0,1))
        public double[] T; // flat shift: q = R*p + T
        public double[] FoldedNormal;
        public object Input;
        public IList LineAnchors;
        public IList CircleAnchors;
        public IList Tangents;
    }

    private static FaceFrame MakeFace(string key, double[] foldedNormal, double[] foldedDir1, double[] flatDir1, double[] flatOrigin, double[] foldedOrigin)
    {
        double[] fN = Norm(foldedNormal);
        double[] f1 = Norm(foldedDir1);
        double[] f2 = Norm(Cross(fN, f1));
        double[] qN = V(0, 0, 1);
        double[] q1 = Norm(flatDir1);
        double[] q2 = Norm(Cross(qN, q1));
        double[] R = RotFromBases(f1, f2, fN, q1, q2, qN);
        double[] T = Sub(flatOrigin, Mul(R, foldedOrigin));

        object input = Activator.CreateInstance(tRigidFaceInput);
        tRigidFaceInput.GetField("FaceKey").SetValue(input, key);
        tRigidFaceInput.GetField("FoldedNormal").SetValue(input, fN);

        return new FaceFrame
        {
            Key = key,
            R = R,
            T = T,
            FoldedNormal = fN,
            Input = input,
            LineAnchors = (IList)tRigidFaceInput.GetField("LineAnchors").GetValue(input),
            CircleAnchors = (IList)tRigidFaceInput.GetField("CircleAnchors").GetValue(input),
            Tangents = (IList)tRigidFaceInput.GetField("Tangents").GetValue(input)
        };
    }

    private static void AddLine(FaceFrame f, string edgeKey, double[] flatA, double[] flatB,
        bool isOneToOne = true, bool isIntactRigid = false, double[] flatShiftA = null, double[] flatShiftB = null)
    {
        double[] Rt = Transpose(f.R);
        double[] pA = Mul(Rt, Sub(flatA, f.T));
        double[] pB = Mul(Rt, Sub(flatB, f.T));
        double[] qA = flatShiftA == null ? flatA : Add(flatA, flatShiftA);
        double[] qB = flatShiftB == null ? flatB : Add(flatB, flatShiftB);

        object a = Activator.CreateInstance(tRigidLineAnchor);
        tRigidLineAnchor.GetField("EdgeKey").SetValue(a, edgeKey);
        tRigidLineAnchor.GetField("FoldedA").SetValue(a, pA);
        tRigidLineAnchor.GetField("FoldedB").SetValue(a, pB);
        tRigidLineAnchor.GetField("FlatA").SetValue(a, qA);
        tRigidLineAnchor.GetField("FlatB").SetValue(a, qB);
        tRigidLineAnchor.GetField("FlatNormal").SetValue(a, V(0, 0, 1));
        tRigidLineAnchor.GetField("IsOneToOne").SetValue(a, isOneToOne);
        tRigidLineAnchor.GetField("IsIntactRigid").SetValue(a, isIntactRigid);
        f.LineAnchors.Add(a);
    }

    private static void AddCircle(FaceFrame f, string edgeKey, double[] flatCenter, double radiusM = 0.005,
        bool isOneToOne = true, double[] flatShift = null)
    {
        double[] Rt = Transpose(f.R);
        double[] pC = Mul(Rt, Sub(flatCenter, f.T));
        double[] qC = flatShift == null ? flatCenter : Add(flatCenter, flatShift);

        object c = Activator.CreateInstance(tRigidCircleAnchor);
        tRigidCircleAnchor.GetField("EdgeKey").SetValue(c, edgeKey);
        tRigidCircleAnchor.GetField("FoldedCenter").SetValue(c, pC);
        tRigidCircleAnchor.GetField("FlatCenter").SetValue(c, qC);
        tRigidCircleAnchor.GetField("FlatNormal").SetValue(c, V(0, 0, 1));
        tRigidCircleAnchor.GetField("RadiusMeters").SetValue(c, radiusM);
        tRigidCircleAnchor.GetField("IsOneToOne").SetValue(c, isOneToOne);
        f.CircleAnchors.Add(c);
    }

    private static object MakeBend(int row, double[] flatCenter, double[] flatAxis, double angleDeg = 90.0, double radiusMm = 0.1)
    {
        object b = Activator.CreateInstance(tRigidBendInput);
        tRigidBendInput.GetField("Row").SetValue(b, row);
        tRigidBendInput.GetField("AngleDeg").SetValue(b, angleDeg);
        tRigidBendInput.GetField("RadiusMm").SetValue(b, radiusMm);
        tRigidBendInput.GetField("FlatCenterPoint").SetValue(b, flatCenter);
        tRigidBendInput.GetField("FlatCenterAxis").SetValue(b, Norm(flatAxis));
        tRigidBendInput.GetField("FlatSheetNormal").SetValue(b, V(0, 0, 1));
        return b;
    }

    private static object AddTangent(FaceFrame f, int bendRow, string cylKey, double[] flatCenter, double[] flatBendDir, double[] flatAxis, double baMm)
    {
        double[] dFlat = Norm(flatBendDir);
        double[] aFlat = Norm(flatAxis);
        double[] qTan = Sub(flatCenter, Scale(dFlat, 0.5 * (baMm / 1000.0)));
        double[] Rt = Transpose(f.R);
        double[] pTan = Mul(Rt, Sub(qTan, f.T));
        double[] fBendDir = Mul(Rt, dFlat);
        double[] fAxis = Mul(Rt, aFlat);

        object t = Activator.CreateInstance(tRigidBendTangent);
        tRigidBendTangent.GetField("BendRow").SetValue(t, bendRow);
        tRigidBendTangent.GetField("CylinderKey").SetValue(t, cylKey);
        tRigidBendTangent.GetField("TangentPoint").SetValue(t, pTan);
        tRigidBendTangent.GetField("FoldedAxis").SetValue(t, fAxis);
        tRigidBendTangent.GetField("BendDirection").SetValue(t, fBendDir);
        f.Tangents.Add(t);
        return t;
    }

    private static object MakeLink(string cylKey, int bendRow, FaceFrame a, object tanA, FaceFrame b, object tanB)
    {
        object l = Activator.CreateInstance(tRigidCylinderLink);
        tRigidCylinderLink.GetField("CylinderKey").SetValue(l, cylKey);
        tRigidCylinderLink.GetField("BendRow").SetValue(l, bendRow);
        tRigidCylinderLink.GetField("FaceKeyA").SetValue(l, a.Key);
        tRigidCylinderLink.GetField("TangentA").SetValue(l, tanA);
        tRigidCylinderLink.GetField("FaceKeyB").SetValue(l, b.Key);
        tRigidCylinderLink.GetField("TangentB").SetValue(l, tanB);
        return l;
    }

    private static IDictionary RunSolve(IList bends, IList faces, IList links, bool hasInPlaceModifier, out IDictionary results)
    {
        var listBendType = typeof(List<>).MakeGenericType(tRigidBendInput);
        var listFaceType = typeof(List<>).MakeGenericType(tRigidFaceInput);
        var listLinkType = typeof(List<>).MakeGenericType(tRigidCylinderLink);
        var dictType = typeof(Dictionary<,>).MakeGenericType(typeof(int), tFlatBendMeasurement);

        var bendList = (IList)Activator.CreateInstance(listBendType);
        foreach (var b in bends) bendList.Add(b);
        var faceList = (IList)Activator.CreateInstance(listFaceType);
        foreach (var f in faces) faceList.Add(f);
        var linkList = (IList)Activator.CreateInstance(listLinkType);
        foreach (var l in links) linkList.Add(l);
        results = (IDictionary)Activator.CreateInstance(dictType);
        foreach (var b in bends)
        {
            int row = (int)tRigidBendInput.GetField("Row").GetValue(b);
            results.Add(row, Activator.CreateInstance(tFlatBendMeasurement));
        }

        mSolve.Invoke(null, new object[] { bendList, faceList, linkList, results, "test-source", hasInPlaceModifier });
        return results;
    }

    private static double? GetAllowance(IDictionary results, int row)
    {
        object m = results[row];
        return (double?)tFlatBendMeasurement.GetField("AllowanceMm").GetValue(m);
    }

    private static int GetSamples(IDictionary results, int row)
    {
        object m = results[row];
        return (int)tFlatBendMeasurement.GetField("Samples").GetValue(m);
    }

    private static string GetError(IDictionary results, int row)
    {
        object m = results[row];
        return (string)tFlatBendMeasurement.GetField("Error").GetValue(m);
    }

    // Build exact 3-flange U-panel (like 4425-04-TI-I1/I3/I5)
    // Base is in [-0.2, 0.2] x [0.0, 0.1].
    // Bend 0 (bottom, Y=0, axis X): F1 goes -Y, BA = 1.8 mm (BD=1.4 @ t=1.5, R=0.1 -> BA = 2*(1.5+0.1) - 1.4 = 1.8).
    //   F1 has two 1-to-1 corner edges along X moved +-2.4 mm in X, outer edge intact.
    // Bend 1 (right, X=0.2, axis Y): F2 goes +X, BA = 1.8 mm.
    //   F2 has ONE 1-to-1 corner edge at Y=0.1 moved +2.4 mm in Y; bottom edge at Y=0 is merged (IsOneToOne=false).
    // Bend 2 (left, X=-0.2, axis Y): F3 goes -X, BA = 1.8 mm.
    //   F3 has ONE 1-to-1 corner edge at Y=0.1 moved +2.4 mm in Y; bottom edge at Y=0 is merged (IsOneToOne=false).
    private static void BuildThreeFlangeUPanel(
        bool reverseLinks,
        bool reverseF2Order,
        double f2OuterShiftMm,
        out List<object> bends,
        out List<object> faces,
        out List<object> links)
    {
        const double baMm = 1.8;
        const double shift = 0.0024; // 2.4 mm
        double halfBa = 0.5 * baMm / 1000.0;

        // 2 faces per flange (top & bottom skin) just like solid sheet metal part
        var baseTop = MakeFace("BaseTop", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
        var baseBot = MakeFace("BaseBot", V(0, 0, -1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, -0.0015));

        // F1 folded up (+Z) at Y = 0
        var f1Top = MakeFace("F1Top", V(0, -1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0, 0.02));
        var f1Bot = MakeFace("F1Bot", V(0, 1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0.0015, 0.02));

        // F2 folded up (+Z) at X = +0.2
        var f2Top = MakeFace("F2Top", V(1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.22, 0.05, 0), V(0.2, 0.05, 0.02));
        var f2Bot = MakeFace("F2Bot", V(-1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.22, 0.05, 0), V(0.1985, 0.05, 0.02));

        // F3 folded up (+Z) at X = -0.2
        var f3Top = MakeFace("F3Top", V(-1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(-0.22, 0.05, 0), V(-0.2, 0.05, 0.02));
        var f3Bot = MakeFace("F3Bot", V(1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(-0.22, 0.05, 0), V(-0.1985, 0.05, 0.02));

        // Base anchors: back edge at Y=0.1 (constrains Y!)
        AddLine(baseTop, "base_back_top", V(-0.2, 0.1, 0), V(0.2, 0.1, 0), true, true);
        AddLine(baseBot, "base_back_bot", V(-0.2, 0.1, 0), V(0.2, 0.1, 0), true, true);

        // F1 anchors: outer edge at Y=-0.05 (clean!), left/right corner edges shifted +-2.4 mm in X!
        foreach (var pair in new[] { new object[] { f1Top, "top" }, new object[] { f1Bot, "bot" } })
        {
            var ff = (FaceFrame)pair[0];
            string s = (string)pair[1];
            AddLine(ff, "f1_outer_" + s, V(-0.2, -0.05, 0), V(0.2, -0.05, 0), true);
            AddLine(ff, "f1_left_" + s, V(-0.2, -0.05, 0), V(-0.2, -halfBa, 0), true, false, V(-shift, 0, 0), V(-shift, 0, 0));
            AddLine(ff, "f1_right_" + s, V(0.2, -halfBa, 0), V(0.2, -0.05, 0), true, false, V(shift, 0, 0), V(shift, 0, 0));
        }

        // F2 anchors: 1 corner edge at Y=0.1 shifted +2.4mm in Y, outer edge at X=0.25 (with optional shift!), bottom corner at Y=0 is Tier-2 merged (IsOneToOne=false)
        foreach (var pair in new[] { new object[] { f2Top, "top" }, new object[] { f2Bot, "bot" } })
        {
            var ff = (FaceFrame)pair[0];
            string s = (string)pair[1];
            AddLine(ff, "f2_top_" + s, V(0.2 + halfBa, 0.1, 0), V(0.25, 0.1, 0), true, false, V(0, shift, 0), V(0, shift, 0));
            AddLine(ff, "f2_outer_" + s, V(0.25, 0.0, 0), V(0.25, 0.1, 0), true, false, V(f2OuterShiftMm / 1000.0, 0, 0), V(f2OuterShiftMm / 1000.0, 0, 0));
            AddLine(ff, "f2_merged_" + s, V(0.2 + halfBa, -0.05, 0), V(0.25, -0.05, 0), false);
        }

        // F3 anchors: 1 corner edge at Y=0.1 shifted +2.4mm in Y, outer edge at X=-0.25 (clean), bottom corner at Y=0 is Tier-2 merged
        foreach (var pair in new[] { new object[] { f3Top, "top" }, new object[] { f3Bot, "bot" } })
        {
            var ff = (FaceFrame)pair[0];
            string s = (string)pair[1];
            AddLine(ff, "f3_top_" + s, V(-0.25, 0.1, 0), V(-0.2 - halfBa, 0.1, 0), true, false, V(0, shift, 0), V(0, shift, 0));
            AddLine(ff, "f3_outer_" + s, V(-0.25, 0.1, 0), V(-0.25, 0.0, 0), true);
            AddLine(ff, "f3_merged_" + s, V(-0.25, -0.05, 0), V(-0.2 - halfBa, -0.05, 0), false);
        }

        var b0 = MakeBend(0, V(0, 0, 0), V(1, 0, 0));
        var b1 = MakeBend(1, V(0.2, 0.05, 0), V(0, 1, 0));
        var b2 = MakeBend(2, V(-0.2, 0.05, 0), V(0, 1, 0));

        var t0BaseTop = AddTangent(baseTop, 0, "cyl0_top", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm);
        var t0F1Top = AddTangent(f1Top, 0, "cyl0_top", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm);
        var t0BaseBot = AddTangent(baseBot, 0, "cyl0_bot", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm);
        var t0F1Bot = AddTangent(f1Bot, 0, "cyl0_bot", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm);

        var t1BaseTop = AddTangent(baseTop, 1, "cyl1_top", V(0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm);
        var t1F2Top = AddTangent(f2Top, 1, "cyl1_top", V(0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm);
        var t1BaseBot = AddTangent(baseBot, 1, "cyl1_bot", V(0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm);
        var t1F2Bot = AddTangent(f2Bot, 1, "cyl1_bot", V(0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm);

        var t2BaseTop = AddTangent(baseTop, 2, "cyl2_top", V(-0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm);
        var t2F3Top = AddTangent(f3Top, 2, "cyl2_top", V(-0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm);
        var t2BaseBot = AddTangent(baseBot, 2, "cyl2_bot", V(-0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm);
        var t2F3Bot = AddTangent(f3Bot, 2, "cyl2_bot", V(-0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm);

        bends = reverseF2Order ? new List<object> { b1, b2, b0 } : new List<object> { b0, b1, b2 };
        faces = reverseF2Order
            ? new List<object> { f2Top.Input, f2Bot.Input, f3Top.Input, f3Bot.Input, baseTop.Input, baseBot.Input, f1Top.Input, f1Bot.Input }
            : new List<object> { baseTop.Input, baseBot.Input, f1Top.Input, f1Bot.Input, f2Top.Input, f2Bot.Input, f3Top.Input, f3Bot.Input };

        if (reverseLinks)
        {
            links = new List<object>
            {
                MakeLink("cyl1_top", 1, f2Top, t1F2Top, baseTop, t1BaseTop),
                MakeLink("cyl1_bot", 1, f2Bot, t1F2Bot, baseBot, t1BaseBot),
                MakeLink("cyl2_top", 2, f3Top, t2F3Top, baseTop, t2BaseTop),
                MakeLink("cyl2_bot", 2, f3Bot, t2F3Bot, baseBot, t2BaseBot),
                MakeLink("cyl0_top", 0, f1Top, t0F1Top, baseTop, t0BaseTop),
                MakeLink("cyl0_bot", 0, f1Bot, t0F1Bot, baseBot, t0BaseBot)
            };
        }
        else
        {
            links = new List<object>
            {
                MakeLink("cyl0_top", 0, baseTop, t0BaseTop, f1Top, t0F1Top),
                MakeLink("cyl0_bot", 0, baseBot, t0BaseBot, f1Bot, t0F1Bot),
                MakeLink("cyl1_top", 1, baseTop, t1BaseTop, f2Top, t1F2Top),
                MakeLink("cyl1_bot", 1, baseBot, t1BaseBot, f2Bot, t1F2Bot),
                MakeLink("cyl2_top", 2, baseTop, t2BaseTop, f3Top, t2F3Top),
                MakeLink("cyl2_bot", 2, baseBot, t2BaseBot, f3Bot, t2F3Bot)
            };
        }
    }

    static void Main(string[] args)
    {
        string dllPath = args.Length > 0 ? args[0] : @"C:\Tao moi\ADDIN.dll";
        InitReflection(dllPath);

        // Case 1: 3-flange U-panel (I1/I3/I5 replica), Base -> F2/F3
        Case("1_3FlangeUPanel_BaseToFlanges_MoveFaceCorners", () =>
        {
            List<object> bends, faces, links;
            BuildThreeFlangeUPanel(false, false, 0.0, out bends, out faces, out links);
            IDictionary res;
            RunSolve(bends, faces, links, true, out res);
            for (int r = 0; r < 3; r++)
            {
                Assert(string.IsNullOrWhiteSpace(GetError(res, r)), "Row " + r + " unexpected error: " + GetError(res, r));
                Assert(GetAllowance(res, r).HasValue, "Row " + r + " missing BA");
                AssertNear(GetAllowance(res, r).Value, 1.8, 1e-4, "Row " + r + " BA");
                Assert(GetSamples(res, r) == 4, "Row " + r + " expected 4 samples, got " + GetSamples(res, r));
            }
        });

        // Case 2: 3-flange U-panel, REVERSED link/face/bend order F2/F3 -> Base first (anti-poisoning test)
        Case("2_3FlangeUPanel_ReversedOrder_AntiPoisoning", () =>
        {
            List<object> bends, faces, links;
            BuildThreeFlangeUPanel(true, true, 0.0, out bends, out faces, out links);
            IDictionary res;
            RunSolve(bends, faces, links, true, out res);
            for (int r = 0; r < 3; r++)
            {
                Assert(string.IsNullOrWhiteSpace(GetError(res, r)), "Row " + r + " unexpected error: " + GetError(res, r));
                Assert(GetAllowance(res, r).HasValue, "Row " + r + " missing BA");
                AssertNear(GetAllowance(res, r).Value, 1.8, 1e-4, "Row " + r + " BA");
                Assert(GetSamples(res, r) == 4, "Row " + r + " expected 4 samples, got " + GetSamples(res, r));
            }
        });

        // Case 3: 4-flange closed box/tray (Base has 0 free edges!) + MoveFace on all 4 corners
        Case("3_4FlangeClosedBox_BaseZeroFreeEdges_MoveFace", () =>
        {
            const double baMm = 1.8;
            double halfBa = 0.5 * baMm / 1000.0;
            double shift = 0.0024;
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var f0 = MakeFace("F0", V(0, -1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0, 0.02));
            var f1 = MakeFace("F1", V(0, 1, 0), V(1, 0, 0), V(1, 0, 0), V(0, 0.12, 0), V(0, 0.1, 0.02));
            var f2 = MakeFace("F2", V(1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.22, 0.05, 0), V(0.2, 0.05, 0.02));
            var f3 = MakeFace("F3", V(-1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(-0.22, 0.05, 0), V(-0.2, 0.05, 0.02));

            // Base has NO LineAnchors or CircleAnchors at all! Only 4 bend tangents!
            AddLine(f0, "f0_out", V(-0.2, -0.05, 0), V(0.2, -0.05, 0), true);
            AddLine(f0, "f0_l", V(-0.2, -0.05, 0), V(-0.2, -halfBa, 0), true, false, V(-shift, 0, 0), V(-shift, 0, 0));
            AddLine(f0, "f0_r", V(0.2, -halfBa, 0), V(0.2, -0.05, 0), true, false, V(shift, 0, 0), V(shift, 0, 0));

            AddLine(f1, "f1_out", V(0.2, 0.15, 0), V(-0.2, 0.15, 0), true);
            AddLine(f1, "f1_l", V(-0.2, 0.1 + halfBa, 0), V(-0.2, 0.15, 0), true, false, V(-shift, 0, 0), V(-shift, 0, 0));
            AddLine(f1, "f1_r", V(0.2, 0.15, 0), V(0.2, 0.1 + halfBa, 0), true, false, V(shift, 0, 0), V(shift, 0, 0));

            AddLine(f2, "f2_out", V(0.25, 0.0, 0), V(0.25, 0.1, 0), true);
            AddLine(f2, "f2_t", V(0.2 + halfBa, 0.1, 0), V(0.25, 0.1, 0), true, false, V(0, shift, 0), V(0, shift, 0));
            AddLine(f2, "f2_b", V(0.25, 0.0, 0), V(0.2 + halfBa, 0.0, 0), true, false, V(0, -shift, 0), V(0, -shift, 0));

            AddLine(f3, "f3_out", V(-0.25, 0.1, 0), V(-0.25, 0.0, 0), true);
            AddLine(f3, "f3_t", V(-0.25, 0.1, 0), V(-0.2 - halfBa, 0.1, 0), true, false, V(0, shift, 0), V(0, shift, 0));
            AddLine(f3, "f3_b", V(-0.2 - halfBa, 0.0, 0), V(-0.25, 0.0, 0), true, false, V(0, -shift, 0), V(0, -shift, 0));

            var b0 = MakeBend(0, V(0, 0, 0), V(1, 0, 0));
            var b1 = MakeBend(1, V(0, 0.1, 0), V(1, 0, 0));
            var b2 = MakeBend(2, V(0.2, 0.05, 0), V(0, 1, 0));
            var b3 = MakeBend(3, V(-0.2, 0.05, 0), V(0, 1, 0));

            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm), f0, AddTangent(f0, 0, "c0", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm)),
                MakeLink("c1", 1, baseF, AddTangent(baseF, 1, "c1", V(0, 0.1, 0), V(0, 1, 0), V(1, 0, 0), baMm), f1, AddTangent(f1, 1, "c1", V(0, 0.1, 0), V(0, -1, 0), V(1, 0, 0), baMm)),
                MakeLink("c2", 2, baseF, AddTangent(baseF, 2, "c2", V(0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm), f2, AddTangent(f2, 2, "c2", V(0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm)),
                MakeLink("c3", 3, baseF, AddTangent(baseF, 3, "c3", V(-0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm), f3, AddTangent(f3, 3, "c3", V(-0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0, b1, b2, b3 }, new List<object> { baseF.Input, f0.Input, f1.Input, f2.Input, f3.Input }, links, true, out res);
            for (int r = 0; r < 4; r++)
            {
                Assert(string.IsNullOrWhiteSpace(GetError(res, r)), "Row " + r + " err: " + GetError(res, r));
                AssertNear(GetAllowance(res, r).Value, baMm, 1e-4, "Row " + r + " BA");
                Assert(GetSamples(res, r) == 2, "Row " + r + " samples=" + GetSamples(res, r));
            }
        });

        // Case 4: Chained Z-bend / Hat channel (Base -> F_mid -> F_outer) where F_mid has NO X-anchors and MoveFace moves ends of F_mid along Y
        Case("4_ChainedZBend_MiddleFlangeNoXAnchors_MoveFace", () =>
        {
            const double baMm = 1.8;
            double halfBa = 0.5 * baMm / 1000.0;
            double shift = 0.0024;
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var fMid = MakeFace("FMid", V(-1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.05, 0.05, 0), V(0, 0.05, 0.05));
            var fOuter = MakeFace("FOuter", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0.10, 0.05, 0), V(0.05, 0.05, 0.10));

            AddLine(baseF, "base_x", V(-0.05, 0.0, 0), V(-0.05, 0.1, 0), true);
            AddLine(baseF, "base_y", V(-0.05, 0.0, 0), V(-halfBa, 0.0, 0), true);

            // FMid only has two Y-shifted end edges (so Y is conflicted, X is Unresolved!)
            AddLine(fMid, "mid_top", V(halfBa, 0.1, 0), V(0.1 - halfBa, 0.1, 0), true, false, V(0, shift, 0), V(0, shift, 0));
            AddLine(fMid, "mid_bot", V(0.1 - halfBa, 0.0, 0), V(halfBa, 0.0, 0), true, false, V(0, -shift, 0), V(0, -shift, 0));

            AddLine(fOuter, "out_x", V(0.15, 0.0, 0), V(0.15, 0.1, 0), true);
            AddLine(fOuter, "out_y", V(0.1 + halfBa, 0.0, 0), V(0.15, 0.0, 0), true);

            var b0 = MakeBend(0, V(0.0, 0.05, 0), V(0, 1, 0));
            var b1 = MakeBend(1, V(0.1, 0.05, 0), V(0, 1, 0));

            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm), fMid, AddTangent(fMid, 0, "c0", V(0, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm)),
                MakeLink("c1", 1, fMid, AddTangent(fMid, 1, "c1", V(0.1, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm), fOuter, AddTangent(fOuter, 1, "c1", V(0.1, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0, b1 }, new List<object> { baseF.Input, fMid.Input, fOuter.Input }, links, true, out res);
            for (int r = 0; r < 2; r++)
            {
                Assert(string.IsNullOrWhiteSpace(GetError(res, r)), "Row " + r + " err: " + GetError(res, r));
                AssertNear(GetAllowance(res, r).Value, baMm, 1e-4, "Row " + r + " BA");
                Assert(GetSamples(res, r) == 2, "Row " + r + " expected 2 samples (both sides measured!), got " + GetSamples(res, r));
            }
        });

        // Case 5: Face with 2 perpendicular bends; MoveFace moves an edge along Bend 1's measurement direction (Y), leaving Bend 0's direction (X) clean
        Case("5_TwoPerpBendsOnSameFace_OneAxisConflictedOneClean", () =>
        {
            const double baMm = 1.8;
            double shift = 0.0024;
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var f0 = MakeFace("F0", V(1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.22, 0.05, 0), V(0.2, 0.05, 0.02));
            var f1 = MakeFace("F1", V(0, 1, 0), V(1, 0, 0), V(1, 0, 0), V(0, 0.12, 0), V(0, 0.1, 0.02));

            // Base has clean X edges, but conflicting Y edges (back edge at Y=0.1 and front edge at Y=0 moved differently)
            AddLine(baseF, "base_x1", V(-0.1, 0.0, 0), V(-0.1, 0.1, 0), true);
            AddLine(baseF, "base_y_front", V(-0.1, 0.0, 0), V(0.19, 0.0, 0), true);
            AddLine(baseF, "base_y_top_moved", V(-0.1, 0.1, 0), V(-0.05, 0.1, 0), true, false, V(0, shift, 0), V(0, shift, 0));

            AddLine(f0, "f0_out", V(0.25, 0.0, 0), V(0.25, 0.1, 0), true);
            AddLine(f1, "f1_out", V(0.15, 0.15, 0), V(-0.15, 0.15, 0), true);

            var b0 = MakeBend(0, V(0.2, 0.05, 0), V(0, 1, 0)); // measures X -> clean!
            var b1 = MakeBend(1, V(0.0, 0.1, 0), V(1, 0, 0));  // measures Y -> conflicted!

            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm), f0, AddTangent(f0, 0, "c0", V(0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm)),
                MakeLink("c1", 1, baseF, AddTangent(baseF, 1, "c1", V(0.0, 0.1, 0), V(0, 1, 0), V(1, 0, 0), baMm), f1, AddTangent(f1, 1, "c1", V(0.0, 0.1, 0), V(0, -1, 0), V(1, 0, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0, b1 }, new List<object> { baseF.Input, f0.Input, f1.Input }, links, true, out res);

            Assert(string.IsNullOrWhiteSpace(GetError(res, 0)), "Clean perpendicular Bend 0 failed: " + GetError(res, 0));
            AssertNear(GetAllowance(res, 0).Value, baMm, 1e-4, "Bend 0 BA");
            Assert(!GetAllowance(res, 1).HasValue && !string.IsNullOrWhiteSpace(GetError(res, 1)), "Conflicted Bend 1 must fail closed!");
        });

        // Case 6: Exotic flange needing Step 2D prop-axial (corroborated vs uncorroborated single edge)
        Case("6A_Step2D_CorroboratedPropAxial_Succeeds", () =>
        {
            const double baMm = 1.8;
            // Base -> F0 (Bend 0 along X, measures Y). Base -> F1 (Bend 1 along Y, measures X).
            // F1 has NO X-anchors, ONLY Y-edges; Base has NO X-anchors directly, ONLY 2 distinct agreeing X-edges on F0 (corroborated!)
            //Wait: Base gets X from F0 via prop-axial (Step 2D) -> measures Bend 1 -> propagates to F1!
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var f0 = MakeFace("F0", V(0, -1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0, 0.02));
            var f1 = MakeFace("F1", V(1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.22, 0.05, 0), V(0.2, 0.05, 0.02));

            AddLine(baseF, "base_y", V(-0.15, 0.1, 0), V(0.15, 0.1, 0), true);
            AddLine(f0, "f0_out", V(-0.2, -0.05, 0), V(0.2, -0.05, 0), true);
            AddLine(f0, "f0_l", V(-0.2, -0.05, 0), V(-0.2, -0.01, 0), true);
            AddLine(f0, "f0_r", V(0.2, -0.01, 0), V(0.2, -0.05, 0), true); // 2 distinct agreeing X-positions!
            AddLine(f1, "f1_y", V(0.21, 0.1, 0), V(0.25, 0.1, 0), true);

            var b0 = MakeBend(0, V(0, 0, 0), V(1, 0, 0));
            var b1 = MakeBend(1, V(0.2, 0.05, 0), V(0, 1, 0));
            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm), f0, AddTangent(f0, 0, "c0", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm)),
                MakeLink("c1", 1, baseF, AddTangent(baseF, 1, "c1", V(0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm), f1, AddTangent(f1, 1, "c1", V(0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0, b1 }, new List<object> { baseF.Input, f0.Input, f1.Input }, links, true, out res);
            AssertNear(GetAllowance(res, 0).Value, baMm, 1e-4, "Bend 0 BA");
            AssertNear(GetAllowance(res, 1).Value, baMm, 1e-4, "Bend 1 BA via Step 2D");
        });

        Case("6B_Step2D_UncorroboratedSingleEdge_RefusesPropAxial", () =>
        {
            const double baMm = 1.8;
            double shift = 0.0024;
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var f0 = MakeFace("F0", V(0, -1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0, 0.02));
            var f1 = MakeFace("F1", V(1, 0, 0), V(0, 1, 0), V(0, 1, 0), V(0.22, 0.05, 0), V(0.2, 0.05, 0.02));

            AddLine(baseF, "base_y", V(-0.15, 0.1, 0), V(0.15, 0.1, 0), true);
            AddLine(f0, "f0_out", V(-0.2, -0.05, 0), V(0.2, -0.05, 0), true);
            // ONLY 1 X-edge on F0, and it was shifted by MoveFace! (Opposite edge merged/unmapped)
            AddLine(f0, "f0_r_shifted", V(0.2, -0.01, 0), V(0.2, -0.05, 0), true, false, V(shift, 0, 0), V(shift, 0, 0));
            AddLine(f1, "f1_y", V(0.21, 0.1, 0), V(0.25, 0.1, 0), true);

            var b0 = MakeBend(0, V(0, 0, 0), V(1, 0, 0));
            var b1 = MakeBend(1, V(0.2, 0.05, 0), V(0, 1, 0));
            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm), f0, AddTangent(f0, 0, "c0", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm)),
                MakeLink("c1", 1, baseF, AddTangent(baseF, 1, "c1", V(0.2, 0.05, 0), V(1, 0, 0), V(0, 1, 0), baMm), f1, AddTangent(f1, 1, "c1", V(0.2, 0.05, 0), V(-1, 0, 0), V(0, 1, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0, b1 }, new List<object> { baseF.Input, f0.Input, f1.Input }, links, true, out res);
            AssertNear(GetAllowance(res, 0).Value, baMm, 1e-4, "Bend 0 BA");
            // Bend 1 must remain unresolved (AllowanceMm == null) rather than trusting single uncorroborated X edge!
            Assert(!GetAllowance(res, 1).HasValue, "Bend 1 must NOT trust single uncorroborated X edge!");
        });

        // Case 7: Adversarial A - MoveFace moves F2's OUTER EDGE along d_1=X by +2.4 mm -> Bend 1 & Bend 2 MUST fail closed, Bend 0 stays OK
        Case("7_Adversarial_MoveFaceOnOuterMeasuringEdge_FailsClosed", () =>
        {
            List<object> bends, faces, links;
            BuildThreeFlangeUPanel(false, false, 2.4, out bends, out faces, out links);
            IDictionary res;
            RunSolve(bends, faces, links, true, out res);
            AssertNear(GetAllowance(res, 0).Value, 1.8, 1e-4, "Clean perpendicular Bend 0 must remain OK");
            Assert(!GetAllowance(res, 1).HasValue && !string.IsNullOrWhiteSpace(GetError(res, 1)), "Tampered Bend 1 must fail closed!");
            Assert(!GetAllowance(res, 2).HasValue && !string.IsNullOrWhiteSpace(GetError(res, 2)), "Cross-checked Bend 2 must fail closed!");
        });

        // Case 8: Adversarial B - MoveFace moves outer measuring edge on a face WITH a circular hole -> MUST fail closed
        Case("8_Adversarial_MoveFaceOuterEdgeWithHole_FailsClosed", () =>
        {
            const double baMm = 1.8;
            double shift = 0.0024;
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var f0 = MakeFace("F0", V(0, -1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0, 0.02));

            AddLine(baseF, "base_back", V(-0.2, 0.1, 0), V(0.2, 0.1, 0), true);
            AddLine(f0, "f0_out_moved", V(-0.2, -0.05, 0), V(0.2, -0.05, 0), true, false, V(0, -shift, 0), V(0, -shift, 0));
            AddCircle(f0, "f0_hole", V(0, -0.025, 0), 0.005, true);

            var b0 = MakeBend(0, V(0, 0, 0), V(1, 0, 0));
            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm), f0, AddTangent(f0, 0, "c0", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0 }, new List<object> { baseF.Input, f0.Input }, links, true, out res);
            Assert(!GetAllowance(res, 0).HasValue && !string.IsNullOrWhiteSpace(GetError(res, 0)), "Outer edge vs hole conflict MUST fail closed!");
        });

        // Case 9: Adversarial C - Oblique 45-deg edge + MoveFace conflict -> MUST fail closed
        Case("9_Adversarial_Oblique45EdgeConflict_FailsClosed", () =>
        {
            const double baMm = 1.8;
            double shift = 0.0024;
            var baseF = MakeFace("Base", V(0, 0, 1), V(1, 0, 0), V(1, 0, 0), V(0, 0, 0), V(0, 0, 0));
            var f0 = MakeFace("F0", V(0, -1, 0), V(1, 0, 0), V(1, 0, 0), V(0, -0.02, 0), V(0, 0, 0.02));

            AddLine(baseF, "base_back", V(-0.2, 0.1, 0), V(0.2, 0.1, 0), true);
            AddLine(f0, "f0_out", V(-0.15, -0.05, 0), V(0.15, -0.05, 0), true);
            AddLine(f0, "f0_oblique", V(0.15, -0.05, 0), V(0.20, 0.0, 0), true); // 45-deg oblique edge!
            AddLine(f0, "f0_left_moved", V(-0.2, -0.05, 0), V(-0.2, -0.01, 0), true, false, V(-shift, 0, 0), V(-shift, 0, 0));

            var b0 = MakeBend(0, V(0, 0, 0), V(1, 0, 0));
            var links = new List<object>
            {
                MakeLink("c0", 0, baseF, AddTangent(baseF, 0, "c0", V(0, 0, 0), V(0, -1, 0), V(1, 0, 0), baMm), f0, AddTangent(f0, 0, "c0", V(0, 0, 0), V(0, 1, 0), V(1, 0, 0), baMm))
            };
            IDictionary res;
            RunSolve(new List<object> { b0 }, new List<object> { baseF.Input, f0.Input }, links, true, out res);
            Assert(!GetAllowance(res, 0).HasValue && !string.IsNullOrWhiteSpace(GetError(res, 0)), "Oblique coupled geometry MUST fail closed!");
        });

        // Case 10: Strict Normal Mode (hasInPlaceModifier = false) -> 2.4 mm corner mismatch MUST fail closed!
        Case("10_StrictNormalMode_WithoutModifier_FailsClosed", () =>
        {
            List<object> bends, faces, links;
            BuildThreeFlangeUPanel(false, false, 0.0, out bends, out faces, out links);
            IDictionary res;
            RunSolve(bends, faces, links, false, out res);
            for (int r = 0; r < 3; r++)
                Assert(!GetAllowance(res, r).HasValue && !string.IsNullOrWhiteSpace(GetError(res, r)), "Normal mode Row " + r + " must fail closed!");
        });

        // Case 11: Groove standard display when actualDeductionMm == null
        Case("11_GrooveStandardDisplay_WhenActualNull", () =>
        {
            var listType = typeof(List<>).MakeGenericType(tGrooveCandidate);
            var cands = (IList)Activator.CreateInstance(listType);
            object cand = Activator.CreateInstance(tGrooveCandidate);
            tGrooveCandidate.GetProperty("StandardPath", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(cand, @"C:\DB\BD_Kiku_溝0.7残シ.xlsx");
            tGrooveCandidate.GetProperty("DeductionMm", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(cand, 1.4);
            tGrooveCandidate.GetProperty("CoefficientMm", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(cand, 0.7);
            tGrooveCandidate.GetProperty("RemainingThicknessMm", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(cand, 0.7);
            cands.Add(cand);

            object sel = mSelectGroove.Invoke(null, new object[] { cands, null, 1.5, 0.7, 0.001, false, "" });
            var tSel = sel.GetType();
            string status = (string)tSel.GetProperty("Status", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sel);
            string stdPath = (string)tSel.GetProperty("StandardPath", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sel);
            double? expectedBd = (double?)tSel.GetProperty("ExpectedDeductionMm", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sel);
            Assert(status == "CHECK", "Expected CHECK, got " + status);
            Assert(stdPath == @"C:\DB\BD_Kiku_溝0.7残シ.xlsx", "Expected StandardPath");
            Assert(expectedBd.HasValue && Math.Abs(expectedBd.Value - 1.4) < 1e-6, "Expected ExpectedDeductionMm=1.4");
        });

        Console.WriteLine(string.Format("SUMMARY: passed={0}, failed={1}", passed, failed));
        Environment.ExitCode = failed == 0 ? 0 : 1;
    }
}
