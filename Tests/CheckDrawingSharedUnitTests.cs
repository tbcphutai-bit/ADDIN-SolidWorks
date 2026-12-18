using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

internal static class CheckDrawingSharedUnitTests
{
    private static int passed, failed;
    private static Assembly addinAsm;
    private static Type tChecker, tBatch, tItem, tField, tStatus, tDisplayedData;
    private static Type tUnitIndex, tUnitRec, tCoverage, tTableInfo, tCellInfo, tExporter, tReviewForm;
    private static Type tMerger, tPartCount, tMergeMember, tMergeGroup, tMergeKind, tMergeReq, tMergeOutcome, tMergeSummary, tMergeDialog;
    private static Type tRowInput, tTableSnapshot, tDirectEditReq, tDirectEditOutcome, tTableEditorDialog, tPropertyHint;
    private static MethodInfo mBuildSig, mApplyAudits, mEvalSummary, mResolveCells, mFinalize, mFormatSource, mCreateOutsideField;
    private static MethodInfo mBuildGroups, mBuildPartCounts, mStripFont, mBuildBackupPath, mMoveBackup, mApplyOutcome, mFormatWeight, mApplyDirectEdit;
    private static MethodInfo mParseGobanProps, mIntersectChildGobans, mIsValidNoteExtent, mIsTableInsideSheet, mComputeSafeTablePos;
    private static MethodInfo mTryComputeFootprint, mEvalBoundary, mTablesOverlap, mDescribeOverflow, mCreateMissingField, mEmitStructAudits, mFindPartialSummary, mFindAllSummary, mRunSelfTests;
    private static object sOk, sNg, sWarning;

    private static void InitReflection(string dllPath)
    {
        addinAsm = Assembly.LoadFrom(dllPath);
        tChecker = addinAsm.GetType("ADDIN.Commands.CheckDrawingBom", true);
        tBatch = addinAsm.GetType("ADDIN.Commands.DrawingBatchCheckResult", true);
        tItem = addinAsm.GetType("ADDIN.Commands.DrawingCheckItemResult", true);
        tField = addinAsm.GetType("ADDIN.Commands.DrawingBomFieldResult", true);
        tStatus = addinAsm.GetType("ADDIN.Commands.DrawingBomCheckStatus", true);
        tDisplayedData = addinAsm.GetType("ADDIN.Commands.DrawingDisplayedData", true);
        tExporter = addinAsm.GetType("ADDIN.Commands.ExcelDrawingCheckExporter", true);
        tReviewForm = addinAsm.GetType("ADDIN.UI.DrawingBomCheckReviewForm", true);
        tMerger = addinAsm.GetType("ADDIN.Commands.SharedUnitDrawingMerger", true);
        tPartCount = addinAsm.GetType("ADDIN.Commands.SharedUnitPartCount", true);
        tMergeMember = addinAsm.GetType("ADDIN.Commands.SharedUnitMergeMember", true);
        tMergeGroup = addinAsm.GetType("ADDIN.Commands.SharedUnitMergeGroup", true);
        tMergeKind = addinAsm.GetType("ADDIN.Commands.SharedUnitMergeGroupKind", true);
        tMergeReq = addinAsm.GetType("ADDIN.Commands.SharedUnitMergeRequest", true);
        tMergeOutcome = addinAsm.GetType("ADDIN.Commands.SharedUnitMergeGroupOutcome", true);
        tMergeSummary = addinAsm.GetType("ADDIN.Commands.SharedUnitMergeExecutionSummary", true);
        tMergeDialog = addinAsm.GetType("ADDIN.UI.SharedUnitDrawingMergeDialog", true);
        tRowInput = addinAsm.GetType("ADDIN.Commands.DrawingAibanTableRowInput", true);
        tTableSnapshot = addinAsm.GetType("ADDIN.Commands.DrawingAibanTableSnapshot", true);
        tDirectEditReq = addinAsm.GetType("ADDIN.Commands.DirectAibanTableEditRequest", true);
        tDirectEditOutcome = addinAsm.GetType("ADDIN.Commands.DirectAibanTableEditOutcome", true);
        tTableEditorDialog = addinAsm.GetType("ADDIN.UI.DrawingAibanTableEditorDialog", true);
        tPropertyHint = addinAsm.GetType("ADDIN.Commands.PropertyGobanHint", true);

        BindingFlags anyNested = BindingFlags.NonPublic | BindingFlags.Public;
        tUnitIndex = tChecker.GetNestedType("UnitAssemblyIndex", anyNested);
        tUnitRec = tChecker.GetNestedType("UnitAssemblyRecord", anyNested);
        tCoverage = tChecker.GetNestedType("UnitDrawingCoverageEntry", anyNested);
        tTableInfo = tChecker.GetNestedType("TableDiagnosticInfo", anyNested);
        tCellInfo = tChecker.GetNestedType("TableCellDiagnosticInfo", anyNested);

        BindingFlags statFlags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        mBuildSig = tChecker.GetMethod("BuildCanonicalComponentSignature", statFlags);
        mApplyAudits = tChecker.GetMethod("ApplyCrossDrawingUnitAudits", statFlags);
        mEvalSummary = tChecker.GetMethod("EvaluateAssemblySummaryTableCore", statFlags);
        mResolveCells = tChecker.GetMethod("ResolveAssemblyTableCellsCore", statFlags);
        mFinalize = tChecker.GetMethod("FinalizeItemResult", statFlags);
        mCreateOutsideField = tChecker.GetMethod("CreateOutsideSheetSummaryTableField", statFlags);
        mFormatSource = tExporter.GetMethod("FormatReadableSource", statFlags);
        mBuildGroups = tChecker.GetMethod("BuildSharedUnitMergeGroups", statFlags);
        mBuildPartCounts = tMerger.GetMethod("BuildPartCountSummary", statFlags);
        mStripFont = tMerger.GetMethod("StripLeadingFontTags", statFlags);
        mBuildBackupPath = tMerger.GetMethod("BuildBackupBakPath", statFlags);
        mMoveBackup = tMerger.GetMethod("MoveDrawingFileToBackupBak", statFlags);
        mApplyOutcome = tMerger.GetMethod("ApplyMergeOutcomeToBatchResult", statFlags);
        mFormatWeight = tMerger.GetMethod("FormatWeightMatchingTemplate", statFlags);
        mApplyDirectEdit = tMerger.GetMethod("ApplyDirectTableEditToBatchResult", statFlags);
        mParseGobanProps = tMerger.GetMethod("ParseGobanPropertyEntries", statFlags);
        mIntersectChildGobans = tMerger.GetMethod("IntersectChildPartGobanProperties", statFlags);
        mIsValidNoteExtent = tMerger.GetMethod("IsValidNoteExtent", statFlags);
        mIsTableInsideSheet = tMerger.GetMethod("IsTableFootprintInsideSheet", statFlags);
        mComputeSafeTablePos = tMerger.GetMethod("ComputeSafeAnchoredTablePosition", statFlags);
        mTryComputeFootprint = tChecker.GetMethod("TryComputeTableFootprintFromDimensions", statFlags);
        mEvalBoundary = tChecker.GetMethod("EvaluateTableRectBoundary", statFlags);
        mTablesOverlap = tChecker.GetMethod("TablesOverlapSignificantly", statFlags);
        mDescribeOverflow = tChecker.GetMethod("DescribeSheetOverflow", statFlags);
        mCreateMissingField = tChecker.GetMethod("CreateMissingSummaryTableField", statFlags);
        mEmitStructAudits = tChecker.GetMethod("EmitSummaryTableStructuralAudits", statFlags);
        mFindPartialSummary = tChecker.GetMethod("FindPartialHeaderAssemblyTable", statFlags);
        mFindAllSummary = tChecker.GetMethod("FindAllAssemblySummaryTables", statFlags);
        mRunSelfTests = tChecker.GetMethod("RunGobanLinkSelfTests", statFlags);

        sOk = Enum.Parse(tStatus, "OK");
        sNg = Enum.Parse(tStatus, "NG");
        sWarning = Enum.Parse(tStatus, "Warning");

        Assert(tUnitIndex != null && tUnitRec != null && tCoverage != null && tTableInfo != null && tCellInfo != null && tPropertyHint != null, "Nested types missing");
        Assert(mBuildSig != null && mApplyAudits != null && mEvalSummary != null && mResolveCells != null && mFinalize != null && mCreateOutsideField != null && mFormatSource != null, "Methods missing");
        Assert(mTryComputeFootprint != null && mEvalBoundary != null && mTablesOverlap != null && mDescribeOverflow != null && mCreateMissingField != null && mEmitStructAudits != null && mFindPartialSummary != null && mFindAllSummary != null && mRunSelfTests != null, "Audit helper methods missing");
        Assert(mBuildGroups != null && mBuildPartCounts != null && mStripFont != null && mBuildBackupPath != null && mMoveBackup != null && mApplyOutcome != null && mFormatWeight != null && mApplyDirectEdit != null && mParseGobanProps != null && mIntersectChildGobans != null && mIsValidNoteExtent != null && mIsTableInsideSheet != null && mComputeSafeTablePos != null, "Merger methods missing");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("Assertion failed: " + msg);
    }

    private static void SetProp(object obj, string name, object val)
    {
        PropertyInfo p = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(p != null, "Property not found: " + obj.GetType().Name + "." + name);
        p.SetValue(obj, val, null);
    }

    private static object GetProp(object obj, string name)
    {
        PropertyInfo p = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(p != null, "Property not found: " + obj.GetType().Name + "." + name);
        return p.GetValue(obj, null);
    }

    private static T GetPrivateField<T>(object obj, string name) where T : class
    {
        FieldInfo f = obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        Assert(f != null, "Field not found: " + obj.GetType().Name + "." + name);
        return f.GetValue(obj) as T;
    }

