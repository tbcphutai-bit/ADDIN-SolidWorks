// Compile as an x64 .NET Framework console test beside ADDIN.dll,
// referencing SolidWorks.Interop.sldworks.dll and SolidWorks.Interop.swconst.dll.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

internal static class SetBendLineArcTests
{
    private static readonly Type Command = Assembly.LoadFrom("ADDIN.dll").GetType("ADDIN.Commands.VCutPropertySetupCommand", true);
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static int passed;

    // Stand in for COM objects so the actual feature scan and inheritance run offline.
    private sealed class Stub : RealProxy
    {
        private readonly Dictionary<string, object> values;
        internal Stub(Type type, Dictionary<string, object> values) : base(type) { this.values = values; }
        public override IMessage Invoke(IMessage request)
        {
            var call = (IMethodCallMessage)request;
            object value;
            if (!values.TryGetValue(call.MethodName, out value))
            {
                Type type = ((MethodInfo)call.MethodBase).ReturnType;
                value = type.IsValueType ? Activator.CreateInstance(type) : null;
            }
            return new ReturnMessage(value, null, 0, call.LogicalCallContext, call);
        }
    }

    private static T Mock<T>(params object[] args)
    {
        var data = new Dictionary<string, object>();
        for (int i = 0; i < args.Length; i += 2) data[(string)args[i]] = args[i + 1];
        return (T)new Stub(typeof(T), data).GetTransparentProxy();
    }

    private static CustomBendAllowance K(double k, swBendAllowanceTypes_e mode = swBendAllowanceTypes_e.swBendAllowanceKFactor)
    {
        return Mock<CustomBendAllowance>("GetType", typeof(ICustomBendAllowance), "get_Type", (int)mode, "get_KFactor", k);
    }

    private static Feature Bend(double radius, CustomBendAllowance local, bool inherit = false)
    {
        return Mock<Feature>("GetID", 11, "get_Name", "Bend2", "GetTypeName2", "SketchBend",
            "GetDefinition", Mock<ISketchedBendFeatureData>("get_BendRadius", radius / 1000,
                "get_UseDefaultBendAllowance", inherit, "GetCustomBendAllowance", local));
    }

    private static IList Scan(Feature feature, params CustomBendAllowance[] sheets)
    {
        int id = 20;
        foreach (var sheet in sheets)
            feature = Mock<Feature>("GetID", id++, "get_Name", "Sheet", "GetTypeName2", "SheetMetal",
                "GetNextFeature", feature, "GetDefinition", Mock<ISheetMetalFeatureData>(
                    "get_Thickness", 0.002, "GetCustomBendAllowance", sheet));
        return (IList)Command.GetMethod("ReadBendRows", All).Invoke(null, new object[] {
            null, Mock<ModelDoc2>("FirstFeature", feature), "Default", null, null });
    }

    private static void Expect(bool ok, string label)
    {
        if (!ok) throw new Exception("FAIL " + label);
        Console.WriteLine("PASS " + label);
        passed++;
    }

    private static void Issue(IList rows, string expected, string label)
    {
        object issue = Command.GetMethod("GetDraftIssue", All).Invoke(null, new object[] { rows[0], rows });
        Expect(issue.ToString() == expected, label + " (" + issue + ")");
    }

    private static void CheckDisplay(IList rows, string state, string detail, bool canSave)
    {
        Type control = Command.Assembly.GetType("ADDIN.UI.VCutBendAssignmentControl", true);
        using (var pane = (System.Windows.Forms.UserControl)Activator.CreateInstance(control))
        {
            control.GetMethod("LoadRows", All).Invoke(pane, new object[] {
                rows, new Dictionary<string, string>(), "R98", "Default", null, true });
            var grid = (System.Windows.Forms.DataGridView)control.GetField("gridBends", All).GetValue(pane);
            var save = (System.Windows.Forms.Control)control.GetField("btnSave", All).GetValue(pane);
            string text = (string)control.GetField("detailTableText", All).GetValue(pane);
            Expect(grid.Rows[0].ErrorText.StartsWith(state) && save.Enabled == canSave, state + " and Save state");
            Expect(text.Contains(detail) && (string)grid.Rows[0].Cells[3].Value == "—",
                "K detail and empty groove column for " + detail);
        }
    }

