using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

internal static class AutoFrameJointUncontactedRunTests
{
    private static int passed, failed;
    private static Assembly addinAsm;
    private static Type tSolver, tLayerMath, tStripInput, tTrimPlan, tSolveResult, tLayerStrip, tLayerSliceSpec;
    private static MethodInfo mComputeOuter, mPlanRuns, mOrderApply, mSyncPropagated, mCloneSlice;

    private static void InitReflection(string dllPath)
    {
        string dllDir = Path.GetDirectoryName(Path.GetFullPath(dllPath));
        string swDir = @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS";
        string dlDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
        {
            string simpleName = new AssemblyName(args.Name).Name + ".dll";
            string[] dirs = new[] { dllDir, swDir, dlDir };
            foreach (string dir in dirs)
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string cand = Path.Combine(dir, simpleName);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };

        addinAsm = Assembly.LoadFrom(dllPath);
        tSolver = addinAsm.GetType("ADDIN.Commands.AutoFrameJoint.AutoFrameJointLayerSolver", true);
        tLayerMath = tSolver.GetNestedType("LayerMath", BindingFlags.NonPublic | BindingFlags.Public);
        tStripInput = tLayerMath.GetNestedType("UncontactedRunStripInput", BindingFlags.NonPublic | BindingFlags.Public);
        tTrimPlan = tLayerMath.GetNestedType("UncontactedRunTrimPlan", BindingFlags.NonPublic | BindingFlags.Public);
        tSolveResult = tLayerMath.GetNestedType("UncontactedRunSolveResult", BindingFlags.NonPublic | BindingFlags.Public);
        tLayerStrip = tSolver.GetNestedType("LayerStrip", BindingFlags.NonPublic | BindingFlags.Public);
        tLayerSliceSpec = tSolver.GetNestedType("LayerSliceSpec", BindingFlags.NonPublic | BindingFlags.Public);

        mComputeOuter = tLayerMath.GetMethod("ComputeStripOuterEnvelopeStation", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        mPlanRuns = tLayerMath.GetMethod("PlanUncontactedRuns", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        mOrderApply = tSolver.GetMethod("OrderLoserSlicesForApply", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        mSyncPropagated = tSolver.GetMethod("SyncPropagatedLoserSlices", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        mCloneSlice = tLayerSliceSpec.GetMethod("Clone", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

        if (mComputeOuter == null || mPlanRuns == null || mOrderApply == null || mSyncPropagated == null || mCloneSlice == null)
            throw new Exception("Could not locate one or more target methods via reflection.");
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

    private static void SetField(object target, string name, object value)
    {
        FieldInfo f = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        if (f == null) throw new Exception("Missing field " + target.GetType().Name + "." + name);
        f.SetValue(target, value);
    }

    private static T GetField<T>(object target, string name)
    {
        FieldInfo f = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        if (f == null) throw new Exception("Missing field " + target.GetType().Name + "." + name);
        return (T)f.GetValue(target);
    }

    private static object MakeInput(
        int prev, int next, bool isUncontacted, double high, double outer,
        double? atLow = null, bool lowSlice = false, double? atHigh = null, bool highSlice = false)
    {
        object node = Activator.CreateInstance(tStripInput);
        SetField(node, "PrevIndex", prev);
        SetField(node, "NextIndex", next);
        SetField(node, "IsUncontacted", isUncontacted);
        SetField(node, "High", high);
        SetField(node, "OuterStation", outer);
        SetField(node, "AnchorAtLowV", atLow);
        SetField(node, "AnchorAtLowVHasSlice", lowSlice);
        SetField(node, "AnchorAtHighV", atHigh);
        SetField(node, "AnchorAtHighVHasSlice", highSlice);
        return node;
    }

    private static object SolveRuns(object[] nodes, double fitGap = 0.0001, double eps = 1e-7)
    {
        Array typed = Array.CreateInstance(tStripInput, nodes.Length);
        for (int i = 0; i < nodes.Length; i++) typed.SetValue(nodes[i], i);
        return mPlanRuns.Invoke(null, new object[] { typed, fitGap, eps });
    }

    private static List<object> PlansOf(object solveResult)
    {
        IList raw = GetField<IList>(solveResult, "Plans");
        var list = new List<object>();
        foreach (object item in raw) list.Add(item);
        return list;
    }

    private static object MakeMinimalStrip(int index, double minV, double maxV, double high, double protectedBound)
    {
        object s = Activator.CreateInstance(tLayerStrip);
        SetField(s, "Index", index);
        SetField(s, "A", new[] { 0.0, minV, 0.0 });
        SetField(s, "B", new[] { 0.0, maxV, 0.0 });
        SetField(s, "U", new[] { 0.0, 1.0, 0.0 });
        SetField(s, "Axis", new[] { 1.0, 0.0, 0.0 });
        SetField(s, "Normal", new[] { 0.0, 0.0, 1.0 });
        SetField(s, "Thickness", 0.002);
        SetField(s, "DefaultRadius", 0.002);
        SetField(s, "Length", maxV - minV);
        SetField(s, "PhysicalMinV", minV);
        SetField(s, "PhysicalMaxV", maxV);
        SetField(s, "High", high);
        SetField(s, "ProtectedAxialBound", protectedBound);
        return s;
    }

    private static object MakeSlice(
        string id, int stripIndex, double lowV, double highV, double intercept,
        bool propagated = false, int anchorIdx = -1, double anchorEdgeV = double.NaN,
        int secAnchorIdx = -1, double secAnchorEdgeV = double.NaN,
        double outerCap = double.PositiveInfinity, int hop = 0)
    {
        object sl = Activator.CreateInstance(tLayerSliceSpec);
        SetField(sl, "EvidenceId", id);
        SetField(sl, "FrameLabel", "A");
        SetField(sl, "StripIndex", stripIndex);
        SetField(sl, "LowV", lowV);
        SetField(sl, "HighV", highV);
        SetField(sl, "Intercept", intercept);
        SetField(sl, "Slope", 0.0);
        SetField(sl, "PropagatedFromAnchor", propagated);
        SetField(sl, "PropagatedAnchorStripIndex", anchorIdx);
        SetField(sl, "PropagatedAnchorEdgeV", anchorEdgeV);
        SetField(sl, "PropagatedSecondaryAnchorStripIndex", secAnchorIdx);
        SetField(sl, "PropagatedSecondaryAnchorEdgeV", secAnchorEdgeV);
        SetField(sl, "PropagatedOuterCap", outerCap);
        SetField(sl, "PropagatedHopDistance", hop);
        return sl;
    }

    private static Array BuildStripArray(params object[] items)
    {
        Array arr = Array.CreateInstance(tLayerStrip, items.Length);
        for (int i = 0; i < items.Length; i++) arr.SetValue(items[i], i);
        return arr;
    }

    private static IList BuildSliceList(params object[] items)
    {
        Type listType = typeof(List<>).MakeGenericType(tLayerSliceSpec);
        IList list = (IList)Activator.CreateInstance(listType);
        foreach (object item in items) list.Add(item);
        return list;
    }

    public static void Main(string[] args)
    {
        string dllPath = args.Length > 0 ? args[0] : @"C:\Tao moi\ADDIN.dll";
        InitReflection(dllPath);

        Case("01_TrailingMultiStripRun_4332Turn1", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 2.0, 1.1005, 1.050, true, 1.050, true),
                MakeInput( 0, 2, false, 2.0, 1.1005, 1.050, true, 1.050, true),
                MakeInput( 1, 3, false, 2.0, 1.1005, 1.050, true, 1.0983, true),
                MakeInput( 2, 4, false, 2.0, 1.1005, 1.0983, true, 1.0983, true),
                MakeInput( 3, 5, true,  2.0, 1.1005),
                MakeInput( 4, 6, true,  2.0, 1.1005),
                MakeInput( 5,-1, true,  2.0, 1.1005)
            };
            object res = SolveRuns(nodes);
            Assert(GetField<int[]>(res, "MissingAnchorRun") == null, "Expected no missing anchor");
            var plans = PlansOf(res);
            Assert(plans.Count == 3, "Expected 3 plans, got " + plans.Count);
            int[] expStrip = { 4, 5, 6 };
            int[] expHop = { 1, 2, 3 };
            for (int k = 0; k < 3; k++)
            {
                Assert(GetField<int>(plans[k], "StripIndex") == expStrip[k], "StripIndex mismatch at " + k);
                Assert(GetField<int>(plans[k], "HopDistance") == expHop[k], "HopDistance mismatch at " + k);
                AssertNear(GetField<double>(plans[k], "Station"), 1.0983, 1e-9, "Station");
                Assert(GetField<bool>(plans[k], "GovernedByAnchor"), "Expected GovernedByAnchor=true");
                Assert(GetField<int>(plans[k], "AnchorStripIndex") == 3, "AnchorStripIndex expected 3");
                Assert(GetField<bool>(plans[k], "AnchorAtHighV"), "AnchorAtHighV expected true");
                Assert(!GetField<bool>(plans[k], "IsBridge"), "IsBridge expected false");
            }
        });

        Case("02_BridgeEqualAnchors_4332Turn2", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 2.048, 0.8905, 0.840, true, 0.840, true),
                MakeInput( 0, 2, false, 2.048, 0.8905, 0.840, true, 0.840, true),
                MakeInput( 1, 3, false, 2.048, 0.8905, 0.840, true, 0.8883, true),
                MakeInput( 2, 4, false, 2.048, 0.8905, 0.8883, true, 0.8649, true),
                MakeInput( 3, 5, true,  2.048, 0.8905),
                MakeInput( 4, 6, false, 2.048, 0.8905, 0.8649, true, 0.8649, true),
                MakeInput( 5,-1, false, 2.048, 0.8905, 0.8649, true, 0.8649, true)
            };
            object res = SolveRuns(nodes);
            Assert(GetField<int[]>(res, "MissingAnchorRun") == null, "Expected no missing anchor");
            var plans = PlansOf(res);
            Assert(plans.Count == 1, "Expected 1 plan");
            object p = plans[0];
            Assert(GetField<int>(p, "StripIndex") == 4, "StripIndex expected 4");
            AssertNear(GetField<double>(p, "Station"), 0.8649, 1e-9, "Station");
            Assert(GetField<bool>(p, "IsBridge"), "IsBridge expected true");
            Assert(GetField<int>(p, "AnchorStripIndex") == 3, "AnchorStripIndex expected 3");
            Assert(GetField<int>(p, "SecondaryAnchorStripIndex") == 5, "SecondaryAnchorStripIndex expected 5");
            Assert(GetField<int>(p, "HopDistance") == 1, "HopDistance expected 1");
        });

        Case("03_BridgeUnequalAnchors_PicksMin", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 2.0, 0.900, 0.888, true, 0.888, true),
                MakeInput( 0, 2, true,  2.0, 0.900),
                MakeInput( 1,-1, false, 2.0, 0.900, 0.865, true, 0.865, true)
            };
            object res = SolveRuns(nodes);
            var plans = PlansOf(res);
            Assert(plans.Count == 1, "Expected 1 plan");
            object p = plans[0];
            AssertNear(GetField<double>(p, "Station"), 0.865, 1e-9, "Station");
            Assert(GetField<int>(p, "AnchorStripIndex") == 2, "Expected index 2 (S5 equivalent)");
            Assert(!GetField<bool>(p, "AnchorAtHighV"), "Expected AnchorAtHighV=false");
            Assert(GetField<int>(p, "SecondaryAnchorStripIndex") == 0, "Expected secondary index 0");
            Assert(GetField<bool>(p, "SecondaryAnchorAtHighV"), "Expected SecondaryAnchorAtHighV=true");
        });

        Case("04_LeadingMultiStripRun_HopOrderFromRight", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, true,  2.0, 1.100),
                MakeInput( 0, 2, true,  2.0, 1.100),
                MakeInput( 1,-1, false, 2.0, 1.100, 1.050, true, 1.050, true)
            };
            object res = SolveRuns(nodes);
            var plans = PlansOf(res);
            Assert(plans.Count == 2, "Expected 2 plans");
            Assert(GetField<int>(plans[0], "StripIndex") == 1 && GetField<int>(plans[0], "HopDistance") == 1, "First hop expected strip 1");
            Assert(GetField<int>(plans[1], "StripIndex") == 0 && GetField<int>(plans[1], "HopDistance") == 2, "Second hop expected strip 0");
            Assert(GetField<int>(plans[0], "AnchorStripIndex") == 2 && !GetField<bool>(plans[0], "AnchorAtHighV"), "Expected anchor=2 at LowV");
        });

        Case("05_SingleTerminalLip_WithinOuter_Skipped", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 1.1000, 1.1000, 1.098, true, 1.098, true),
                MakeInput( 0,-1, true,  1.1000, 1.1000)
            };
            object res = SolveRuns(nodes, 0.0001, 1e-7);
            Assert(GetField<int[]>(res, "MissingAnchorRun") == null, "Expected MissingAnchorRun=null");
            Assert(PlansOf(res).Count == 0, "Expected 0 plans");
        });

        Case("06_OuterTighterThanAnchor_ClampedNotGoverned", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 2.0, 1.100, 1.120, true, 1.120, true),
                MakeInput( 0,-1, true,  2.0, 1.100)
            };
            object res = SolveRuns(nodes);
            var plans = PlansOf(res);
            Assert(plans.Count == 1, "Expected 1 plan");
            object p = plans[0];
            AssertNear(GetField<double>(p, "Station"), 1.100, 1e-9, "Station");
            Assert(!GetField<bool>(p, "GovernedByAnchor"), "Expected GovernedByAnchor=false");
            Assert(GetField<int>(p, "AnchorStripIndex") == -1, "Expected AnchorStripIndex=-1");
            Assert(GetField<int>(p, "HopDistance") == 0, "Expected HopDistance=0");
        });

        Case("07_AnchorAlreadyShortNoSlice", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 1.0983, 1.1005, 1.0983, false, 1.0983, false),
                MakeInput( 0,-1, true,  2.0,    1.1005)
            };
            object res = SolveRuns(nodes);
            var plans = PlansOf(res);
            Assert(plans.Count == 1, "Expected 1 plan");
            object p = plans[0];
            AssertNear(GetField<double>(p, "Station"), 1.0983, 1e-9, "Station");
            Assert(!GetField<bool>(p, "GovernedByAnchor"), "Expected GovernedByAnchor=false");
            Assert(GetField<int>(p, "AnchorStripIndex") == -1, "Expected AnchorStripIndex=-1");
            Assert(GetField<int>(p, "HopDistance") == 0, "Expected HopDistance=0");
        });

        Case("08_BridgeEqualAnchors_PrefersSliceSide", () =>
        {
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 1.0, 1.1, 1.0, false, 1.0, false),
                MakeInput( 0, 2, true,  2.0, 1.1),
                MakeInput( 1,-1, false, 2.0, 1.1, 1.0, true, 1.0, true)
            };
            object res = SolveRuns(nodes);
            var plans = PlansOf(res);
            Assert(plans.Count == 1, "Expected 1 plan");
            object p = plans[0];
            Assert(GetField<int>(p, "AnchorStripIndex") == 2, "Expected slice-backed anchor index 2");
            Assert(GetField<bool>(p, "GovernedByAnchor"), "Expected GovernedByAnchor=true");
            Assert(GetField<int>(p, "SecondaryAnchorStripIndex") == -1, "Expected SecondaryAnchorStripIndex=-1");
        });

        Case("09_DisconnectedOverhangingRun_ReportsMissingAnchor", () =>
        {
            // Broken bend between index 1 and index 2 (node[1].Next = -1, node[2].Prev = -1)
            var nodes = new[]
            {
                MakeInput(-1, 1, false, 2.0, 1.0, 1.0, true, 1.0, true),
                MakeInput( 0,-1, false, 2.0, 1.0, 1.0, true, 1.0, true),
                MakeInput(-1, 3, true,  2.0, 1.0),
                MakeInput( 2,-1, true,  2.0, 1.0)
            };
            object res = SolveRuns(nodes);
            int[] missing = GetField<int[]>(res, "MissingAnchorRun");
            Assert(missing != null && missing.Length == 2 && missing[0] == 2 && missing[1] == 3, "Expected MissingAnchorRun=[2,3]");
        });

        Case("10_CycleUncontacted_NoInfiniteLoopAndReportsMissingAnchor", () =>
        {
            var nodes = new[]
            {
                MakeInput(2, 1, true, 2.0, 1.0),
                MakeInput(0, 2, true, 2.0, 1.0),
                MakeInput(1, 0, true, 2.0, 1.0)
            };
            object res = SolveRuns(nodes);
            int[] missing = GetField<int[]>(res, "MissingAnchorRun");
            Assert(missing != null && missing.Length == 3 && missing[0] == 0 && missing[1] == 1 && missing[2] == 2, "Expected MissingAnchorRun=[0,1,2]");
        });

        Case("11_ComputeStripOuterEnvelopeStation_90AndAcute60", () =>
        {
            // 90 deg: axis=(1,0,0), d=(1,0,0), u=(0,1,0), normal=(0,0,1)
            double s90 = (double)mComputeOuter.Invoke(null, new object[]
            {
                new[] { 0.0, 0.0, 0.0 },
                new[] { 1.0, 0.0, 0.0 },
                new[] { 0.0, 1.0, 0.0 },
                new[] { 0.0, 0.0, 1.0 },
                0.0, 0.100, 0.002,
                new[] { 1.0, 0.0, 0.0 },
                1.1005
            });
            AssertNear(s90, 1.1005, 1e-9, "90 deg station");

            // 60 deg: axis=(1,0,0), d=(sqrt(3)/2, -0.5, 0)
            double cos30 = Math.Sqrt(3.0) * 0.5;
            double[] d60 = new[] { cos30, -0.5, 0.0 };
            // Case 11a: worldU=(0,1,0), worldNormal=(0,0,1) -> Min_v at v=0 gives 1.0/cos30 (tighter than v=0.100 which gives 1.05/cos30)
            double s60U = (double)mComputeOuter.Invoke(null, new object[]
            {
                new[] { 0.0, 0.0, 0.0 },
                new[] { 1.0, 0.0, 0.0 },
                new[] { 0.0, 1.0, 0.0 },
                new[] { 0.0, 0.0, 1.0 },
                0.0, 0.100, 0.002,
                d60,
                1.0
            });
            AssertNear(s60U, 1.0 / cos30, 1e-9, "60 deg Min_v station");

            // Case 11b: worldU=(0,0,1), worldNormal=(0,1,0) -> Max_h at h=0.002 gives (1.0 + 0.001)/cos30
            double s60N = (double)mComputeOuter.Invoke(null, new object[]
            {
                new[] { 0.0, 0.0, 0.0 },
                new[] { 1.0, 0.0, 0.0 },
                new[] { 0.0, 0.0, 1.0 },
                new[] { 0.0, 1.0, 0.0 },
                0.0, 0.100, 0.002,
                d60,
                1.0
            });
            AssertNear(s60N, 1.001 / cos30, 1e-9, "60 deg Max_h station");
        });

        Case("12_OrderLoserSlicesForApply_AnchorsBeforePropagatedByHop", () =>
        {
            IList input = BuildSliceList(
                MakeSlice("S0", 0, 0, 0.02, 1.0, true, 3, 0.141, -1, double.NaN, 1.1, 2),
                MakeSlice("S1", 1, 0, 0.05, 1.0, true, 3, 0.141, -1, double.NaN, 1.1, 1),
                MakeSlice("S2", 2, 0, 0.14, 1.0, false),
                MakeSlice("S3", 3, 0, 0.14, 1.0, false),
                MakeSlice("S6", 6, 0, 0.02, 1.0, true, 3, 0.141, -1, double.NaN, 1.1, 3),
                MakeSlice("S4", 4, 0, 0.05, 1.0, true, 3, 0.141, -1, double.NaN, 1.1, 1)
            );
            IList ordered = (IList)mOrderApply.Invoke(null, new object[] { input });
            string[] got = new string[ordered.Count];
            for (int i = 0; i < ordered.Count; i++) got[i] = GetField<string>(ordered[i], "EvidenceId");
            string joined = string.Join(",", got);
            Assert(joined == "S2,S3,S1,S4,S0,S6", "Expected S2,S3,S1,S4,S0,S6, got " + joined);
        });

        Case("13_SyncPropagatedLoserSlices_AnchorShiftAndSelfShift", () =>
        {
            Array strips = BuildStripArray(
                MakeMinimalStrip(0, 0.0, 0.02, 2.0, 0.2),
                MakeMinimalStrip(1, 0.0, 0.05, 2.0, 0.2),
                MakeMinimalStrip(2, 0.0, 0.146, 2.0, 0.2),
                MakeMinimalStrip(3, 0.0, 0.141, 2.0, 0.2),
                MakeMinimalStrip(4, 0.0, 0.050, 2.0, 0.2),
                MakeMinimalStrip(5, 0.0, 0.030, 2.0, 0.2)
            );

            // (a) S3 shift -0.002 syncs S4
            object s3 = MakeSlice("S3", 3, 0.0, 0.141, 0.865);
            object s4 = MakeSlice("S4", 4, 0.0, 0.050, 0.865, true, 3, 0.141, 5, 0.0, 0.900, 1);
            object s5 = MakeSlice("S5", 5, 0.0, 0.030, 0.865);
            IList list = BuildSliceList(s3, s4, s5);

            SetField(s3, "Intercept", 0.863);
            mSyncPropagated.Invoke(null, new object[] { strips, list, null, null });
            AssertNear(GetField<double>(s4, "Intercept"), 0.863, 1e-9, "(a) S4 syncs to S3");
            Assert(GetField<bool>(s4, "PropagatedFromAnchor"), "(a) S4 remains propagated");

            // (b) Bridge flips primary anchor to S5 and marks S5.SharesStepStation when S5 shifts deeper than S3
            SetField(s5, "Intercept", 0.861);
            mSyncPropagated.Invoke(null, new object[] { strips, list, null, null });
            AssertNear(GetField<double>(s4, "Intercept"), 0.861, 1e-9, "(b) S4 syncs to deeper S5");
            Assert(GetField<int>(s4, "PropagatedAnchorStripIndex") == 5, "(b) primary anchor flipped to S5");
            Assert(GetField<int>(s4, "PropagatedSecondaryAnchorStripIndex") == 3, "(b) secondary anchor becomes S3");
            Assert(GetField<bool>(s5, "SharesStepStation"), "(b) S5 marked SharesStepStation");

            // (c) Global shift of both anchor (S5) and S4 keeps S4.PropagatedFromAnchor=true
            Type dictType = typeof(Dictionary<,>).MakeGenericType(tLayerSliceSpec, typeof(double));
            IDictionary overlapBefore = (IDictionary)Activator.CreateInstance(dictType);
            overlapBefore[s4] = GetField<double>(s4, "Intercept");
            SetField(s5, "Intercept", 0.859);
            SetField(s4, "Intercept", 0.859);
            mSyncPropagated.Invoke(null, new object[] { strips, list, overlapBefore, null });
            AssertNear(GetField<double>(s4, "Intercept"), 0.859, 1e-9, "(c) S4 stays at 0.859");
            Assert(GetField<bool>(s4, "PropagatedFromAnchor"), "(c) S4 stays PropagatedFromAnchor=true on global shift");

            // (d) S4 self-shifted strictly deeper than S5 stays deeper and clears PropagatedFromAnchor=false
            overlapBefore.Clear();
            overlapBefore[s4] = GetField<double>(s4, "Intercept");
            SetField(s4, "Intercept", 0.855);
            mSyncPropagated.Invoke(null, new object[] { strips, list, overlapBefore, null });
            AssertNear(GetField<double>(s4, "Intercept"), 0.855, 1e-9, "(d) S4 stays deeper at 0.855");
            Assert(!GetField<bool>(s4, "PropagatedFromAnchor"), "(d) S4 clears PropagatedFromAnchor=false");

            // (e) skipSingleSlice clears PropagatedFromAnchor and does not pull it back
            object s4Skip = MakeSlice("S4_SKIP", 4, 0.0, 0.050, 0.850, true, 5, 0.0, 3, 0.141, 0.900, 1);
            IList skipList = BuildSliceList(s3, s4Skip, s5);
            mSyncPropagated.Invoke(null, new object[] { strips, skipList, null, s4Skip });
            AssertNear(GetField<double>(s4Skip, "Intercept"), 0.850, 1e-9, "(e) skipSingleSlice not pulled back");
            Assert(!GetField<bool>(s4Skip, "PropagatedFromAnchor"), "(e) skipSingleSlice clears PropagatedFromAnchor");

            // (f) Clone() preserves all 7 propagation fields
            object orig = MakeSlice("CLONE_SRC", 4, 0.0, 0.050, 0.861, true, 5, 0.012, 3, 0.141, 0.905, 2);
            object cloned = mCloneSlice.Invoke(orig, null);
            Assert(GetField<bool>(cloned, "PropagatedFromAnchor") == true, "(f) Clone PropagatedFromAnchor");
            Assert(GetField<int>(cloned, "PropagatedAnchorStripIndex") == 5, "(f) Clone PropagatedAnchorStripIndex");
            AssertNear(GetField<double>(cloned, "PropagatedAnchorEdgeV"), 0.012, 1e-12, "(f) Clone PropagatedAnchorEdgeV");
            Assert(GetField<int>(cloned, "PropagatedSecondaryAnchorStripIndex") == 3, "(f) Clone PropagatedSecondaryAnchorStripIndex");
            AssertNear(GetField<double>(cloned, "PropagatedSecondaryAnchorEdgeV"), 0.141, 1e-12, "(f) Clone PropagatedSecondaryAnchorEdgeV");
            AssertNear(GetField<double>(cloned, "PropagatedOuterCap"), 0.905, 1e-12, "(f) Clone PropagatedOuterCap");
            Assert(GetField<int>(cloned, "PropagatedHopDistance") == 2, "(f) Clone PropagatedHopDistance");
        });

        Console.WriteLine(string.Format("SUMMARY: passed={0}, failed={1}", passed, failed));
        Environment.ExitCode = failed == 0 ? 0 : 1;
    }
}