    private static IList CreateList(Type elemType)
    {
        return (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType));
    }

    private static IDictionary CreateDict(Type keyType, Type valType, IEqualityComparer<string> cmp = null)
    {
        Type dictType = typeof(Dictionary<,>).MakeGenericType(keyType, valType);
        if (cmp != null) return (IDictionary)Activator.CreateInstance(dictType, cmp);
        return (IDictionary)Activator.CreateInstance(dictType);
    }

    private static string Sig(params Tuple<string, string>[] pairs)
    {
        return (string)mBuildSig.Invoke(null, new object[] { pairs });
    }

    private static object NewUnitRec(int rowIdx, string bomItem, string comp, string asmPath, string drwPath, string goban, string weight, string qty, string sig)
    {
        object rec = Activator.CreateInstance(tUnitRec);
        SetProp(rec, "BomRowIndex", rowIdx);
        SetProp(rec, "BomItemNumber", bomItem);
        SetProp(rec, "ComponentName", comp);
        SetProp(rec, "AssemblyPath", asmPath);
        SetProp(rec, "DrawingPath", drwPath);
        SetProp(rec, "Goban", goban);
        SetProp(rec, "Weight", weight);
        SetProp(rec, "BomQuantity", qty);
        SetProp(rec, "ComponentSignature", sig);
        SetProp(rec, "HasComponentSignature", !string.IsNullOrWhiteSpace(sig));
        return rec;
    }

    private static object NewItem(int rowIdx, string bomItem, string partNo, string comp, string partPath, string drwPath, string goban = "")
    {
        object it = Activator.CreateInstance(tItem);
        SetProp(it, "BomRowIndex", rowIdx);
        SetProp(it, "BomItemNumber", bomItem);
        SetProp(it, "PartNumber", partNo);
        SetProp(it, "Component", comp);
        SetProp(it, "PartPath", partPath);
        SetProp(it, "DrawingPath", drwPath);
        if (!string.IsNullOrEmpty(goban)) SetProp(it, "Goban", goban);
        return it;
    }

    private static object NewField(string fieldName, string bomVal, string drwVal, string source, object status, string msg = "")
    {
        object f = Activator.CreateInstance(tField);
        SetProp(f, "FieldName", fieldName);
        SetProp(f, "BomValue", bomVal);
        SetProp(f, "DrawingValue", drwVal);
        SetProp(f, "Source", source);
        SetProp(f, "Status", status);
        SetProp(f, "Message", msg);
        return f;
    }

    private static void AddCell(object table, int r, int c, string disp, string raw, double x = 0.2, double y = 0.03)
    {
        object cell = Activator.CreateInstance(tCellInfo);
        SetProp(cell, "Row", r);
        SetProp(cell, "Column", c);
        SetProp(cell, "DisplayedText", disp);
        SetProp(cell, "ApiDisplayedText", disp);
        SetProp(cell, "RawText", raw);
        SetProp(cell, "X", x);
        SetProp(cell, "Y", y);
        ((IList)GetProp(table, "Cells")).Add(cell);
    }

    private static void RunTest(string name, Action body)
    {
        try
        {
            body();
            passed++;
            Console.WriteLine("[PASS] " + name);
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine("[FAIL] " + name + ": " + ex.Message);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string dllPath = (args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
            ? args[0]
            : @"C:\Tao moi\ADDIN.dll";
        if (!File.Exists(dllPath))
        {
            Console.WriteLine("DLL not found: " + dllPath);
            return 2;
        }
        string dllDir = Path.GetDirectoryName(Path.GetFullPath(dllPath)) ?? "";
        AppDomain.CurrentDomain.AssemblyResolve += (sender, resolveArgs) =>
        {
            string simple = new AssemblyName(resolveArgs.Name).Name;
            string probe1 = string.IsNullOrEmpty(dllDir) ? "" : Path.Combine(dllDir, simple + ".dll");
            if (!string.IsNullOrEmpty(probe1) && File.Exists(probe1))
                return Assembly.LoadFrom(probe1);
            string probe2 = Path.Combine(@"C:\Tao moi", simple + ".dll");
            return File.Exists(probe2) ? Assembly.LoadFrom(probe2) : null;
        };
        try
        {
            InitReflection(dllPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine("INIT_ERROR " + ex.GetType().FullName + ": " + ex.Message);
            if (ex.InnerException != null)
                Console.WriteLine("INNER " + ex.InnerException.GetType().FullName + ": " + ex.InnerException.Message);
            return 3;
        }

        // Test 1: Name-based signature matches across different folders & rejects different count/name/config
        RunTest("T1_NameBasedComponentSignature", () =>
        {
            string sA = Sig(
                Tuple.Create(@"D:\FolderA\Sub1\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\Sub1\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\Sub1\Bolt-M6.SLDPRT", "M6x20"));
            string sB = Sig(
                Tuple.Create(@"E:\OtherDrive\FolderB\Bolt-M6.SLDPRT", "M6x20"),
                Tuple.Create(@"E:\Archive\v2\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"C:\Work\4426-02-TI-S2-1.SLDPRT", "Default"));
            Assert(!string.IsNullOrWhiteSpace(sA) && sA == sB, "Expected identical signature across folders; sA=" + sA + " sB=" + sB);

            string diffCount = Sig(
                Tuple.Create(@"D:\FolderA\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\Bolt-M6.SLDPRT", "M6x20"));
            Assert(sA != diffCount, "Different count must produce different signature");

            string diffName = Sig(
                Tuple.Create(@"D:\FolderA\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\Bolt-M8.SLDPRT", "M6x20"));
            Assert(sA != diffName, "Different file name must produce different signature");

            string diffCfg = Sig(
                Tuple.Create(@"D:\FolderA\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\4426-02-TI-S2-1.SLDPRT", "Default"),
                Tuple.Create(@"D:\FolderA\Bolt-M6.SLDPRT", "M6x30"));
            Assert(sA != diffCfg, "Different config must produce different signature");
        });

        // Test 2: Separate-drawing merge candidate warning between S2 & S3; unrelated S1 stays OK
        RunTest("T2_SeparateDrawingMergeCandidate", () =>
        {
            string sigShared = Sig(
                Tuple.Create(@"D:\P1\Plate-S.SLDPRT", "Default"),
                Tuple.Create(@"D:\P1\Bracket-S.SLDPRT", "Default"));
            string sigS1 = Sig(Tuple.Create(@"D:\P1\Plate-S1.SLDPRT", "Default"));

            object idx = Activator.CreateInstance(tUnitIndex);
            MethodInfo mAdd = tUnitIndex.GetMethod("Add");
            object recS1 = NewUnitRec(30, "30", "4426-02-TI-S1", @"D:\Test\4426-02-TI-S1.SLDASM", @"D:\Test\4426-02-TI-S1.SLDDRW", "S1", "2.0", "1", sigS1);
            object recS2 = NewUnitRec(31, "31", "4426-02-TI-S2", @"D:\Test\4426-02-TI-S2.SLDASM", @"D:\Test\4426-02-TI-S2.SLDDRW", "S2", "1.5", "1", sigShared);
            object recS3 = NewUnitRec(32, "32", "4426-02-TI-S3", @"D:\Test\4426-02-TI-S3.SLDASM", @"D:\Test\4426-02-TI-S3.SLDDRW", "S3", "1.5", "1", sigShared);
            mAdd.Invoke(idx, new[] { recS1 });
            mAdd.Invoke(idx, new[] { recS2 });
            mAdd.Invoke(idx, new[] { recS3 });

            IList items = CreateList(tItem);
            object itS1 = NewItem(30, "30", "", "4426-02-TI-S1", @"D:\Test\4426-02-TI-S1.SLDASM", @"D:\Test\4426-02-TI-S1.SLDDRW");
            object itS2 = NewItem(31, "31", "", "4426-02-TI-S2", @"D:\Test\4426-02-TI-S2.SLDASM", @"D:\Test\4426-02-TI-S2.SLDDRW");
            object itS3 = NewItem(32, "32", "", "4426-02-TI-S3", @"D:\Test\4426-02-TI-S3.SLDASM", @"D:\Test\4426-02-TI-S3.SLDDRW");
            items.Add(itS1);
            items.Add(itS2);
            items.Add(itS3);

            IDictionary cov = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            mApplyAudits.Invoke(null, new object[] { items, idx, cov, null, null, null });

            Assert(Equals(GetProp(itS1, "Status"), sOk), "S1 should remain OK");
            Assert(Equals(GetProp(itS2, "Status"), sWarning), "S2 should be Warning");
            Assert(Equals(GetProp(itS3, "Status"), sWarning), "S3 should be Warning");

            IList fS2 = (IList)GetProp(itS2, "Fields");
            IList fS3 = (IList)GetProp(itS3, "Fields");
            Assert(fS2.Count == 1 && (string)GetProp(fS2[0], "FieldName") == "ASM:共通図・統合候補 [S3]" && Equals(GetProp(fS2[0], "Status"), sWarning), "S2 merge field mismatch");
            Assert(fS3.Count == 1 && (string)GetProp(fS3[0], "FieldName") == "ASM:共通図・統合候補 [S2]" && Equals(GetProp(fS3[0], "Status"), sWarning), "S3 merge field mismatch");
        });

        // Test 3: Regressions for Cases 43, 48, 49, 50
        RunTest("T3_Regression_SharedMissingDupSolo", () =>
        {
            string sigK1 = Sig(Tuple.Create(@"D:\T\ks1.SLDPRT", "Default"), Tuple.Create(@"D:\T\stud.SLDPRT", "Default"));
            string sigK2 = Sig(Tuple.Create(@"D:\T\other.SLDPRT", "Default"));
            object idx = Activator.CreateInstance(tUnitIndex);
            MethodInfo mAdd = tUnitIndex.GetMethod("Add");
            object recK1 = NewUnitRec(40, "40", "4425-02-TI-K1", @"D:\T\4425-02-TI-K1.SLDASM", @"D:\T\4425-02-TI-K1.SLDDRW", "K1", "1.31", "1", sigK1);
            object recK2 = NewUnitRec(41, "41", "4425-02-TI-K2", @"D:\T\4425-02-TI-K2.SLDASM", @"D:\T\4425-02-TI-K2.SLDDRW", "K2", "1.30", "1", sigK2);
            object recK3 = NewUnitRec(42, "42", "4425-02-TI-K3", @"D:\T\4425-02-TI-K3.SLDASM", "", "K3", "1.31", "1", sigK1);
            mAdd.Invoke(idx, new[] { recK1 });
            mAdd.Invoke(idx, new[] { recK2 });
            mAdd.Invoke(idx, new[] { recK3 });

            // Case 43: Shared drawing K1 + K3 on K1.SLDDRW
            object sharedTable = Activator.CreateInstance(tTableInfo);
            SetProp(sharedTable, "Index", 1); SetProp(sharedTable, "RowCount", 3); SetProp(sharedTable, "ColumnCount", 3);
            AddCell(sharedTable, 0, 0, "合番", "合番"); AddCell(sharedTable, 0, 1, "重量", "重量"); AddCell(sharedTable, 0, 2, "数量", "数量");
            AddCell(sharedTable, 1, 0, "K1", "K1"); AddCell(sharedTable, 1, 1, "1.31", "1.31"); AddCell(sharedTable, 1, 2, "1", "1");
            AddCell(sharedTable, 2, 0, "K3", "K3"); AddCell(sharedTable, 2, 1, "1.31", "1.31"); AddCell(sharedTable, 2, 2, "1", "1");

            object item43 = NewItem(40, "40", "", "4425-02-TI-K1", @"D:\T\4425-02-TI-K1.SLDASM", @"D:\T\4425-02-TI-K1.SLDDRW");
            IDictionary cov43 = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            mEvalSummary.Invoke(null, new[] { item43, Activator.CreateInstance(tDisplayedData), sharedTable, recK1, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cov43, CreateList(tCoverage) });
            mFinalize.Invoke(null, new[] { item43, "Assembly" });
            IList list43 = CreateList(tItem); list43.Add(item43);
            mApplyAudits.Invoke(null, new object[] { list43, idx, cov43, null, null, null });
            Assert(Equals(GetProp(item43, "Status"), sOk), "Case 43 must be OK, got " + GetProp(item43, "Status"));
            IList fields43 = (IList)GetProp(item43, "Fields");
            foreach (object f in fields43)
                Assert(!((string)GetProp(f, "FieldName")).Contains("統合候補"), "Case 43 must not emit merge candidate");

            // Case 48: Missing sibling K3 warning
            object singleH4Table = Activator.CreateInstance(tTableInfo);
            SetProp(singleH4Table, "Index", 1); SetProp(singleH4Table, "RowCount", 2); SetProp(singleH4Table, "ColumnCount", 3);
            AddCell(singleH4Table, 0, 0, "合番", "合番"); AddCell(singleH4Table, 0, 1, "重量", "重量"); AddCell(singleH4Table, 0, 2, "数量", "数量");
            AddCell(singleH4Table, 1, 0, "K1", "K1"); AddCell(singleH4Table, 1, 1, "1.31", "1.31"); AddCell(singleH4Table, 1, 2, "1", "1");
            object item48 = NewItem(40, "40", "", "4425-02-TI-K1", @"D:\T\4425-02-TI-K1.SLDASM", @"D:\T\4425-02-TI-K1.SLDDRW");
            IDictionary cov48 = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            mEvalSummary.Invoke(null, new[] { item48, Activator.CreateInstance(tDisplayedData), singleH4Table, recK1, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cov48, null });
            mFinalize.Invoke(null, new[] { item48, "Assembly" });
            IList list48 = CreateList(tItem); list48.Add(item48);
            mApplyAudits.Invoke(null, new object[] { list48, idx, cov48, null, null, null });
            Assert(Equals(GetProp(item48, "Status"), sWarning), "Case 48 must be Warning");
            bool foundMissing = false;
            foreach (object f in (IList)GetProp(item48, "Fields"))
                if ((string)GetProp(f, "FieldName") == "ASM:共通図・漏れ [K3]") foundMissing = true;
            Assert(foundMissing, "Case 48 missing sibling field not found");

            // Case 49: Duplicate coverage across 2 drawings -> NG, no duplicate merge candidate
            object idx49 = Activator.CreateInstance(tUnitIndex);
            object recK3Sep = NewUnitRec(42, "42", "4425-02-TI-K3", @"D:\T\4425-02-TI-K3.SLDASM", @"D:\T\4425-02-TI-K3.SLDDRW", "K3", "1.31", "1", sigK1);
            mAdd.Invoke(idx49, new[] { recK1 }); mAdd.Invoke(idx49, new[] { recK3Sep });
            object item49A = NewItem(40, "40", "", "4425-02-TI-K1", @"D:\T\4425-02-TI-K1.SLDASM", @"D:\T\4425-02-TI-K1.SLDDRW");
            object item49B = NewItem(42, "42", "", "4425-02-TI-K3", @"D:\T\4425-02-TI-K3.SLDASM", @"D:\T\4425-02-TI-K3.SLDDRW");
            IDictionary cov49 = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            IList covList49 = CreateList(tCoverage);
            object c1 = Activator.CreateInstance(tCoverage); SetProp(c1, "Goban", "K3"); SetProp(c1, "GobanNormalized", "K3"); SetProp(c1, "SourceDrawingPath", @"D:\T\4425-02-TI-K1.SLDDRW");
            object c2 = Activator.CreateInstance(tCoverage); SetProp(c2, "Goban", "K3"); SetProp(c2, "GobanNormalized", "K3"); SetProp(c2, "SourceDrawingPath", @"D:\T\4425-02-TI-K3.SLDDRW");
            covList49.Add(c1); covList49.Add(c2); cov49["K3"] = covList49;
            IList list49 = CreateList(tItem); list49.Add(item49A); list49.Add(item49B);
            mApplyAudits.Invoke(null, new object[] { list49, idx49, cov49, null, null, null });
            Assert(Equals(GetProp(item49A, "Status"), sNg) && Equals(GetProp(item49B, "Status"), sNg), "Case 49 must be NG");
            foreach (object f in (IList)GetProp(item49A, "Fields"))
                Assert(!((string)GetProp(f, "FieldName")).Contains("統合候補"), "Case 49 must not add merge candidate when duplicate NG exists");

            // Case 50: Solo K2 -> OK, 3 legacy fields
            object singleK2Table = Activator.CreateInstance(tTableInfo);
            SetProp(singleK2Table, "Index", 1); SetProp(singleK2Table, "RowCount", 2); SetProp(singleK2Table, "ColumnCount", 3);
            AddCell(singleK2Table, 0, 0, "合番", "合番"); AddCell(singleK2Table, 0, 1, "重量", "重量"); AddCell(singleK2Table, 0, 2, "数量", "数量");
            AddCell(singleK2Table, 1, 0, "K2", "K2"); AddCell(singleK2Table, 1, 1, "1.30", "1.30"); AddCell(singleK2Table, 1, 2, "1", "1");
            object item50 = NewItem(41, "41", "", "4425-02-TI-K2", @"D:\T\4425-02-TI-K2.SLDASM", @"D:\T\4425-02-TI-K2.SLDDRW");
            IDictionary cov50 = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            mEvalSummary.Invoke(null, new[] { item50, Activator.CreateInstance(tDisplayedData), singleK2Table, recK2, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cov50, null });
            mFinalize.Invoke(null, new[] { item50, "Assembly" });
            IList list50 = CreateList(tItem); list50.Add(item50);
            mApplyAudits.Invoke(null, new object[] { list50, idx, cov50, null, null, null });
            Assert(Equals(GetProp(item50, "Status"), sOk) && ((IList)GetProp(item50, "Fields")).Count == 3, "Case 50 must be OK with 3 fields");
        });

        // Test 4: UI Assembly-only batch in DrawingBomCheckReviewForm (STA)
        RunTest("T4_ReviewForm_AssemblySharedAndMergeUI", () =>
        {
            object batch = Activator.CreateInstance(tBatch);
            SetProp(batch, "TotalSelected", 5);
            SetProp(batch, "ProcessedCount", 5);
            IList items = (IList)GetProp(batch, "Items");

            object itS1 = NewItem(30, "30", "", "4426-02-TI-S1", @"D:\Test\4426-02-TI-S1.SLDASM", @"D:\Test\4426-02-TI-S1.SLDDRW", "S1");
            ((IList)GetProp(itS1, "Fields")).Add(NewField("ASM:合番", "S1", "S1", "ASSEMBLY_TABLE_PROPERTY", sOk));

            object itS2 = NewItem(31, "31", "", "4426-02-TI-S2", @"D:\Test\4426-02-TI-S2.SLDASM", @"D:\Test\4426-02-TI-S2.SLDDRW", "S2");
            ((IList)GetProp(itS2, "Fields")).Add(NewField("ASM:合番一覧", "S2 / S3", "S2 / S3", "ASSEMBLY_SHARED_SUMMARY_TABLE", sOk));

            object itS3 = NewItem(32, "32", "", "4426-02-TI-S3", @"D:\Test\4426-02-TI-S3.SLDASM", @"D:\Test\4426-02-TI-S2.SLDDRW", "S3");
            SetProp(itS3, "IsSharedUnitConsumer", true);
            SetProp(itS3, "SharedDrawingBaseComponent", "4426-02-TI-S2");
            ((IList)GetProp(itS3, "Fields")).Add(NewField("ASM:共通図", "4426-02-TI-S2 (chung Component với 4426-02-TI-S3)", "4426-02-TI-S2.SLDDRW", "SHARED_UNIT_DRAWING", sOk));

            object itT1 = NewItem(38, "38", "", "4426-02-TI-T1", @"D:\Test\4426-02-TI-T1.SLDASM", @"D:\Test\4426-02-TI-T1.SLDDRW", "T1");
            SetProp(itT1, "Status", sWarning);
            ((IList)GetProp(itT1, "Fields")).Add(NewField("ASM:共通図・統合候補 [T2]", "T2 (4426-02-TI-T2)", "4426-02-TI-T2.SLDDRW (tách bản vẽ riêng)", "SHARED_UNIT_DRAWING_AUDIT", sWarning));

            object itT2 = NewItem(39, "39", "", "4426-02-TI-T2", @"D:\Test\4426-02-TI-T2.SLDASM", @"D:\Test\4426-02-TI-T2.SLDDRW", "T2");
            SetProp(itT2, "Status", sWarning);
            ((IList)GetProp(itT2, "Fields")).Add(NewField("ASM:共通図・統合候補 [T1]", "T1 (4426-02-TI-T1)", "4426-02-TI-T1.SLDDRW (tách bản vẽ riêng)", "SHARED_UNIT_DRAWING_AUDIT", sWarning));

            items.Add(itS1); items.Add(itS2); items.Add(itS3); items.Add(itT1); items.Add(itT2);

            using (Form form = (Form)Activator.CreateInstance(tReviewForm, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new object[] { batch, null }, null))
            {
                DataGridView grid = GetPrivateField<DataGridView>(form, "drawingItems");
                Label badge = GetPrivateField<Label>(form, "itemCountBadge");
                Label selTitle = GetPrivateField<Label>(form, "selectedDrawing");
                Label selSub = GetPrivateField<Label>(form, "selectedSubtext");

                Assert(grid.Columns[2].Visible == false, "Empty PartNumber column should be hidden; Visible=" + grid.Columns[2].Visible);
                Assert(badge.Text == "5 mục · 4 bản vẽ", "Expected '5 mục · 4 bản vẽ', got '" + badge.Text + "'");

                Assert(grid.Rows[0].Height == 38, "S1 row height expected 38, got " + grid.Rows[0].Height);
                Assert(grid.Rows[1].Height == 52, "S2 row height expected 52, got " + grid.Rows[1].Height);
                Assert(grid.Rows[2].Height == 52, "S3 row height expected 52, got " + grid.Rows[2].Height);

                string s2Text = Convert.ToString(grid.Rows[1].Cells[3].Value);
                string s3Text = Convert.ToString(grid.Rows[2].Cells[3].Value);
                string t1Text = Convert.ToString(grid.Rows[3].Cells[3].Value);
                Assert(s2Text.Contains("4426-02-TI-S2"), "S2 cell3=" + s2Text);
                Assert(s3Text.Contains("4426-02-TI-S3") && s3Text.Contains("4426-02-TI-S2.SLDDRW"), "S3 cell3=" + s3Text);
                Assert(t1Text.Contains("Trùng chi tiết với T2"), "T1 cell3=" + t1Text);

                grid.CurrentCell = grid.Rows[2].Cells[0];
                Application.DoEvents();
                Assert(selTitle.Text == "BOM 32   ·   4426-02-TI-S3", "selectedDrawing='" + selTitle.Text + "'");
                Assert(selSub.Text.Contains("Dùng chung bản vẽ: 4426-02-TI-S2.SLDDRW") && selSub.Text.Contains("S2, S3"),
                    "selectedSubtext='" + selSub.Text + "'");
            }
        });

        // Test 5: UI Part batch with PartNumber="P-01"
        RunTest("T5_ReviewForm_PartNumberVisible", () =>
        {
            object batch = Activator.CreateInstance(tBatch);
            SetProp(batch, "TotalSelected", 1);
            SetProp(batch, "ProcessedCount", 1);
            object itP1 = NewItem(0, "1", "P-01", "4331-03-TJ-h1-1", @"C:\Test\4331-03-TJ-h1-1.SLDPRT", @"C:\Test\4331-03-TJ-h1-1.SLDDRW");
            ((IList)GetProp(batch, "Items")).Add(itP1);

            using (Form form = (Form)Activator.CreateInstance(tReviewForm, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new object[] { batch, null }, null))
            {
                DataGridView grid = GetPrivateField<DataGridView>(form, "drawingItems");
                Label selTitle = GetPrivateField<Label>(form, "selectedDrawing");
                Label selSub = GetPrivateField<Label>(form, "selectedSubtext");

                Assert(grid.Columns[2].Visible == true, "PartNumber column must be visible for Parts");
                Assert(selTitle.Text == "P-01   ·   4331-03-TJ-h1-1", "selectedDrawing='" + selTitle.Text + "'");
                Assert(selSub.Text.Contains("Bản vẽ: 4331-03-TJ-h1-1.SLDDRW"), "selectedSubtext='" + selSub.Text + "'");
            }
        });

        // Test 6: ExcelDrawingCheckExporter.FormatReadableSource
        RunTest("T6_ExcelReadableSource", () =>
        {
            string s1 = (string)mFormatSource.Invoke(null, new object[] { "SHARED_UNIT_DRAWING" });
            string s2 = (string)mFormatSource.Invoke(null, new object[] { "SHARED_UNIT_DRAWING_AUDIT" });
            string s3 = (string)mFormatSource.Invoke(null, new object[] { "ASSEMBLY_SHARED_SUMMARY_TABLE" });
            Assert(!s1.Contains("SHARED_UNIT_DRAWING") && s1.Contains("共通図"), "s1=" + s1);
            Assert(!s2.Contains("SHARED_UNIT_DRAWING_AUDIT") && s2.Contains("共通図"), "s2=" + s2);
            Assert(!s3.Contains("ASSEMBLY_SHARED_SUMMARY_TABLE") && s3.Contains("合番"), "s3=" + s3);
        });

        // Test 7: BuildSharedUnitMergeGroups (SeparateDrawings, MissingRows, clean Q3+Q4 ignored)
        RunTest("T7_BuildSharedUnitMergeGroups", () =>
        {
            var partPairs = new[]
            {
                Tuple.Create(@"D:\P\Plate-S.SLDPRT", "Default"),
                Tuple.Create(@"D:\P\Plate-S.SLDPRT", "Default"),
                Tuple.Create(@"D:\P\Bracket-S.SLDPRT", "Default")
            };
            string sigS = Sig(partPairs);
            string sigH = Sig(Tuple.Create(@"D:\P\Plate-H.SLDPRT", "Default"));
            string sigQ = Sig(Tuple.Create(@"D:\P\Plate-Q.SLDPRT", "Default"));
            IList partCountsS = (IList)mBuildPartCounts.Invoke(null, new object[] { partPairs });

            object idx = Activator.CreateInstance(tUnitIndex);
            MethodInfo mAdd = tUnitIndex.GetMethod("Add");

            object recS3 = NewUnitRec(32, "32", "4426-02-TI-S3", @"D:\Test\4426-02-TI-S3.SLDASM", @"D:\Test\4426-02-TI-S3.SLDDRW", "S3", "1.5", "2", sigS);
            object recS2 = NewUnitRec(31, "31", "4426-02-TI-S2", @"D:\Test\4426-02-TI-S2.SLDASM", @"D:\Test\4426-02-TI-S2.SLDDRW", "S2", "1.5", "1", sigS);
            foreach (object pc in partCountsS) ((IList)GetProp(recS2, "ChildPartCounts")).Add(pc);

            object recH4 = NewUnitRec(10, "10", "4426-02-TI-H4", @"D:\Test\4426-02-TI-H4.SLDASM", @"D:\Test\4426-02-TI-H4.SLDDRW", "H4", "2.1", "1", sigH);
            object recH5 = NewUnitRec(11, "11", "4426-02-TI-H5", @"D:\Test\4426-02-TI-H5.SLDASM", "", "H5", "2.1", "1", sigH);

            object recQ3 = NewUnitRec(24, "24", "4426-02-TI-Q3", @"D:\Test\4426-02-TI-Q3.SLDASM", @"D:\Test\4426-02-TI-Q3.SLDDRW", "Q3", "3.0", "1", sigQ);
            object recQ4 = NewUnitRec(25, "25", "4426-02-TI-Q4", @"D:\Test\4426-02-TI-Q4.SLDASM", "", "Q4", "3.0", "1", sigQ);

            mAdd.Invoke(idx, new[] { recS3 }); mAdd.Invoke(idx, new[] { recS2 });
            mAdd.Invoke(idx, new[] { recH4 }); mAdd.Invoke(idx, new[] { recH5 });
            mAdd.Invoke(idx, new[] { recQ3 }); mAdd.Invoke(idx, new[] { recQ4 });

            IList items = CreateList(tItem);
            object itS3 = NewItem(32, "32", "", "4426-02-TI-S3", @"D:\Test\4426-02-TI-S3.SLDASM", @"D:\Test\4426-02-TI-S3.SLDDRW", "S3");
            object itS2 = NewItem(31, "31", "", "4426-02-TI-S2", @"D:\Test\4426-02-TI-S2.SLDASM", @"D:\Test\4426-02-TI-S2.SLDDRW", "S2");
            object itH4 = NewItem(10, "10", "", "4426-02-TI-H4", @"D:\Test\4426-02-TI-H4.SLDASM", @"D:\Test\4426-02-TI-H4.SLDDRW", "H4");
            object itH5 = NewItem(11, "11", "", "4426-02-TI-H5", @"D:\Test\4426-02-TI-H5.SLDASM", "", "H5");
            object itQ3 = NewItem(24, "24", "", "4426-02-TI-Q3", @"D:\Test\4426-02-TI-Q3.SLDASM", @"D:\Test\4426-02-TI-Q3.SLDDRW", "Q3");
            object itQ4 = NewItem(25, "25", "", "4426-02-TI-Q4", @"D:\Test\4426-02-TI-Q4.SLDASM", @"D:\Test\4426-02-TI-Q3.SLDDRW", "Q4");
            items.Add(itS3); items.Add(itS2); items.Add(itH4); items.Add(itH5); items.Add(itQ3); items.Add(itQ4);

            IDictionary cov = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            Action<string, string> addCov = (g, p) =>
            {
                IList cl = CreateList(tCoverage);
                object e = Activator.CreateInstance(tCoverage);
                SetProp(e, "Goban", g); SetProp(e, "GobanNormalized", g); SetProp(e, "SourceDrawingPath", p);
                cl.Add(e); cov[g] = cl;
            };
            addCov("H4", @"D:\Test\4426-02-TI-H4.SLDDRW");
            addCov("Q3", @"D:\Test\4426-02-TI-Q3.SLDDRW");
            addCov("Q4", @"D:\Test\4426-02-TI-Q3.SLDDRW");

            IList groups = (IList)mBuildGroups.Invoke(null, new object[] { items, idx, cov, null, null });
            Assert(groups.Count == 2, "Expected 2 actionable groups (S and H), got " + groups.Count);

            object sepGroup = null, missGroup = null;
            object kSep = Enum.Parse(tMergeKind, "SeparateDrawings");
            object kMiss = Enum.Parse(tMergeKind, "MissingOrOutdatedTableRows");
            foreach (object g in groups)
            {
                if (Equals(GetProp(g, "Kind"), kSep)) sepGroup = g;
                else if (Equals(GetProp(g, "Kind"), kMiss)) missGroup = g;
            }
            Assert(sepGroup != null && missGroup != null, "Missing expected group kinds");
            IList sepMembers = (IList)GetProp(sepGroup, "Members");
            Assert(sepMembers.Count == 2 && (string)GetProp(sepMembers[0], "Goban") == "S2" && (string)GetProp(sepMembers[1], "Goban") == "S3",
                "Members must be sorted by BOM order (S2 before S3)");
            Assert(((string)GetProp(sepGroup, "DefaultBaseDrawingPath")).EndsWith("4426-02-TI-S2.SLDDRW"), "Default base should be S2");
            Assert(((IList)GetProp(sepGroup, "SharedParts")).Count == 2, "Expected 2 shared part types");
        });

        // Test 8: StripLeadingFontTags, BuildBackupBakPath collision handling & MoveDrawingFileToBackupBak
        RunTest("T8_BackupBakAndFontStrip", () =>
        {
            Assert((string)mStripFont.Invoke(null, new object[] { "<FONT size=3><FONT color=1> S2 " }) == "S2", "StripLeadingFontTags failed");

            string tmpRoot = Path.Combine(Path.GetTempPath(), "CheckDrawingBackupTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);
            try
            {
                string src = Path.Combine(tmpRoot, "4426-02-TI-S3.SLDDRW");
                File.WriteAllText(src, "dummy-drw-1");
                string dest1 = (string)mMoveBackup.Invoke(null, new object[] { src });
                Assert(!File.Exists(src) && File.Exists(dest1), "First move failed");
                Assert(dest1.EndsWith(@"_Backup_DaGom\4426-02-TI-S3.SLDDRW.bak"), "Unexpected dest1=" + dest1);

                File.WriteAllText(src, "dummy-drw-2");
                string dest2 = (string)mMoveBackup.Invoke(null, new object[] { src });
                Assert(!File.Exists(src) && File.Exists(dest2) && File.Exists(dest1) && dest2 != dest1, "Collision check failed: dest2=" + dest2);
                Assert(dest2.EndsWith(".bak") && File.ReadAllText(dest1) == "dummy-drw-1", "Original backup must stay intact");
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        });

        // Test 9: ApplyMergeOutcomeToBatchResult (success + fail-closed UnmovedRedundantFiles)
        RunTest("T9_ApplyMergeOutcomeToBatchResult", () =>
        {
            Func<bool, object> runCase = (hasUnmoved) =>
            {
                object batch = Activator.CreateInstance(tBatch);
                SetProp(batch, "TotalSelected", 2); SetProp(batch, "ProcessedCount", 2);
                object itS2 = NewItem(31, "31", "", "4426-02-TI-S2", @"D:\T\4426-02-TI-S2.SLDASM", @"D:\T\4426-02-TI-S2.SLDDRW", "S2");
                ((IList)GetProp(itS2, "Fields")).Add(NewField("ASM:合番", "S2", "S2", "ASSEMBLY_TABLE_PROPERTY", sOk));
                ((IList)GetProp(itS2, "Fields")).Add(NewField("ASM:共通図・統合候補 [S3]", "S3", "S3.SLDDRW", "SHARED_UNIT_DRAWING_AUDIT", sWarning));
                SetProp(itS2, "Status", sWarning);

                object itS3 = NewItem(32, "32", "", "4426-02-TI-S3", @"D:\T\4426-02-TI-S3.SLDASM", @"D:\T\4426-02-TI-S3.SLDDRW", "S3");
                ((IList)GetProp(itS3, "Fields")).Add(NewField("ASM:共通図・統合候補 [S2]", "S2", "S2.SLDDRW", "SHARED_UNIT_DRAWING_AUDIT", sWarning));
                SetProp(itS3, "Status", sWarning);

                IList items = (IList)GetProp(batch, "Items");
                items.Add(itS2); items.Add(itS3);

                object grp = Activator.CreateInstance(tMergeGroup);
                SetProp(grp, "GroupId", "G1");
                SetProp(grp, "DefaultBaseDrawingPath", @"D:\T\4426-02-TI-S2.SLDDRW");
                object m2 = Activator.CreateInstance(tMergeMember);
                SetProp(m2, "BomRowIndex", 31); SetProp(m2, "BomItemNumber", "31"); SetProp(m2, "ComponentName", "4426-02-TI-S2");
                SetProp(m2, "AssemblyPath", @"D:\T\4426-02-TI-S2.SLDASM"); SetProp(m2, "DrawingPath", @"D:\T\4426-02-TI-S2.SLDDRW");
                SetProp(m2, "Goban", "S2"); SetProp(m2, "Weight", "1.5"); SetProp(m2, "BomQuantity", "1");
                object m3 = Activator.CreateInstance(tMergeMember);
                SetProp(m3, "BomRowIndex", 32); SetProp(m3, "BomItemNumber", "32"); SetProp(m3, "ComponentName", "4426-02-TI-S3");
                SetProp(m3, "AssemblyPath", @"D:\T\4426-02-TI-S3.SLDASM"); SetProp(m3, "DrawingPath", @"D:\T\4426-02-TI-S3.SLDDRW");
                SetProp(m3, "Goban", "S3"); SetProp(m3, "Weight", "1.5"); SetProp(m3, "BomQuantity", "2");
                ((IList)GetProp(grp, "Members")).Add(m2); ((IList)GetProp(grp, "Members")).Add(m3);
                ((IList)GetProp(batch, "SharedMergeGroups")).Add(grp);

                object outcome = Activator.CreateInstance(tMergeOutcome);
                SetProp(outcome, "Group", grp);
                SetProp(outcome, "BaseDrawingPath", @"D:\T\4426-02-TI-S2.SLDDRW");
                SetProp(outcome, "BaseComponentName", "4426-02-TI-S2");
                SetProp(outcome, "TableUpdated", true);
                SetProp(outcome, "BaseDrawingSaved", true);
                SetProp(outcome, "AppliedWeightText", "1.5");
                if (hasUnmoved)
                    ((IList)GetProp(outcome, "UnmovedRedundantFiles")).Add(@"D:\T\4426-02-TI-S3.SLDDRW");

                mApplyOutcome.Invoke(null, new[] { batch, outcome });
                return batch;
            };

            object cleanBatch = runCase(false);
            IList cleanItems = (IList)GetProp(cleanBatch, "Items");
            Assert(Equals(GetProp(cleanItems[0], "Status"), sOk), "Merged S2 must become OK");
            Assert(Equals(GetProp(cleanItems[1], "Status"), sOk), "Merged S3 must become OK");
            Assert(((string)GetProp(cleanItems[1], "DrawingPath")).EndsWith("4426-02-TI-S2.SLDDRW"), "S3 DrawingPath must point to S2");
            Assert((bool)GetProp(cleanItems[1], "IsSharedUnitConsumer"), "S3 IsSharedUnitConsumer must be true");
            Assert(((IList)GetProp(cleanBatch, "SharedMergeGroups")).Count == 0, "Resolved group must be removed");

            object dirtyBatch = runCase(true);
            IList dirtyItems = (IList)GetProp(dirtyBatch, "Items");
            Assert(Equals(GetProp(dirtyItems[1], "Status"), sWarning), "Unmoved redundant file must leave S3 as Warning");
            Assert(((IList)GetProp(dirtyBatch, "SharedMergeGroups")).Count == 1, "Unmoved redundant file must retain group");
        });

        // Test 10: SharedUnitDrawingMergeDialog UI (side-by-side grids, base switching & BOM quantity priority)
        RunTest("T10_SharedUnitDrawingMergeDialog_UI", () =>
        {
            object grp = Activator.CreateInstance(tMergeGroup);
            SetProp(grp, "GroupId", "G1");
            SetProp(grp, "Kind", Enum.Parse(tMergeKind, "SeparateDrawings"));
            SetProp(grp, "DefaultBaseDrawingPath", @"D:\Test\4426-02-TI-S2.SLDDRW");

            object m2 = Activator.CreateInstance(tMergeMember);
            SetProp(m2, "BomRowIndex", 31); SetProp(m2, "BomItemNumber", "31"); SetProp(m2, "ComponentName", "4426-02-TI-S2");
            SetProp(m2, "AssemblyPath", @"D:\Test\4426-02-TI-S2.SLDASM"); SetProp(m2, "DrawingPath", @"D:\Test\4426-02-TI-S2.SLDDRW");
            SetProp(m2, "Goban", "S2"); SetProp(m2, "Weight", "1.5"); SetProp(m2, "BomQuantity", "1"); SetProp(m2, "PropertyQuantity", "1");
            object m3 = Activator.CreateInstance(tMergeMember);
            SetProp(m3, "BomRowIndex", 32); SetProp(m3, "BomItemNumber", "32"); SetProp(m3, "ComponentName", "4426-02-TI-S3");
            SetProp(m3, "AssemblyPath", @"D:\Test\4426-02-TI-S3.SLDASM"); SetProp(m3, "DrawingPath", @"D:\Test\4426-02-TI-S3.SLDDRW");
            SetProp(m3, "Goban", "S3"); SetProp(m3, "Weight", "1.5"); SetProp(m3, "BomQuantity", "2"); SetProp(m3, "PropertyQuantity", "1");
            ((IList)GetProp(grp, "Members")).Add(m2); ((IList)GetProp(grp, "Members")).Add(m3);

            object p1 = Activator.CreateInstance(tPartCount);
            SetProp(p1, "FileName", "Plate-S.SLDPRT"); SetProp(p1, "Configuration", "Default"); SetProp(p1, "Count", 2);
            ((IList)GetProp(grp, "SharedParts")).Add(p1);

            IList groupList = CreateList(tMergeGroup);
            groupList.Add(grp);

            using (Form dlg = (Form)Activator.CreateInstance(tMergeDialog, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new object[] { groupList, null }, null))
            {
                dlg.StartPosition = FormStartPosition.Manual;
                dlg.Location = new Point(-32000, -32000);
                dlg.ShowInTaskbar = false;
                dlg.Show();

                DataGridView gGrid = GetPrivateField<DataGridView>(dlg, "groupGrid");
                DataGridView mGrid = GetPrivateField<DataGridView>(dlg, "memberGrid");
                DataGridView pGrid = GetPrivateField<DataGridView>(dlg, "partsGrid");
                DataGridView pvGrid = GetPrivateField<DataGridView>(dlg, "previewTableGrid");
                ComboBox cbo = GetPrivateField<ComboBox>(dlg, "cboBaseDrawing");
                Button confirmBtn = GetPrivateField<Button>(dlg, "btnConfirmMerge");

                Assert(gGrid.Rows.Count == 1, "groupGrid count");
                Assert(mGrid.Rows.Count == 2, "memberGrid count");
                Assert(pGrid.Rows.Count == 1 && Convert.ToString(pGrid.Rows[0].Cells[0].Value) == "Plate-S.SLDPRT", "partsGrid mismatch");
                Assert(pvGrid.Rows.Count == 2 && Convert.ToString(pvGrid.Rows[1].Cells[2].Value) == "2", "BOM quantity 2 expected in preview");
                Assert(cbo.Items.Count == 2 && cbo.SelectedIndex == 0, "Expected 2 base drawing options with S2 selected");

                cbo.SelectedIndex = 1;
                Application.DoEvents();
                Assert(Convert.ToString(mGrid.Rows[1].Cells[7].Value).Contains("Gốc") || Convert.ToString(mGrid.Rows[1].Cells[7].Value).Contains("gốc"),
                    "Switching base to S3 should mark S3 as base row; got " + mGrid.Rows[1].Cells[7].Value);

                confirmBtn.PerformClick();
                IList reqs = (IList)GetProp(dlg, "SelectedRequests");
                Assert(reqs.Count == 1 && ((string)GetProp(reqs[0], "SelectedBaseDrawingPath")).EndsWith("4426-02-TI-S3.SLDDRW"),
                    "SelectedRequests should carry S3 drawing path");
            }
        });

        // Test 11: DrawingBomCheckReviewForm polish + merge button + BOM column width + shared field column header
        RunTest("T11_ReviewForm_PolishAndMergeButton", () =>
        {
            object batch = Activator.CreateInstance(tBatch);
            SetProp(batch, "TotalSelected", 2); SetProp(batch, "ProcessedCount", 2);
            object itR1 = NewItem(26, "26", "", "4426-02-TI-R1", @"D:\Test\4426-02-TI-R1.SLDASM", @"D:\Test\4426-02-TI-R1.SLDDRW", "R1");
            ((IList)GetProp(itR1, "Fields")).Add(NewField("ASM:合番 [R1]", "R1", "R1", "ASSEMBLY_TABLE_PROPERTY", sOk));
            object itR2 = NewItem(27, "27", "", "4426-02-TI-R2", @"D:\Test\4426-02-TI-R2.SLDASM", @"D:\Test\4426-02-TI-R1.SLDDRW", "R2");
            SetProp(itR2, "IsSharedUnitConsumer", true);
            ((IList)GetProp(itR2, "Fields")).Add(NewField("ASM:共通図", "R1", "4426-02-TI-R1.SLDDRW", "SHARED_UNIT_DRAWING", sOk));
            ((IList)GetProp(batch, "Items")).Add(itR1);
            ((IList)GetProp(batch, "Items")).Add(itR2);

            object grp = Activator.CreateInstance(tMergeGroup);
            SetProp(grp, "GroupId", "G1"); SetProp(grp, "DefaultBaseDrawingPath", @"D:\Test\4426-02-TI-R1.SLDDRW");
            object m1 = Activator.CreateInstance(tMergeMember); SetProp(m1, "BomRowIndex", 26); SetProp(m1, "ComponentName", "R1"); SetProp(m1, "DrawingPath", @"D:\Test\4426-02-TI-R1.SLDDRW"); SetProp(m1, "Goban", "R1"); SetProp(m1, "BomQuantity", "1");
            object m2 = Activator.CreateInstance(tMergeMember); SetProp(m2, "BomRowIndex", 27); SetProp(m2, "ComponentName", "R2"); SetProp(m2, "Goban", "R2"); SetProp(m2, "BomQuantity", "1");
            ((IList)GetProp(grp, "Members")).Add(m1); ((IList)GetProp(grp, "Members")).Add(m2);
            ((IList)GetProp(batch, "SharedMergeGroups")).Add(grp);

            MethodInfo mMakeFunc = typeof(CheckDrawingSharedUnitTests).GetMethod("CreateNullMergeFunc", BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(tMergeReq, tMergeSummary);
            object mergeDelegate = mMakeFunc.Invoke(null, null);

            using (Form form = (Form)Activator.CreateInstance(tReviewForm, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new object[] { batch, null, mergeDelegate, null }, null))
            {
                FieldInfo fAuto = tReviewForm.GetField("autoMergePrompted", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fAuto != null) fAuto.SetValue(form, true);
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-32000, -32000);
                form.ShowInTaskbar = false;
                form.Show();

                DataGridView itemsGrid = GetPrivateField<DataGridView>(form, "drawingItems");
                DataGridView fieldsGrid = GetPrivateField<DataGridView>(form, "drawingFields");
                Button mergeBtn = GetPrivateField<Button>(form, "mergeSharedButton");

                Assert(itemsGrid.Columns[1].Width >= 68, "BOM column width must be >= 68, got " + itemsGrid.Columns[1].Width);
                Assert(mergeBtn.Visible && mergeBtn.Text.Contains("(1)"), "mergeSharedButton expected visible with (1); visible=" + mergeBtn.Visible + " text=" + mergeBtn.Text);
                Assert(fieldsGrid.Columns[3].HeaderText == "Trên bản vẽ", "R1 header expected 'Trên bản vẽ', got '" + fieldsGrid.Columns[3].HeaderText + "'");

                itemsGrid.CurrentCell = itemsGrid.Rows[1].Cells[0];
                Application.DoEvents();
                Assert(fieldsGrid.Columns[3].HeaderText == "Trên bản vẽ chung (4426-02-TI-R1.SLDDRW)",
                    "R2 shared consumer header mismatch: '" + fieldsGrid.Columns[3].HeaderText + "'");
            }
        });

        // Test 12: FormatWeightMatchingTemplate
        RunTest("T12_FormatWeightMatchingTemplate", () =>
        {
            Func<string, string, string> fmt = (raw, tpl) => (string)mFormatWeight.Invoke(null, new object[] { raw, tpl });
            Assert(fmt("5.86", "5.9(kg)") == "5.9(kg)", "5.86 -> 5.9(kg) failed: " + fmt("5.86", "5.9(kg)"));
            Assert(fmt("6.24", "5.9(kg)") == "6.2(kg)", "6.24 -> 5.9(kg) failed: " + fmt("6.24", "5.9(kg)"));
            Assert(fmt("1.29", "1.30") == "1.29", "1.29 -> 1.30 failed: " + fmt("1.29", "1.30"));
            Assert(fmt("", "5.9(kg)") == "5.9(kg)", "empty -> template failed: " + fmt("", "5.9(kg)"));
        });

        // Test 13: ApplyDirectTableEditToBatchResult (add Q4 -> OK; remove Q4 -> Q3 single-row OK & Q4 Warning)
        RunTest("T13_ApplyDirectTableEditToBatchResult", () =>
        {
            object batch = Activator.CreateInstance(tBatch);
            SetProp(batch, "TotalSelected", 2); SetProp(batch, "ProcessedCount", 2);
            object itQ3 = NewItem(24, "24", "", "4426-02-TI-Q3", @"D:\T\4426-02-TI-Q3.SLDASM", @"D:\T\4426-02-TI-Q3.SLDDRW", "Q3");
            ((IList)GetProp(itQ3, "Fields")).Add(NewField("ASM:合番", "Q3", "Q3", "ASSEMBLY_TABLE_PROPERTY", sOk));
            object itQ4 = NewItem(25, "25", "", "4426-02-TI-Q4", @"D:\T\4426-02-TI-Q4.SLDASM", "", "Q4");
            ((IList)GetProp(itQ4, "Fields")).Add(NewField("Drawing", "", "", "MANUAL_OR_STATIC", sWarning));
            SetProp(itQ4, "Status", sWarning);
            ((IList)GetProp(batch, "Items")).Add(itQ3);
            ((IList)GetProp(batch, "Items")).Add(itQ4);

            object mQ3 = Activator.CreateInstance(tMergeMember);
            SetProp(mQ3, "BomRowIndex", 24); SetProp(mQ3, "ComponentName", "4426-02-TI-Q3"); SetProp(mQ3, "AssemblyPath", @"D:\T\4426-02-TI-Q3.SLDASM");
            SetProp(mQ3, "DrawingPath", @"D:\T\4426-02-TI-Q3.SLDDRW"); SetProp(mQ3, "Goban", "Q3"); SetProp(mQ3, "Weight", "5.86"); SetProp(mQ3, "BomQuantity", "1");
            object mQ4 = Activator.CreateInstance(tMergeMember);
            SetProp(mQ4, "BomRowIndex", 25); SetProp(mQ4, "ComponentName", "4426-02-TI-Q4"); SetProp(mQ4, "AssemblyPath", @"D:\T\4426-02-TI-Q4.SLDASM");
            SetProp(mQ4, "Goban", "Q4"); SetProp(mQ4, "Weight", "5.86"); SetProp(mQ4, "BomQuantity", "2");

            // Step A: add Q4
            object reqAdd = Activator.CreateInstance(tDirectEditReq);
            SetProp(reqAdd, "TargetDrawingPath", @"D:\T\4426-02-TI-Q3.SLDDRW"); SetProp(reqAdd, "BaseComponentName", "4426-02-TI-Q3"); SetProp(reqAdd, "BaseGoban", "Q3");
            object r1 = Activator.CreateInstance(tRowInput); SetProp(r1, "Goban", "Q3"); SetProp(r1, "WeightText", "5.9(kg)"); SetProp(r1, "QuantityText", "1"); SetProp(r1, "IsBaseRow", true); SetProp(r1, "SourceMember", mQ3);
            object r2 = Activator.CreateInstance(tRowInput); SetProp(r2, "Goban", "Q4"); SetProp(r2, "WeightText", "5.9(kg)"); SetProp(r2, "QuantityText", "2"); SetProp(r2, "IsBaseRow", false); SetProp(r2, "SourceMember", mQ4);
            ((IList)GetProp(reqAdd, "Rows")).Add(r1); ((IList)GetProp(reqAdd, "Rows")).Add(r2);

            object outAdd = Activator.CreateInstance(tDirectEditOutcome);
            SetProp(outAdd, "TargetDrawingPath", @"D:\T\4426-02-TI-Q3.SLDDRW"); SetProp(outAdd, "TableUpdated", true); SetProp(outAdd, "Saved", true); SetProp(outAdd, "AppliedBaseWeightText", "5.9(kg)");

            mApplyDirectEdit.Invoke(null, new[] { batch, reqAdd, outAdd });
            Assert(Equals(GetProp(itQ3, "Status"), sOk) && Equals(GetProp(itQ4, "Status"), sOk), "Both Q3 and Q4 must be OK after adding Q4");
            Assert((bool)GetProp(itQ4, "IsSharedUnitConsumer") && ((string)GetProp(itQ4, "DrawingPath")).EndsWith("4426-02-TI-Q3.SLDDRW"), "Q4 must consume Q3 drawing");

            // Step B: remove Q4 -> Q3 back to single row OK, Q4 Warning
            object reqRem = Activator.CreateInstance(tDirectEditReq);
            SetProp(reqRem, "TargetDrawingPath", @"D:\T\4426-02-TI-Q3.SLDDRW"); SetProp(reqRem, "BaseComponentName", "4426-02-TI-Q3"); SetProp(reqRem, "BaseGoban", "Q3");
            ((IList)GetProp(reqRem, "Rows")).Add(r1);
            mApplyDirectEdit.Invoke(null, new[] { batch, reqRem, outAdd });
            Assert(Equals(GetProp(itQ3, "Status"), sOk), "Q3 single row must remain OK");
            Assert(Equals(GetProp(itQ4, "Status"), sWarning), "Removed consumer Q4 must become Warning");
            bool hasSingleAiban = false;
            foreach (object f in (IList)GetProp(itQ3, "Fields"))
                if ((string)GetProp(f, "FieldName") == "ASM:合番") hasSingleAiban = true;
            Assert(hasSingleAiban, "Single-row Q3 must restore ASM:合番 field");
        });

        // Test 14: DrawingAibanTableEditorDialog & editAibanButton visibility on clean OK Assembly vs hidden on Part
        RunTest("T14_DirectEditorDialog_And_Button", () =>
        {
            object batch = Activator.CreateInstance(tBatch);
            SetProp(batch, "TotalSelected", 2); SetProp(batch, "ProcessedCount", 2);
            object itQ3 = NewItem(24, "24", "", "4426-02-TI-Q3", @"D:\T\4426-02-TI-Q3.SLDASM", @"D:\T\4426-02-TI-Q3.SLDDRW", "Q3");
            ((IList)GetProp(itQ3, "Fields")).Add(NewField("ASM:合番 [Q3]", "Q3", "Q3", "ASSEMBLY_TABLE_PROPERTY", sOk));
            object itPart = NewItem(1, "1", "P-01", "4426-04-TI-P1", @"D:\T\4426-04-TI-P1.SLDPRT", @"D:\T\4426-04-TI-P1.SLDDRW");
            ((IList)GetProp(itPart, "Fields")).Add(NewField("材質", "Cu", "Cu", "MANUAL_OR_STATIC", sOk));
            ((IList)GetProp(batch, "Items")).Add(itQ3);
            ((IList)GetProp(batch, "Items")).Add(itPart);

            object mergeDel = typeof(CheckDrawingSharedUnitTests).GetMethod("CreateNullMergeFunc", BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(tMergeReq, tMergeSummary).Invoke(null, null);
            object readDel = typeof(CheckDrawingSharedUnitTests).GetMethod("CreateNullFunc", BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(typeof(string), tTableSnapshot).Invoke(null, null);
            object editDel = typeof(CheckDrawingSharedUnitTests).GetMethod("CreateNullFunc", BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(tDirectEditReq, tDirectEditOutcome).Invoke(null, null);

            using (Form form = (Form)Activator.CreateInstance(tReviewForm, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null,
                new object[] { batch, null, mergeDel, null, readDel, editDel }, null))
            {
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-32000, -32000);
                form.ShowInTaskbar = false;
                form.Show();

                DataGridView itemsGrid = GetPrivateField<DataGridView>(form, "drawingItems");
                Button editBtn = GetPrivateField<Button>(form, "editAibanButton");
                Button mergeBtn = GetPrivateField<Button>(form, "mergeSharedButton");

                Assert(!mergeBtn.Visible, "mergeSharedButton should be hidden when 0 merge groups (all OK)");
                Assert(editBtn.Visible && editBtn.Enabled, "editAibanButton MUST be visible & enabled on OK Assembly item");

                itemsGrid.CurrentCell = itemsGrid.Rows[1].Cells[0];
                Application.DoEvents();
                Assert(!editBtn.Visible, "editAibanButton must be hidden on Part (.SLDPRT) item");
            }

            // Now test DrawingAibanTableEditorDialog directly
            string sigQ3 = Sig(Tuple.Create(@"D:\P\Q3-ks1.SLDPRT", "Default"));
            string sigOther = Sig(Tuple.Create(@"D:\P\Q5-ks1.SLDPRT", "Default"));
            Func<string, string, string, string, string, string, string, object> mkMem = (bom, comp, asm, drw, gob, w, qty) =>
            {
                object m = Activator.CreateInstance(tMergeMember);
                SetProp(m, "BomItemNumber", bom); SetProp(m, "ComponentName", comp); SetProp(m, "AssemblyPath", asm);
                SetProp(m, "DrawingPath", drw); SetProp(m, "Goban", gob); SetProp(m, "Weight", w); SetProp(m, "BomQuantity", qty);
                SetProp(m, "ComponentSignature", (gob == "Q3" || gob == "Q4") ? sigQ3 : sigOther);
                return m;
            };
            IList catalog = CreateList(tMergeMember);
            catalog.Add(mkMem("23", "4426-02-TI-Q1", @"D:\T\Q1.SLDASM", @"D:\T\Q1.SLDDRW", "Q1", "4.10", "1"));
            catalog.Add(mkMem("24", "4426-02-TI-Q3", @"D:\T\Q3.SLDASM", @"D:\T\Q3.SLDDRW", "Q3", "5.86", "1"));
            catalog.Add(mkMem("25", "4426-02-TI-Q4", @"D:\T\Q4.SLDASM", "", "Q4", "5.86", "2"));
            catalog.Add(mkMem("26", "4426-02-TI-Q5", @"D:\T\Q5.SLDASM", @"D:\T\Q5.SLDDRW", "Q5", "6.24", "4"));

            object snap = Activator.CreateInstance(tTableSnapshot);
            SetProp(snap, "DrawingPath", @"D:\T\Q3.SLDDRW"); SetProp(snap, "SourceWeightText", "5.9(kg)");
            object sr0 = Activator.CreateInstance(tRowInput);
            SetProp(sr0, "Goban", "Q3"); SetProp(sr0, "WeightText", "5.9(kg)"); SetProp(sr0, "QuantityText", "1"); SetProp(sr0, "IsBaseRow", true);
            ((IList)GetProp(snap, "Rows")).Add(sr0);

            using (Form dlg = (Form)Activator.CreateInstance(tTableEditorDialog, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null,
                new object[] { @"D:\T\Q3.SLDDRW", "4426-02-TI-Q3", "Q3", sigQ3, snap, catalog, null }, null))
            {
                dlg.StartPosition = FormStartPosition.Manual;
                dlg.Location = new Point(-32000, -32000);
                dlg.ShowInTaskbar = false;
                dlg.Show();

                DataGridView bGrid = GetPrivateField<DataGridView>(dlg, "bomGrid");
                DataGridView tGrid = GetPrivateField<DataGridView>(dlg, "tableRowsGrid");
                Button saveBtn = GetPrivateField<Button>(dlg, "btnSave");

                Assert(bGrid.Rows.Count == 4, "bomGrid rows expected 4");
                Assert(Convert.ToString(bGrid.Rows[0].Cells[3].Value) == "Q3", "Base row Q3 must sort first");
                Assert(Convert.ToString(bGrid.Rows[1].Cells[3].Value) == "Q4" &&
                    Convert.ToBoolean(bGrid.Rows[1].Cells[0].Value) &&
                    Convert.ToString(bGrid.Rows[1].Cells[6].Value) == "Tự điền · Property",
                    "Q4 Same3D must auto-check as 'Tự điền · Property'; got checked=" + bGrid.Rows[1].Cells[0].Value + "/" + bGrid.Rows[1].Cells[6].Value);
                Assert(tGrid.Rows.Count == 2, "Expected Q4 auto-filled into tableRowsGrid (2 rows), got " + tGrid.Rows.Count);

                // Check Q5 in addition to auto-filled Q4
                bGrid.Rows[3].Cells[0].Value = true;
                Application.DoEvents();

                Assert(tGrid.Rows.Count == 3, "Expected 3 rows in tableRowsGrid, got " + tGrid.Rows.Count);
                Assert(Convert.ToString(tGrid.Rows[1].Cells[1].Value) == "5.9(kg)" && Convert.ToString(tGrid.Rows[1].Cells[2].Value) == "2",
                    "Q4 row mismatch: " + tGrid.Rows[1].Cells[1].Value + " / " + tGrid.Rows[1].Cells[2].Value);
                Assert(Convert.ToString(tGrid.Rows[2].Cells[1].Value) == "6.2(kg)" && Convert.ToString(tGrid.Rows[2].Cells[2].Value) == "4",
                    "Q5 row mismatch: " + tGrid.Rows[2].Cells[1].Value + " / " + tGrid.Rows[2].Cells[2].Value);

                saveBtn.PerformClick();
                object resReq = GetProp(dlg, "ResultRequest");
                Assert(resReq != null && ((IList)GetProp(resReq, "Rows")).Count == 3, "ResultRequest must have 3 rows");
            }
        });

        // Test 15: ParseGobanPropertyEntries across multi-line, 枚, slash, space-separated pairs & placeholders
        RunTest("T15_ParseGobanPropertyEntries", () =>
        {
            Func<string, IList> parse = raw => (IList)mParseGobanProps.Invoke(null, new object[] { raw });

            IList r12 = parse("R1 : 1\r\nR2 : 1");
            Assert(r12.Count == 2, "R1/R2 count=" + r12.Count);
            Assert((string)GetProp(r12[0], "Goban") == "R1" && (string)GetProp(r12[0], "QuantityText") == "1", "R1 mismatch");
            Assert((string)GetProp(r12[1], "Goban") == "R2" && (string)GetProp(r12[1], "QuantityText") == "1", "R2 mismatch");

            IList q34 = parse("Q3 : 1\nQ4 : 2枚");
            Assert(q34.Count == 2 && (string)GetProp(q34[1], "Goban") == "Q4" && (string)GetProp(q34[1], "QuantityText") == "2", "Q4 2枚 failed");

            IList s23 = parse("S2 / S3");
            Assert(s23.Count == 2 && (string)GetProp(s23[0], "Goban") == "S2" && (string)GetProp(s23[1], "Goban") == "S3", "S2/S3 failed");

            IList ab = parse("A1:1 B1:2");
            Assert(ab.Count == 2 && (string)GetProp(ab[0], "Goban") == "A1" && (string)GetProp(ab[1], "Goban") == "B1" && (string)GetProp(ab[1], "QuantityText") == "2", "A1:1 B1:2 failed");

            IList filtered = parse("-\r\n—\r\nなし\r\n単品搬入\r\n  \r\nR1 : 1\r\nr1 : 2");
            Assert(filtered.Count == 1 && (string)GetProp(filtered[0], "Goban") == "R1", "Placeholders/dups must be filtered; count=" + filtered.Count);
        });

        // Test 16: IntersectChildPartGobanProperties
        RunTest("T16_IntersectChildPartGobanProperties", () =>
        {
            // Single part
            IList single = (IList)mIntersectChildGobans.Invoke(null, new object[]
            {
                new[] { Tuple.Create("4426-04-TI-R1-ks1.SLDPRT", 1, "R1 : 1\r\nR2 : 1") }
            });
            Assert(single.Count == 2 && (string)GetProp(single[1], "Goban") == "R2" && (string)GetProp(single[1], "QuantityText") == "1", "Single part failed");

            // Multi-part intersection + count=2 divisor + empty-property stud ignored
            IList multi = (IList)mIntersectChildGobans.Invoke(null, new object[]
            {
                new[]
                {
                    Tuple.Create("Bracket.SLDPRT", 2, "R1 : 2\r\nR2 : 4\r\nX9 : 2"),
                    Tuple.Create("Plate.SLDPRT", 1, "R1 : 1\r\nR2 : 2"),
                    Tuple.Create("Stud-M6.SLDPRT", 4, "")
                }
            });
            Assert(multi.Count == 2, "Expected intersection of R1 & R2 (excluding X9, ignoring empty stud); got " + multi.Count);
            Assert((string)GetProp(multi[0], "Goban") == "R1" && (string)GetProp(multi[0], "QuantityText") == "1", "Intersect R1 qty mismatch");
            Assert((string)GetProp(multi[1], "Goban") == "R2" && (string)GetProp(multi[1], "QuantityText") == "2", "Intersect R2 qty mismatch");

            // Divisor alone when no instanceCount==1 part defines it
            IList divOnly = (IList)mIntersectChildGobans.Invoke(null, new object[]
            {
                new[] { Tuple.Create("SymBracket.SLDPRT", 2, "R1 : 2\r\nR2 : 6") }
            });
            Assert(divOnly.Count == 2 && (string)GetProp(divOnly[1], "QuantityText") == "3", "Expected 6 / 2 = 3; got " + GetProp(divOnly[1], "QuantityText"));
        });

        // Test 17: DrawingAibanTableEditorDialog auto-fills missing Same3D R2 and allows unchecking cleanly
        RunTest("T17_DialogAutofill_Same3D_And_Uncheck", () =>
        {
            string sigR = Sig(Tuple.Create(@"D:\P\4426-04-TI-R1-ks1.SLDPRT", "Default"));
            IList catalog = CreateList(tMergeMember);
            object mR1 = Activator.CreateInstance(tMergeMember);
            SetProp(mR1, "BomItemNumber", "26"); SetProp(mR1, "ComponentName", "4426-02-TI-R1");
            SetProp(mR1, "DrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW"); SetProp(mR1, "Goban", "R1"); SetProp(mR1, "Weight", "3.57"); SetProp(mR1, "BomQuantity", "1");
            SetProp(mR1, "ComponentSignature", sigR);
            object mR2 = Activator.CreateInstance(tMergeMember);
            SetProp(mR2, "BomItemNumber", "27"); SetProp(mR2, "ComponentName", "4426-02-TI-R2");
            SetProp(mR2, "Goban", "R2"); SetProp(mR2, "Weight", "3.57"); SetProp(mR2, "BomQuantity", "1");
            SetProp(mR2, "ComponentSignature", sigR);
            catalog.Add(mR1); catalog.Add(mR2);

            object snap = Activator.CreateInstance(tTableSnapshot);
            SetProp(snap, "DrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW"); SetProp(snap, "SourceWeightText", "3.6(kg)");
            object sr0 = Activator.CreateInstance(tRowInput);
            SetProp(sr0, "Goban", "R1"); SetProp(sr0, "WeightText", "3.6(kg)"); SetProp(sr0, "QuantityText", "1"); SetProp(sr0, "IsBaseRow", true);
            ((IList)GetProp(snap, "Rows")).Add(sr0);

            using (Form dlg = (Form)Activator.CreateInstance(tTableEditorDialog, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null,
                new object[] { @"D:\T\4426-02-TI-R1.SLDDRW", "4426-02-TI-R1", "R1", sigR, snap, catalog, null }, null))
            {
                dlg.StartPosition = FormStartPosition.Manual;
                dlg.Location = new Point(-32000, -32000);
                dlg.ShowInTaskbar = false;
                dlg.Show();

                DataGridView bGrid = GetPrivateField<DataGridView>(dlg, "bomGrid");
                DataGridView tGrid = GetPrivateField<DataGridView>(dlg, "tableRowsGrid");
                Label lblCnt = GetPrivateField<Label>(dlg, "lblTableCount");
                Label lblNote = GetPrivateField<Label>(dlg, "lblFooterNote");
                Button saveBtn = GetPrivateField<Button>(dlg, "btnSave");

                // Zero clicks yet -> R2 already ticked and added
                Assert(tGrid.Rows.Count == 2 && Convert.ToString(tGrid.Rows[1].Cells[0].Value) == "R2", "Expected auto-filled R2 in tableRowsGrid");
                Assert(lblCnt.Text.Contains("+1 Property"), "lblTableCount expected '+1 Property', got " + lblCnt.Text);
                Assert(lblNote.Text.Contains("Property"), "lblFooterNote should mention auto-fill: " + lblNote.Text);

                // Uncheck R2 -> drops cleanly to 1 row
                bGrid.Rows[1].Cells[0].Value = false;
                Application.DoEvents();
                Assert(tGrid.Rows.Count == 1, "Unchecking R2 must leave only R1, got " + tGrid.Rows.Count);
                Assert(lblCnt.Text == "1 dòng", "lblTableCount after uncheck expected '1 dòng', got " + lblCnt.Text);

                // Re-check R2 and save
                bGrid.Rows[1].Cells[0].Value = true;
                Application.DoEvents();
                saveBtn.PerformClick();
                object req = GetProp(dlg, "ResultRequest");
                Assert(req != null && ((IList)GetProp(req, "Rows")).Count == 2, "ResultRequest must have 2 rows");
            }
        });

        // Test 18: Auto-fill from PropertySuggestedRows without R2 in catalog + guard against conflicting 3D signature
        RunTest("T18_DialogAutofill_ChildPartHints_And_SigGuard", () =>
        {
            string sigR = Sig(Tuple.Create(@"D:\P\4426-04-TI-R1-ks1.SLDPRT", "Default"));
            string sigOther = Sig(Tuple.Create(@"D:\P\Other-Z9.SLDPRT", "Default"));

            IList catalog = CreateList(tMergeMember);
            object mR1 = Activator.CreateInstance(tMergeMember);
            SetProp(mR1, "BomItemNumber", "26"); SetProp(mR1, "ComponentName", "4426-02-TI-R1");
            SetProp(mR1, "DrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW"); SetProp(mR1, "Goban", "R1"); SetProp(mR1, "Weight", "3.57"); SetProp(mR1, "BomQuantity", "1");
            SetProp(mR1, "ComponentSignature", sigR);
            object mZ9 = Activator.CreateInstance(tMergeMember);
            SetProp(mZ9, "BomItemNumber", "99"); SetProp(mZ9, "ComponentName", "4426-02-TI-Z9");
            SetProp(mZ9, "Goban", "Z9"); SetProp(mZ9, "Weight", "9.99"); SetProp(mZ9, "BomQuantity", "1");
            SetProp(mZ9, "ComponentSignature", sigOther);
            catalog.Add(mR1); catalog.Add(mZ9);

            object snap = Activator.CreateInstance(tTableSnapshot);
            SetProp(snap, "DrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW"); SetProp(snap, "SourceWeightText", "3.6(kg)");
            object sr0 = Activator.CreateInstance(tRowInput);
            SetProp(sr0, "Goban", "R1"); SetProp(sr0, "WeightText", "3.6(kg)"); SetProp(sr0, "QuantityText", "1"); SetProp(sr0, "IsBaseRow", true);
            ((IList)GetProp(snap, "Rows")).Add(sr0);

            object hR2 = Activator.CreateInstance(tPropertyHint); SetProp(hR2, "Goban", "R2"); SetProp(hR2, "QuantityText", "1");
            object hZ9 = Activator.CreateInstance(tPropertyHint); SetProp(hZ9, "Goban", "Z9"); SetProp(hZ9, "QuantityText", "1");
            ((IList)GetProp(snap, "PropertySuggestedRows")).Add(hR2);
            ((IList)GetProp(snap, "PropertySuggestedRows")).Add(hZ9);

            using (Form dlg = (Form)Activator.CreateInstance(tTableEditorDialog, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null,
                new object[] { @"D:\T\4426-02-TI-R1.SLDDRW", "4426-02-TI-R1", "R1", sigR, snap, catalog, null }, null))
            {
                dlg.StartPosition = FormStartPosition.Manual;
                dlg.Location = new Point(-32000, -32000);
                dlg.ShowInTaskbar = false;
                dlg.Show();

                DataGridView tGrid = GetPrivateField<DataGridView>(dlg, "tableRowsGrid");
                Button saveBtn = GetPrivateField<Button>(dlg, "btnSave");

                // R2 (absent from catalog) MUST auto-fill from PropertySuggestedRows; Z9 (mismatched 3D signature) MUST be blocked
                Assert(tGrid.Rows.Count == 2, "Expected R1 + R2 (Z9 blocked), got " + tGrid.Rows.Count);
                Assert(Convert.ToString(tGrid.Rows[1].Cells[0].Value) == "R2", "Second row must be R2");
                Assert(Convert.ToString(tGrid.Rows[1].Cells[1].Value) == "3.6(kg)" && Convert.ToString(tGrid.Rows[1].Cells[2].Value) == "1",
                    "R2 fallback weight/qty mismatch");

                saveBtn.PerformClick();
                object req = GetProp(dlg, "ResultRequest");
                Assert(req != null && ((IList)GetProp(req, "Rows")).Count == 2, "Commit without manual clicks must output 2 rows");
            }
        });

        // Test 19: ApplyDirectTableEditToBatchResult restores consumer item when SourceMember is null (matching by Goban)
        RunTest("T19_ApplyDirectTableEdit_NullSourceMember", () =>
        {
            object batch = Activator.CreateInstance(tBatch);
            SetProp(batch, "TotalSelected", 2); SetProp(batch, "ProcessedCount", 2);
            object itR1 = NewItem(26, "26", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1");
            ((IList)GetProp(itR1, "Fields")).Add(NewField("ASM:合番", "R1", "R1", "ASSEMBLY_TABLE_PROPERTY", sOk));
            object itR2 = NewItem(27, "27", "", "4426-02-TI-R2", @"D:\T\4426-02-TI-R2.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R2");
            ((IList)GetProp(itR2, "Fields")).Add(NewField("ASM:共通図", "R2", "(Đã xóa khỏi bảng 4426-02-TI-R1.SLDDRW)", "SHARED_UNIT_DRAWING_AUDIT", sWarning));
            SetProp(itR2, "Status", sWarning);
            ((IList)GetProp(batch, "Items")).Add(itR1);
            ((IList)GetProp(batch, "Items")).Add(itR2);

            object req = Activator.CreateInstance(tDirectEditReq);
            SetProp(req, "TargetDrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW"); SetProp(req, "BaseComponentName", "4426-02-TI-R1"); SetProp(req, "BaseGoban", "R1");
            object rr1 = Activator.CreateInstance(tRowInput); SetProp(rr1, "Goban", "R1"); SetProp(rr1, "WeightText", "3.6(kg)"); SetProp(rr1, "QuantityText", "1"); SetProp(rr1, "IsBaseRow", true);
            object rr2 = Activator.CreateInstance(tRowInput); SetProp(rr2, "Goban", "R2"); SetProp(rr2, "WeightText", "3.6(kg)"); SetProp(rr2, "QuantityText", "1"); SetProp(rr2, "IsBaseRow", false); SetProp(rr2, "SourceMember", null);
            ((IList)GetProp(req, "Rows")).Add(rr1); ((IList)GetProp(req, "Rows")).Add(rr2);

            object outcome = Activator.CreateInstance(tDirectEditOutcome);
            SetProp(outcome, "TargetDrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW"); SetProp(outcome, "TableUpdated", true); SetProp(outcome, "Saved", true); SetProp(outcome, "AppliedBaseWeightText", "3.6(kg)");

            mApplyDirectEdit.Invoke(null, new[] { batch, req, outcome });
            Assert(Equals(GetProp(itR2, "Status"), sOk), "R2 matched by Goban without SourceMember must become OK");
            Assert((bool)GetProp(itR2, "IsSharedUnitConsumer"), "R2 must become IsSharedUnitConsumer=true");
        });

        // Test 20: Verify dialog column/button widths meet unclipped thresholds
        RunTest("T20_DialogLayout_NoClipping", () =>
        {
            object snap = Activator.CreateInstance(tTableSnapshot);
            SetProp(snap, "DrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW");
            using (Form dlg = (Form)Activator.CreateInstance(tTableEditorDialog, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null,
                new object[] { @"D:\T\4426-02-TI-R1.SLDDRW", "4426-02-TI-R1", "R1", "", snap, CreateList(tMergeMember), null }, null))
            {
                DataGridView bGrid = GetPrivateField<DataGridView>(dlg, "bomGrid");
                DataGridView tGrid = GetPrivateField<DataGridView>(dlg, "tableRowsGrid");
                Button addBtn = GetPrivateField<Button>(dlg, "btnAddManual");
                Button remBtn = GetPrivateField<Button>(dlg, "btnRemoveRow");

                Assert(dlg.Width >= 1180, "Form width expected >= 1180, got " + dlg.Width);
                Assert(addBtn.Width >= 140, "btnAddManual width expected >= 140, got " + addBtn.Width);
                Assert(remBtn.Width >= 100, "btnRemoveRow width expected >= 100, got " + remBtn.Width);
                Assert(bGrid.Columns["Selected"].Width >= 50, "Selected col width=" + bGrid.Columns["Selected"].Width);
                Assert(bGrid.Columns["Weight"].Width >= 84, "Weight col width=" + bGrid.Columns["Weight"].Width);
                Assert(tGrid.Columns["Qty"].Width >= 90, "Qty col width=" + tGrid.Columns["Qty"].Width);
            }
        });

        // Test 21: Off-sheet summary table diagnostic field & suppression of bogus missing-row/merge audits
        RunTest("T21_OutsideSheetSummaryTable_DiagnosticsAndAuditGuard", () =>
        {
            object fOut = mCreateOutsideField.Invoke(null, new object[] { "R1", 0.322685, 0.109824, 0.297, 0.210, " " });
            Assert(Equals(GetProp(fOut, "FieldName"), "ASM:合番表"), "Expected FieldName ASM:合番表");
            Assert(Equals(GetProp(fOut, "Status"), sNg), "Expected Status NG for off-sheet table");
            Assert((bool)GetProp(fOut, "HasDrawingLocation"), "Expected HasDrawingLocation=true");
            Assert(Math.Abs((double)GetProp(fOut, "DrawingX") - 0.322685) < 1e-6, "DrawingX mismatch");
            Assert(Math.Abs((double)GetProp(fOut, "DrawingY") - 0.109824) < 1e-6, "DrawingY mismatch");
            string msg = (string)GetProp(fOut, "Message");
            Assert(msg.Contains("322.7mm") && msg.Contains("109.8mm") && msg.Contains("297×210mm"), "Unexpected message: " + msg);

            string sigR = Sig(Tuple.Create(@"D:\T\4426-04-TI-R1-ks1.SLDPRT", "Default"));
            object idx = Activator.CreateInstance(tUnitIndex);
            MethodInfo mAddRec = tUnitIndex.GetMethod("Add", BindingFlags.Public | BindingFlags.Instance);
            mAddRec.Invoke(idx, new[] { NewUnitRec(25, "26", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1", "3.57", "1", sigR) });
            mAddRec.Invoke(idx, new[] { NewUnitRec(26, "27", "4426-02-TI-R2", @"D:\T\4426-02-TI-R2.SLDASM", "", "R2", "3.57", "1", sigR) });

            Func<IList> makeItems = () =>
            {
                IList list = CreateList(tItem);
                object r1 = NewItem(25, "26", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1");
                ((IList)GetProp(r1, "Fields")).Add(fOut);
                SetProp(r1, "Status", sNg);
                object r2 = NewItem(26, "27", "", "4426-02-TI-R2", @"D:\T\4426-02-TI-R2.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R2");
                SetProp(r2, "IsSharedUnitConsumer", true);
                SetProp(r2, "Status", sWarning);
                list.Add(r1);
                list.Add(r2);
                return list;
            };

            IDictionary emptyCov = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            var outsideSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\T\4426-02-TI-R1.SLDDRW" };

            IList guardedItems = makeItems();
            mApplyAudits.Invoke(null, new object[] { guardedItems, idx, emptyCov, outsideSet, null, null });
            bool hasLeak = false;
            foreach (object fld in (IList)GetProp(guardedItems[0], "Fields"))
            {
                if (((string)GetProp(fld, "FieldName")).StartsWith("ASM:共通図・漏れ", StringComparison.OrdinalIgnoreCase))
                    hasLeak = true;
            }
            Assert(!hasLeak, "Off-sheet table drawing (null outsideCov compat) must NOT emit ASM:共通図・漏れ [R2]");

            IList guardedGroups = (IList)mBuildGroups.Invoke(null, new object[] { guardedItems, idx, emptyCov, outsideSet, null });
            Assert(guardedGroups.Count == 0, "Off-sheet single drawing must NOT produce bogus SharedMergeGroup; count=" + guardedGroups.Count);

            // Control case without outsideSet: must still emit missing-row warning & merge group
            IList controlItems = makeItems();
            mApplyAudits.Invoke(null, new object[] { controlItems, idx, emptyCov, null, null, null });
            bool ctrlHasLeak = false;
            foreach (object fld in (IList)GetProp(controlItems[0], "Fields"))
            {
                if (((string)GetProp(fld, "FieldName")).StartsWith("ASM:共通図・漏れ", StringComparison.OrdinalIgnoreCase))
                    ctrlHasLeak = true;
            }
            Assert(ctrlHasLeak, "Control case expected ASM:共通図・漏れ [R2]");
            IList controlGroups = (IList)mBuildGroups.Invoke(null, new object[] { controlItems, idx, emptyCov, null, null });
            Assert(controlGroups.Count == 1, "Control case expected 1 SharedMergeGroup");
        });

        // Test 22: Note extent validator, footprint check across anchors, and safe position clamping
        RunTest("T22_SafeTablePosition_And_NoteExtentGuards", () =>
        {
            Assert(!(bool)mIsValidNoteExtent.Invoke(null, new object[] { null }), "null extent must be false");
            Assert(!(bool)mIsValidNoteExtent.Invoke(null, new object[] { new double[0] }), "empty extent must be false");
            Assert(!(bool)mIsValidNoteExtent.Invoke(null, new object[] { new double[] { 0, 0, 0, 0, 0, 0 } }), "zero extent must be false");
            Assert(!(bool)mIsValidNoteExtent.Invoke(null, new object[] { new double[] { 0.25, 0.01, 0, 0.20, 0.02, 0 } }), "inverted X extent must be false");
            Assert((bool)mIsValidNoteExtent.Invoke(null, new object[] { new double[] { 0.22, 0.006, 0, 0.288, 0.011, 0 } }), "valid note extent must be true");

            // AnchorType 1..4 inside A4 (0.297 x 0.210)
            Assert((bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.224382, 0.025925, 0.061284, 0.014337, 1, 0.297, 0.210, false }), "TopLeft inside A4");
            Assert((bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.285666, 0.025925, 0.061284, 0.014337, 2, 0.297, 0.210, false }), "TopRight inside A4");
            Assert((bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.224382, 0.011588, 0.061284, 0.014337, 3, 0.297, 0.210, false }), "BottomLeft inside A4");
            Assert((bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.285666, 0.011588, 0.061284, 0.014337, 4, 0.297, 0.210, false }), "BottomRight inside A4");
            // Partially overlapping vs full containment
            Assert((bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.280, 0.050, 0.061, 0.014, 1, 0.297, 0.210, false }), "Partial overlap expected true");
            Assert(!(bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.280, 0.050, 0.061, 0.014, 1, 0.297, 0.210, true }), "Partial overlap full-containment expected false");
            // Completely outside right edge (user's 0.322685, 0.109824)
            Assert(!(bool)mIsTableInsideSheet.Invoke(null, new object[] { 0.322685, 0.109824, 0.061284, 0.021914, 1, 0.297, 0.210, false }), "Off-sheet 0.322685 must be false");

            // Growth adjustment preserves X and shifts Y upward by deltaH
            object[] posArgs1 = new object[] { 0.224382, 0.020556, 0.008967, 0.061284, 0.014337, 1, 0.297, 0.210, 0.0, 0.0 };
            bool moved1 = (bool)mComputeSafeTablePos.Invoke(null, posArgs1);
            Assert(moved1, "Expected Y shift on row growth");
            Assert(Math.Abs((double)posArgs1[8] - 0.224382) < 1e-6, "targetX must stay 0.224382");
            Assert(Math.Abs((double)posArgs1[9] - 0.025926) < 2e-5, "targetY expected ~0.025926, got " + posArgs1[9]);

            // Extreme growth near top edge clamps targetY <= 0.210
            object[] posArgs2 = new object[] { 0.224, 0.205, 0.014, 0.061, 0.030, 1, 0.297, 0.210, 0.0, 0.0 };
            bool moved2 = (bool)mComputeSafeTablePos.Invoke(null, posArgs2);
            Assert(moved2, "Expected clamp shift near top edge");
            Assert((double)posArgs2[9] <= 0.210 + 1e-9 && (double)posArgs2[9] >= 0.030 - 1e-9,
                "Clamped targetY must stay inside sheet height: " + posArgs2[9]);
        });

        // Test 23: Partial sheet overflow, anchor footprint geometry, and table overlap (>1mm)
        RunTest("T23_GeometryPartialOverflowAndOverlap", () =>
        {
            object[] fpArgs = new object[] { 0.280, 0.050, 0.061, 0.014, 1, 0.0, 0.0, 0.0, 0.0, "" };
            bool fpOk = (bool)mTryComputeFootprint.Invoke(null, fpArgs);
            Assert(fpOk, "TopLeft footprint must succeed");
            double minX = (double)fpArgs[5], maxX = (double)fpArgs[6], minY = (double)fpArgs[7], maxY = (double)fpArgs[8];
            Assert(Math.Abs(maxX - 0.341) < 1e-6 && Math.Abs(minY - 0.036) < 1e-6, "Unexpected rect bounds");

            object[] bArgs = new object[] { minX, maxX, minY, maxY, 0.0, 0.0, 0.297, 0.210, false, false };
            mEvalBoundary.Invoke(null, bArgs);
            Assert((bool)bArgs[8] && (bool)bArgs[9], "Corner-inside overflowing table must set intersects=true & partial=true");
            string overflow = (string)mDescribeOverflow.Invoke(null, new object[] { minX, maxX, minY, maxY, 0.0, 0.0, 0.297, 0.210 });
            Assert(overflow.Contains("phải"), "Overflow description expected 'phải', got: " + overflow);

            // Fully inside A4
            object[] bIn = new object[] { 0.220, 0.280, 0.012, 0.026, 0.0, 0.0, 0.297, 0.210, false, false };
            mEvalBoundary.Invoke(null, bIn);
            Assert((bool)bIn[8] && !(bool)bIn[9], "Fully inside table expected intersects=true, partial=false");

            // Completely outside A4
            object[] bOut = new object[] { 0.310, 0.371, 0.090, 0.110, 0.0, 0.0, 0.297, 0.210, false, false };
            mEvalBoundary.Invoke(null, bOut);
            Assert(!(bool)bOut[8] && !(bool)bOut[9], "Off-sheet table expected intersects=false, partial=false");

            // Stacked tables touching by 0.076mm (T2 case) must NOT trigger overlap
            bool touchingOverlap = (bool)mTablesOverlap.Invoke(null, new object[] { 0.220, 0.026, 0.281, 0.045, 0.220, 0.044924, 0.281, 0.068, 0.001 });
            Assert(!touchingOverlap, "0.076mm border touch must not count as >1mm overlap");
            // Genuine 5mm overlap
            bool realOverlap = (bool)mTablesOverlap.Invoke(null, new object[] { 0.220, 0.026, 0.281, 0.045, 0.225, 0.040, 0.285, 0.068, 0.001 });
            Assert(realOverlap, "5mm overlap must return true");
        });

        // Test 24: Missing table, partial header table, empty data table, and internal blank rows
        RunTest("T24_MissingEmptyPartialHeaderAndBlankRows", () =>
        {
            object missField = mCreateMissingField.Invoke(null, new object[] { "R1", 0.297, 0.210, "Sheet1", 2, "", false, null });
            Assert(Equals(GetProp(missField, "FieldName"), "ASM:合番表") && Equals(GetProp(missField, "Status"), sNg), "Missing table must be NG");
            string missMsg = (string)GetProp(missField, "Message");
            Assert(missMsg.Contains("2 sheet"), "Expected multi-sheet hint: " + missMsg);

            // Partial header vs standard 部品番号/数量 stamp table
            IList mixedTables = CreateList(tTableInfo);
            object stampTable = Activator.CreateInstance(tTableInfo);
            SetProp(stampTable, "Index", 1); SetProp(stampTable, "RowCount", 2); SetProp(stampTable, "ColumnCount", 2);
            AddCell(stampTable, 0, 0, "部品番号", "部品番号"); AddCell(stampTable, 0, 1, "数量", "数量");
            AddCell(stampTable, 1, 0, "2", "2"); AddCell(stampTable, 1, 1, "1", "1");
            mixedTables.Add(stampTable);
            object[] pArgs1 = new object[] { mixedTables, "" };
            Assert(mFindPartialSummary.Invoke(null, pArgs1) == null, "部品番号/数量 must NOT be misread as partial 合番 table");

            object partialTable = Activator.CreateInstance(tTableInfo);
            SetProp(partialTable, "Index", 2); SetProp(partialTable, "RowCount", 2); SetProp(partialTable, "ColumnCount", 2);
            AddCell(partialTable, 0, 0, "合番", "合番"); AddCell(partialTable, 0, 1, "数量", "数量");
            AddCell(partialTable, 1, 0, "R1", "R1"); AddCell(partialTable, 1, 1, "1", "1");
            mixedTables.Add(partialTable);
            object[] pArgs2 = new object[] { mixedTables, "" };
            object foundPartial = mFindPartialSummary.Invoke(null, pArgs2);
            Assert(foundPartial != null && ((string)pArgs2[1]).Contains("重量"), "Expected partial table missing 重量, got: " + pArgs2[1]);

            string sigR = Sig(Tuple.Create(@"D:\T\ks1.SLDPRT", "Default"));
            object idx = Activator.CreateInstance(tUnitIndex);
            MethodInfo mAdd = tUnitIndex.GetMethod("Add");
            object recR1 = NewUnitRec(1, "1", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1", "3.57", "1", sigR);
            object recR2 = NewUnitRec(2, "2", "4426-02-TI-R2", @"D:\T\4426-02-TI-R2.SLDASM", "", "R2", "3.57", "1", sigR);
            mAdd.Invoke(idx, new[] { recR1 }); mAdd.Invoke(idx, new[] { recR2 });

            // Empty data table (1-row header only) must be found by FindAllAssemblySummaryTables & fail as NG
            object empty1RowTbl = Activator.CreateInstance(tTableInfo);
            SetProp(empty1RowTbl, "Index", 3); SetProp(empty1RowTbl, "RowCount", 1); SetProp(empty1RowTbl, "ColumnCount", 3);
            AddCell(empty1RowTbl, 0, 0, "合番", "合番"); AddCell(empty1RowTbl, 0, 1, "重量", "重量"); AddCell(empty1RowTbl, 0, 2, "数量", "数量");
            IList oneRowInput = CreateList(tTableInfo);
            oneRowInput.Add(empty1RowTbl);
            IList oneRowFound = (IList)mFindAllSummary.Invoke(null, new object[] { oneRowInput });
            Assert(oneRowFound != null && oneRowFound.Count == 1, "1-row header-only table must be matched by FindAllAssemblySummaryTables");
            object emptyItem = NewItem(1, "1", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW");
            mEvalSummary.Invoke(null, new[] { emptyItem, Activator.CreateInstance(tDisplayedData), empty1RowTbl, recR1, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null });
            mFinalize.Invoke(null, new[] { emptyItem, "Assembly" });
            Assert(Equals(GetProp(emptyItem, "Status"), sNg), "Header-only empty table must fail as NG");

            // Blank row between R1 and R2 -> still reads R2 + warns ASM:合番表・空行
            object blankRowTbl = Activator.CreateInstance(tTableInfo);
            SetProp(blankRowTbl, "Index", 4); SetProp(blankRowTbl, "RowCount", 4); SetProp(blankRowTbl, "ColumnCount", 3);
            AddCell(blankRowTbl, 0, 0, "合番", "合番"); AddCell(blankRowTbl, 0, 1, "重量", "重量"); AddCell(blankRowTbl, 0, 2, "数量", "数量");
            AddCell(blankRowTbl, 1, 0, "R1", "R1"); AddCell(blankRowTbl, 1, 1, "3.57", "3.57"); AddCell(blankRowTbl, 1, 2, "1", "1");
            AddCell(blankRowTbl, 3, 0, "R2", "R2"); AddCell(blankRowTbl, 3, 1, "3.57", "3.57"); AddCell(blankRowTbl, 3, 2, "1", "1");
            object blankItem = NewItem(1, "1", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW");
            IDictionary blankCov = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            mEvalSummary.Invoke(null, new[] { blankItem, Activator.CreateInstance(tDisplayedData), blankRowTbl, recR1, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), blankCov, null });
            Assert(blankCov.Contains("R2"), "Internal blank row must NOT stop extraction of R2");
            bool hasBlankWarn = false;
            foreach (object f in (IList)GetProp(blankItem, "Fields"))
                if ((string)GetProp(f, "FieldName") == "ASM:合番表・空行" && Equals(GetProp(f, "Status"), sWarning))
                    hasBlankWarn = true;
            Assert(hasBlankWarn, "Expected ASM:合番表・空行 Warning");
        });

        // Test 25: Error #1 vs #3 off-sheet coverage, Error #4 BomValue, PRPSHEET link audit, empty 3D prop, & structural audits
        RunTest("T25_Error1Vs3OffSheet_Error4Overview_LinkAndStructuralAudits", () =>
        {
            string sigR = Sig(Tuple.Create(@"D:\T\ks1.SLDPRT", "Default"));
            string sigOther = Sig(Tuple.Create(@"D:\T\other.SLDPRT", "Default"));
            object idx = Activator.CreateInstance(tUnitIndex);
            MethodInfo mAdd = tUnitIndex.GetMethod("Add");
            object recR1 = NewUnitRec(1, "1", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1", "3.57", "1", sigR);
            object recR2 = NewUnitRec(2, "2", "4426-02-TI-R2", @"D:\T\4426-02-TI-R2.SLDASM", "", "R2", "3.57", "1", sigR);
            object recR4 = NewUnitRec(4, "4", "4426-02-TI-R4", @"D:\T\4426-02-TI-R4.SLDASM", @"D:\T\4426-02-TI-R4.SLDDRW", "R4", "3.57", "1", sigOther);
            mAdd.Invoke(idx, new[] { recR1 }); mAdd.Invoke(idx, new[] { recR2 }); mAdd.Invoke(idx, new[] { recR4 });

            // Error #1: R1 off-sheet table DOES cover R2 in outsideCov -> NO ASM:共通図・漏れ [R2]
            IDictionary emptyCov = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            IDictionary fullOutsideCov = CreateDict(typeof(string), typeof(List<>).MakeGenericType(tCoverage), StringComparer.OrdinalIgnoreCase);
            IList r2OffList = CreateList(tCoverage);
            object cR2 = Activator.CreateInstance(tCoverage); SetProp(cR2, "Goban", "R2"); SetProp(cR2, "GobanNormalized", "R2"); SetProp(cR2, "SourceDrawingPath", @"D:\T\4426-02-TI-R1.SLDDRW");
            r2OffList.Add(cR2); fullOutsideCov["R2"] = r2OffList;

            var outsideSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\T\4426-02-TI-R1.SLDDRW" };
            IList err1Items = CreateList(tItem);
            err1Items.Add(NewItem(1, "1", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1"));
            mApplyAudits.Invoke(null, new object[] { err1Items, idx, emptyCov, outsideSet, null, fullOutsideCov });
            foreach (object f in (IList)GetProp(err1Items[0], "Fields"))
                Assert(!((string)GetProp(f, "FieldName")).StartsWith("ASM:共通図・漏れ"), "Error #1 valid off-sheet table must NOT emit leak");

            // Error #3: R1 off-sheet table does NOT contain R2 -> emits NG ASM:共通図・漏れ [R2]
            IList err3Items = CreateList(tItem);
            err3Items.Add(NewItem(1, "1", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1"));
            mApplyAudits.Invoke(null, new object[] { err3Items, idx, emptyCov, outsideSet, null, emptyCov });
            bool sawErr3Leak = false;
            foreach (object f in (IList)GetProp(err3Items[0], "Fields"))
                if ((string)GetProp(f, "FieldName") == "ASM:共通図・漏れ [R2]" && Equals(GetProp(f, "Status"), sNg))
                    sawErr3Leak = true;
            Assert(sawErr3Leak, "Error #3 off-sheet table missing R2 must emit NG ASM:共通図・漏れ [R2]");

            // Error #4: R1+R4 on R1.SLDDRW -> ASM:合番一覧 BomValue shows expected R1 / R2
            object err4Tbl = Activator.CreateInstance(tTableInfo);
            SetProp(err4Tbl, "Index", 1); SetProp(err4Tbl, "RowCount", 3); SetProp(err4Tbl, "ColumnCount", 3);
            SetProp(err4Tbl, "HasPosition", true); SetProp(err4Tbl, "X", 0.22); SetProp(err4Tbl, "Y", 0.03);
            SetProp(err4Tbl, "HasFootprint", true); SetProp(err4Tbl, "MinX", 0.22); SetProp(err4Tbl, "MaxX", 0.28); SetProp(err4Tbl, "MinY", 0.015); SetProp(err4Tbl, "MaxY", 0.03);
            SetProp(err4Tbl, "IsSplitTable", true); SetProp(err4Tbl, "HiddenRowCount", 1);
            AddCell(err4Tbl, 0, 0, "合番", "合番"); AddCell(err4Tbl, 0, 1, "重量", "重量"); AddCell(err4Tbl, 0, 2, "数量", "数量");
            AddCell(err4Tbl, 1, 0, "R1", "R1"); AddCell(err4Tbl, 1, 1, "3.57", "3.57"); AddCell(err4Tbl, 1, 2, "1", "1");
            // Simulate RawTextReadSucceeded=true on primary row so PRPSHEET audit triggers
            IList err4Cells = (IList)GetProp(err4Tbl, "Cells");
            SetProp(err4Cells[3], "RawTextReadSucceeded", true);
            SetProp(err4Cells[4], "RawTextReadSucceeded", true);
            AddCell(err4Tbl, 2, 0, "R4", "R4"); AddCell(err4Tbl, 2, 1, "3.57", "3.57"); AddCell(err4Tbl, 2, 2, "1", "1");

            object err4Item = NewItem(1, "1", "", "4426-02-TI-R1", @"D:\T\4426-02-TI-R1.SLDASM", @"D:\T\4426-02-TI-R1.SLDDRW", "R1");
            mEvalSummary.Invoke(null, new[] { err4Item, Activator.CreateInstance(tDisplayedData), err4Tbl, recR1, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), emptyCov, null });
            mEmitStructAudits.Invoke(null, new object[] { err4Item, err4Tbl, null, null, false });

            object overview = null;
            bool hasLinkWarn = false, hasSplitWarn = false, hasHiddenWarn = false;
            foreach (object f in (IList)GetProp(err4Item, "Fields"))
            {
                string fn = (string)GetProp(f, "FieldName");
                if (fn == "ASM:合番一覧") overview = f;
                else if (fn == "ASM:合番表・リンク" && Equals(GetProp(f, "Status"), sWarning)) hasLinkWarn = true;
                else if (fn == "ASM:合番表・分割" && Equals(GetProp(f, "Status"), sWarning)) hasSplitWarn = true;
                else if (fn == "ASM:合番表・非表示行" && Equals(GetProp(f, "Status"), sWarning)) hasHiddenWarn = true;
            }
            Assert(overview != null && Equals(GetProp(overview, "Status"), sNg), "Error #4 overview must be NG");
            Assert((string)GetProp(overview, "DrawingValue") == "R1 / R4" && (string)GetProp(overview, "BomValue") == "R1 / R2",
                "Expected R1 / R4 vs R1 / R2, got: " + GetProp(overview, "DrawingValue") + " vs " + GetProp(overview, "BomValue"));
            Assert(hasLinkWarn && hasSplitWarn && hasHiddenWarn, "Expected link, split, and hidden-row warnings");

            // Empty 3D Goban & Weight Warning on primary row
            object empty3dRec = NewUnitRec(9, "9", "4426-02-TI-X1", @"D:\T\4426-02-TI-X1.SLDASM", @"D:\T\4426-02-TI-X1.SLDDRW", "", "", "1", "");
            object xTbl = Activator.CreateInstance(tTableInfo);
            SetProp(xTbl, "Index", 1); SetProp(xTbl, "RowCount", 2); SetProp(xTbl, "ColumnCount", 3);
            AddCell(xTbl, 0, 0, "合番", "合番"); AddCell(xTbl, 0, 1, "重量", "重量"); AddCell(xTbl, 0, 2, "数量", "数量");
            AddCell(xTbl, 1, 0, "X1", "X1"); AddCell(xTbl, 1, 1, "2.0", "2.0"); AddCell(xTbl, 1, 2, "1", "1");
            object xItem = NewItem(9, "9", "", "4426-02-TI-X1", @"D:\T\4426-02-TI-X1.SLDASM", @"D:\T\4426-02-TI-X1.SLDDRW");
            mEvalSummary.Invoke(null, new[] { xItem, Activator.CreateInstance(tDisplayedData), xTbl, empty3dRec, idx, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null });
            bool warnGoban = false, warnWeight = false;
            foreach (object f in (IList)GetProp(xItem, "Fields"))
            {
                string fn = (string)GetProp(f, "FieldName");
                if (fn == "ASM:合番" && Equals(GetProp(f, "Status"), sWarning)) warnGoban = true;
                if (fn == "ASM:重量" && Equals(GetProp(f, "Status"), sWarning)) warnWeight = true;
            }
            Assert(warnGoban && warnWeight, "Empty 3D Goban & Weight must emit Warning fields");
        });

        // Test 26: Readable Excel source names for all newly added check sources
        RunTest("T26_ExcelReadableSource_NewAuditCodes", () =>
        {
            string[] codes = new[]
            {
                "DRAWING_TABLE_OUTSIDE_SHEET",
                "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                "ASSEMBLY_TABLE_MISSING",
                "ASSEMBLY_TABLE_EMPTY",
                "ASSEMBLY_TABLE_PROPERTY_LINK",
                "ASSEMBLY_TITLEBLOCK_MISSING",
                "ASSEMBLY_TITLEBLOCK_NO",
                "ASSEMBLY_REFERENCE_MISMATCH",
                "ASSEMBLY_REFERENCE"
            };
            foreach (string code in codes)
            {
                string readable = (string)mFormatSource.Invoke(null, new object[] { code });
                Assert(!string.IsNullOrWhiteSpace(readable) && !string.Equals(readable, code, StringComparison.OrdinalIgnoreCase),
                    "Unformatted source code: " + code);
            }
        });

        // Test 27: Execute all 50 built-in in-memory cases inside CheckDrawingBom.RunGobanLinkSelfTests()
        RunTest("T27_BuiltInRunGobanLinkSelfTests_All50Cases", () =>
        {
            mRunSelfTests.Invoke(null, null);
        });

        Console.WriteLine("SUMMARY: passed=" + passed + ", failed=" + failed);
        return failed == 0 ? 0 : 1;
    }

    private static Func<IList<TReq>, TSum> CreateNullMergeFunc<TReq, TSum>() where TSum : new()
    {
        return reqs => new TSum();
    }

    private static Func<TArg, TRes> CreateNullFunc<TArg, TRes>() where TRes : new()
    {
        return arg => new TRes();
    }
}