    [STAThread]
    public static int Main()
    {
        try { Run(); return 0; }
        catch (Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                Console.Error.WriteLine(ex.GetType().Name + " " + ex.Message + "\n" + ex.StackTrace);
            return 1;
        }
    }

    private static void Run()
    {
        var good = Scan(Bend(98, K(.5)), K(.33));
        Issue(good, "None", "R98 local overrides sheet");
        var row = good[0];
        Type type = row.GetType();
        Expect((string)type.GetProperty("ArcSetting", All).GetValue(row, null) == "K = 0.5" &&
            type.GetField("ValueMm").GetValue(row) == null && (string)type.GetField("TableError").GetValue(row) == "",
            "arc displays K without a table or groove thickness");
        var bad = Scan(Bend(98, K(.4)), K(.5));
        Issue(bad, "WrongKFactor", "bad local overrides sheet");
        Issue(Scan(Bend(98, K(double.NaN))), "KFactorUnreadable", "nonfinite K");
        Issue(Scan(Bend(98, null)), "KFactorUnreadable", "no allowance");
        Issue(Scan(Bend(98, K(.5, swBendAllowanceTypes_e.swBendAllowanceBendTable))),
            "WrongKFactor", "inactive K field does not pass");
        Issue(Scan(Bend(98, K(.4, swBendAllowanceTypes_e.swBendAllowanceDirect))),
            "WrongKFactor", "direct allowance");
        Issue(Scan(Bend(98, K(.4), true), K(.5)), "None", "inherit sheet");
        Issue(Scan(Bend(98, K(.5), true), K(.4)), "WrongKFactor", "ignore inactive local");
        Issue(Scan(Bend(98, null, true), K(.5), K(.4)), "KFactorUnreadable", "ambiguous sheets");
        var child = Mock<Feature>("GetID", 12, "get_Name", "Child", "GetTypeName2", "OneBend",
            "GetDefinition", Mock<IOneBendFeatureData>("get_BendRadius", .098, "get_UseDefaultBendAllowance", true));
        var parent = Mock<Feature>("GetID", 13, "get_Name", "Parent", "GetTypeName2", "EdgeFlange",
            "GetFirstSubFeature", child, "GetDefinition", Mock<IEdgeFlangeFeatureData>("GetCustomBendAllowance", K(.5)));
        Issue(Scan(parent, K(.4)), "None", "parent overrides sheet");
        var missingParent = Mock<Feature>("GetID", 14, "get_Name", "Parent", "GetTypeName2", "EdgeFlange",
            "GetFirstSubFeature", child, "GetDefinition", Mock<IEdgeFlangeFeatureData>());
        Issue(Scan(missingParent, K(.5)), "KFactorUnreadable", "missing parent override masks sheet");
        Issue(Scan(Bend(.2, K(.5))), "TableUnreadable", "R0.2 keeps table validation");
        Issue(Scan(Bend(.201, K(.5))), "TableUnreadable", "radius tolerance");
        Issue(Scan(Bend(.202, K(.504))), "None", "inside K tolerance");
        Issue(Scan(Bend(.202, K(.506))), "WrongKFactor", "outside K tolerance");
        Issue(Scan(Bend(98, K(.495))), "None", "lower tolerance boundary");
        Issue(Scan(Bend(98, K(.505))), "None", "upper tolerance boundary");
        var copy = Command.GetMethod("SnapshotRow", All).Invoke(null, new object[] { row });
        var snapshot = (IList)Activator.CreateInstance(good.GetType());
        snapshot.Add(copy);
        var refresh = Command.GetMethod("GetRefreshReason", All);
        Expect((string)refresh.Invoke(null, new object[] { snapshot, good }) == "", "snapshot preserves K");
        Expect((string)refresh.Invoke(null, new object[] { snapshot, bad }) != "", "K change detected before save");
        CheckDisplay(good, "OK", "K = 0.5", true);
        CheckDisplay(bad, "NG", "K = 0.4", false);
        CheckDisplay(Scan(Bend(98, null)), "NG", "K = ?", false);
        type.GetField("Kind").SetValue(row, "V溝1");
        Issue(good, "MarkNotAllowed", "arc rejects stale groove mark");
        Console.WriteLine(passed + " checks passed");
    }
}

