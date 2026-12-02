using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    public sealed class BalloonCheckErrorRow
    {
        public string UnitDrawing { get; set; }
        public string BoPhanSo { get; set; }
        public int SoLuongBom { get; set; }
        public int TongBalloon { get; set; }
        public int ChenhLech { get { return TongBalloon - SoLuongBom; } }
        public string KetQua { get; set; }
        public string DrawingView { get; set; }
        public string ChiTiet { get; set; }
        public string Sheet { get; set; }
        public int InstanceCoBalloon { get; set; }
        public string ItemNumber { get; set; } = "";
    }

    public sealed class BalloonDanglingRow
    {
        public string UnitDrawing { get; set; }
        public string Sheet { get; set; }
        public string DrawingView { get; set; }
        public string BalloonText { get; set; }
        public string ChiTiet { get; set; }
    }

    public sealed class UnitBalloonCheckResult
    {
        public string UnitName { get; set; } = "";
        public string DrawingPath { get; set; } = "";
        public DrawingBomCheckStatus Status { get; set; } = DrawingBomCheckStatus.OK;
        public int SheetCount { get; set; }
        public int ViewCount { get; set; }
        public int BomRowCount { get; set; }
        public int ExpectedCount { get; set; }
        public int ValidCount { get; set; }
        public int MissingCount { get; set; }
        public int MissingItemCount { get; set; }
        public int ExcessCount { get; set; }
        public int DuplicateCount { get; set; }
        public int DanglingCount { get; set; }
        public int UnknownCount { get; set; }
        public int WrongTextCount { get; set; }
        public int BomDataErrorCount { get; set; }
        public int TotalBalloonFoundCount { get; set; }
        public List<BalloonCheckErrorRow> Rows { get; } = new List<BalloonCheckErrorRow>();
        public List<BalloonDanglingRow> DanglingRows { get; } = new List<BalloonDanglingRow>();
        public string Note { get; set; } = "";

        public int OkItemCount
        {
            get { return Math.Max(0, BomRowCount - MissingItemCount); }
        }
    }

    public sealed class BalloonCheckResult
    {
        public int SheetCount { get; internal set; }
        public int ViewCount { get; internal set; }
        public int BomRowCount { get; internal set; }
        public int ExpectedCount { get; internal set; }
        public int ValidCount { get; internal set; }
        public int MissingCount { get; internal set; }
        public int MissingItemCount { get; internal set; }
        public int ExcessCount { get; internal set; }
        public int DuplicateCount { get; internal set; }
        public int DanglingCount { get; internal set; }
        public int UnknownCount { get; internal set; }
        public int WrongTextCount { get; internal set; }
        public int BomDataErrorCount { get; internal set; }
        public int TotalBalloonFoundCount { get; internal set; }
        public string UnitName { get; internal set; }
        public string DrawingPath { get; internal set; } = "";
        public string Message { get; internal set; } = "";
        public string ReportPath { get; internal set; } = "";
        public bool Canceled { get; internal set; }

        private readonly List<string> details = new List<string>();
        private readonly List<BalloonCheckErrorRow> rows = new List<BalloonCheckErrorRow>();
        private readonly List<BalloonDanglingRow> danglingRows = new List<BalloonDanglingRow>();
        private readonly List<UnitBalloonCheckResult> unitResults = new List<UnitBalloonCheckResult>();

        public List<string> Details { get { return details; } }
        public List<BalloonCheckErrorRow> ErrorRows { get { return rows; } }
        public List<BalloonDanglingRow> DanglingRows { get { return danglingRows; } }
        public List<UnitBalloonCheckResult> UnitResults { get { return unitResults; } }

        public int TotalUnits
        {
            get
            {
                return unitResults.Count > 0 ? unitResults.Count : (BomRowCount > 0 ? 1 : 0);
            }
        }

        public int OkCount
        {
            get
            {
                if (unitResults.Count > 0)
                {
                    int c = 0;
                    foreach (var u in unitResults)
                        if (u.Status == DrawingBomCheckStatus.OK) c++;
                    return c;
                }
                return IsOk ? 1 : 0;
            }
        }

        public int NgCount
        {
            get
            {
                if (unitResults.Count > 0)
                {
                    int c = 0;
                    foreach (var u in unitResults)
                        if (u.Status == DrawingBomCheckStatus.NG) c++;
                    return c;
                }
                return (!IsOk && BomDataErrorCount == 0 && DanglingCount == 0) ? 1 : 0;
            }
        }

        public int WarningCount
        {
            get
            {
                if (unitResults.Count > 0)
                {
                    int c = 0;
                    foreach (var u in unitResults)
                        if (u.Status == DrawingBomCheckStatus.Warning) c++;
                    return c;
                }
                return (DanglingCount > 0 || BomDataErrorCount > 0) ? 1 : 0;
            }
        }

        public bool IsOk
        {
            get
            {
                if (unitResults.Count > 0)
                    return NgCount == 0 && WarningCount == 0;
                return MissingCount == 0 && BomDataErrorCount == 0;
            }
        }

        public void AddRow(string status, string sheet, string view, string partNumber,
            int bomQuantity, int totalBalloon, string detail, string itemNumber = "")
        {
            AddRow(status, sheet, view, partNumber, bomQuantity, totalBalloon, totalBalloon, detail, itemNumber);
        }

        public void AddRow(string status, string sheet, string view, string partNumber,
            int bomQuantity, int uniqueBalloon, int totalBalloon, string detail, string itemNumber = "")
        {
            rows.Add(new BalloonCheckErrorRow
            {
                UnitDrawing = UnitName ?? "",
                KetQua = status ?? "",
                Sheet = sheet ?? "",
                DrawingView = view ?? "",
                BoPhanSo = partNumber ?? "",
                SoLuongBom = bomQuantity,
                InstanceCoBalloon = uniqueBalloon,
                TongBalloon = totalBalloon,
                ChiTiet = detail ?? "",
                ItemNumber = itemNumber ?? ""
            });
            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
                details.Add((status ?? "LỖI") + ": " + (detail ?? ""));
        }

        public void AddDanglingRow(string unitName, string sheet, string view, string balloonText, string detail)
        {
            danglingRows.Add(new BalloonDanglingRow
            {
                UnitDrawing = string.IsNullOrWhiteSpace(unitName) ? (UnitName ?? "") : unitName,
                Sheet = sheet ?? "",
                DrawingView = view ?? "",
                BalloonText = balloonText ?? "",
                ChiTiet = detail ?? ""
            });
        }

        public void AddUnitResult(UnitBalloonCheckResult unit)
        {
            if (unit == null) return;
            unitResults.Add(unit);
            SheetCount += unit.SheetCount;
            ViewCount += unit.ViewCount;
            BomRowCount += unit.BomRowCount;
            ExpectedCount += unit.ExpectedCount;
            ValidCount += unit.ValidCount;
            MissingCount += unit.MissingCount;
            MissingItemCount += unit.MissingItemCount;
            ExcessCount += unit.ExcessCount;
            DuplicateCount += unit.DuplicateCount;
            DanglingCount += unit.DanglingCount;
            UnknownCount += unit.UnknownCount;
            WrongTextCount += unit.WrongTextCount;
            BomDataErrorCount += unit.BomDataErrorCount;
            TotalBalloonFoundCount += unit.TotalBalloonFoundCount;
            rows.AddRange(unit.Rows);
            danglingRows.AddRange(unit.DanglingRows);
        }

        public void Merge(BalloonCheckResult child)
        {
            if (child == null)
                return;
            SheetCount += child.SheetCount;
            ViewCount += child.ViewCount;
            BomRowCount += child.BomRowCount;
            ExpectedCount += child.ExpectedCount;
            ValidCount += child.ValidCount;
            MissingCount += child.MissingCount;
            MissingItemCount += child.MissingItemCount;
            ExcessCount += child.ExcessCount;
            DuplicateCount += child.DuplicateCount;
            DanglingCount += child.DanglingCount;
            UnknownCount += child.UnknownCount;
            WrongTextCount += child.WrongTextCount;
            BomDataErrorCount += child.BomDataErrorCount;
            TotalBalloonFoundCount += child.TotalBalloonFoundCount;
            rows.AddRange(child.ErrorRows);
            details.AddRange(child.Details);
            danglingRows.AddRange(child.DanglingRows);
            unitResults.AddRange(child.UnitResults);
        }

        public string BuildMessage()
        {
            if (IsOk)
            {
                return "CHECK BALLOON: OK (ĐẠT)"
                    + "\r\nBản vẽ: " + (UnitName ?? "DRAWING")
                    + " | Tổng số chi tiết: " + BomRowCount
                    + " | Tất cả đều đủ Balloon"
                    + (DanglingCount > 0 ? (" | Cảnh báo: " + DanglingCount + " Balloon mất gốc (Dangling)") : "");
            }
            else
            {
                return "CHECK BALLOON: NG (CÓ CHI TIẾT THIẾU BALLOON)"
                    + "\r\nBản vẽ: " + (UnitName ?? "DRAWING")
                    + " | Tổng chi tiết: " + BomRowCount
                    + " | Đạt (OK): " + (BomRowCount - MissingItemCount)
                    + " | Thiếu Balloon (NG): " + MissingItemCount + " chi tiết (Tổng thiếu " + MissingCount + " balloon)"
                    + (DanglingCount > 0 ? (" | Balloon Dangling: " + DanglingCount) : "");
            }
        }

        public void ShowSummary(IWin32Window owner)
        {
            using (var form = new UI.BalloonCheckReviewForm(this, null))
            {
                form.ShowDialog(owner);
            }
        }

        public void ExportToExcel()
        {
            ExcelBalloonCheckExporter.Export(this);
        }
    }

    public sealed class CheckBalloon
    {
        private readonly ISldWorks swApp;
        private Func<bool> cancellationRequested;

        private sealed class DrawingViewGroup
        {
            public string SheetName { get; set; }
            public List<SolidWorks.Interop.sldworks.View> Views { get; private set; }

            public DrawingViewGroup()
            {
                Views = new List<SolidWorks.Interop.sldworks.View>();
            }
        }

        public CheckBalloon(ISldWorks app)
        {
            swApp = app;
        }

        public BalloonCheckResult Run()
        {
            ModelDoc2 activeModel = swApp == null ? null : swApp.ActiveDoc as ModelDoc2;
            return Run(activeModel);
        }

        public BalloonCheckResult Run(ModelDoc2 targetModel)
        {
            BalloonCheckResult result = new BalloonCheckResult();
            ModelDoc2 model = targetModel;
            DrawingDoc drawing = model as DrawingDoc;
            if (model == null || drawing == null || model.GetType() != (int)swDocumentTypes_e.swDocDRAWING)
            {
                result.BomDataErrorCount++;
                result.AddRow("LỖI", "", "", "", 0, 0, 0, "Hãy mở Drawing trước.");
                var failedUnit = new UnitBalloonCheckResult
                {
                    UnitName = "DRAWING",
                    DrawingPath = model != null ? model.GetPathName() : "",
                    Status = DrawingBomCheckStatus.NG,
                    BomDataErrorCount = 1,
                    Note = "Hãy mở Drawing trước."
                };
                failedUnit.Rows.AddRange(result.ErrorRows);
                result.UnitResults.Add(failedUnit);
                result.Message = "Hãy mở Drawing trước.";
                return result;
            }

            result.UnitName = GetDocumentDisplayName(model);
            result.DrawingPath = model.GetPathName();

            string originalSheet = GetCurrentSheetName(drawing);
            Dictionary<string, BomItem> bomItems = new Dictionary<string, BomItem>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> componentToPart = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<DrawingViewGroup> viewGroups = GetDrawingViewGroups(drawing, true);
            Debug.WriteLine("[CHECK BALLOON] run drawing=" + result.UnitName
                + ", sheets=" + viewGroups.Count);

            try
            {
                // 1. Try reading official BOM tables on the drawing sheets first
                bool hasBomTable = ReadAllBomTablesOnDrawing(drawing, result, bomItems, componentToPart);

                // 2. Supplement or build expected from referenced assembly
                BuildExpectedFromReferencedAssembly(
                    viewGroups, result, bomItems, componentToPart, hasBomTable);
                if (IsCancellationRequested())
                    return result;

                // 3. Scan all model views on all sheets for balloons
                foreach (DrawingViewGroup group in viewGroups)
                {
                    Application.DoEvents();
                    if (IsCancellationRequested())
                        return result;
                    result.SheetCount++;
                    foreach (SolidWorks.Interop.sldworks.View view in group.Views)
                    {
                        Application.DoEvents();
                        if (IsCancellationRequested())
                            return result;
                        result.ViewCount++;
                        ScanView(view, group.SheetName, bomItems, componentToPart, result);
                    }
                }
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(originalSheet))
                    drawing.ActivateSheet(originalSheet);
            }

            BuildBomSummary(bomItems, result);
            model.GraphicsRedraw2();

            // Construct UnitBalloonCheckResult for this unit
            UnitBalloonCheckResult unitResult = new UnitBalloonCheckResult
            {
                UnitName = result.UnitName,
                DrawingPath = result.DrawingPath,
                SheetCount = result.SheetCount,
                ViewCount = result.ViewCount,
                BomRowCount = result.BomRowCount,
                ExpectedCount = result.ExpectedCount,
                ValidCount = result.ValidCount,
                MissingCount = result.MissingCount,
                MissingItemCount = result.MissingItemCount,
                ExcessCount = result.ExcessCount,
                DuplicateCount = result.DuplicateCount,
                DanglingCount = result.DanglingCount,
                UnknownCount = result.UnknownCount,
                WrongTextCount = result.WrongTextCount,
                BomDataErrorCount = result.BomDataErrorCount,
                TotalBalloonFoundCount = result.TotalBalloonFoundCount
            };

            if (unitResult.MissingItemCount > 0 || unitResult.BomDataErrorCount > 0)
                unitResult.Status = DrawingBomCheckStatus.NG;
            else if (unitResult.DanglingCount > 0 || unitResult.UnknownCount > 0)
                unitResult.Status = DrawingBomCheckStatus.Warning;
            else
                unitResult.Status = DrawingBomCheckStatus.OK;

            unitResult.Rows.AddRange(result.ErrorRows);
            unitResult.DanglingRows.AddRange(result.DanglingRows);
            unitResult.Note = result.BuildMessage();
            result.UnitResults.Add(unitResult);

            result.Message = result.BuildMessage();

            Debug.WriteLine("[CHECK BALLOON] done unit=" + result.UnitName
                + ", status=" + unitResult.Status + ", bomRows=" + result.BomRowCount
                + ", quantity=" + result.ExpectedCount + ", covered=" + result.ValidCount
                + ", missing=" + result.MissingCount + ", excess=" + result.ExcessCount
                + ", duplicate=" + result.DuplicateCount + ", dangling=" + result.DanglingCount
                + ", unknown=" + result.UnknownCount + ", wrong=" + result.WrongTextCount);
            return result;
        }

        public BalloonCheckResult RunBatch(IEnumerable<string> drawingPaths,
            Action<int> beginProgress, Action<int, int> updateProgress, Action finishProgress,
            Func<bool> isCancellationRequested = null)
        {
            BalloonCheckResult combined = new BalloonCheckResult();
            List<string> paths = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (drawingPaths != null)
            {
                foreach (string value in drawingPaths)
                {
                    string path = value ?? "";
                    if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                        paths.Add(path);
                }
            }

            combined.UnitName = paths.Count == 1
                ? Path.GetFileNameWithoutExtension(paths[0])
                : "TẤT CẢ UNIT";
            Debug.WriteLine("[CHECK BALLOON] selected drawings=" + paths.Count
                + ", report=" + combined.UnitName);
            LogInteropIdentity();

            ModelDoc2 original = swApp == null ? null : swApp.ActiveDoc as ModelDoc2;
            HashSet<string> initiallyOpenDocumentPaths = GetOpenDocumentPaths();
            Func<bool> previousCancellation = cancellationRequested;
            cancellationRequested = isCancellationRequested;
            beginProgress?.Invoke(Math.Max(1, paths.Count));
            try
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i];
                    Debug.WriteLine("[CHECK BALLOON] batch " + (i + 1) + "/" + paths.Count
                        + " drawing=" + path);
                    updateProgress?.Invoke(i + 1, paths.Count);
                    Application.DoEvents();
                    if (IsCancellationRequested())
                        break;

                    if (!File.Exists(path))
                    {
                        var failedUnit = new UnitBalloonCheckResult
                        {
                            UnitName = Path.GetFileNameWithoutExtension(path),
                            DrawingPath = path,
                            Status = DrawingBomCheckStatus.NG,
                            BomDataErrorCount = 1,
                            Note = "Không tìm thấy Drawing: " + path
                        };
                        failedUnit.Rows.Add(new BalloonCheckErrorRow
                        {
                            UnitDrawing = failedUnit.UnitName,
                            KetQua = "NG",
                            BoPhanSo = "",
                            ChiTiet = "Không tìm thấy Drawing: " + path
                        });
                        combined.UnitResults.Add(failedUnit);
                        combined.BomDataErrorCount++;
                        continue;
                    }

                    string normalizedPath = NormalizeDocumentPath(path);
                    bool wasOpenBeforeBatch = initiallyOpenDocumentPaths.Contains(normalizedPath);
                    ModelDoc2 drawing = FindOpenDocument(path);
                    bool openedByCommand = false;
                    if (drawing == null)
                    {
                        int openErrors = 0;
                        int openWarnings = 0;
                        int openOptions = (int)swOpenDocOptions_e.swOpenDocOptions_Silent
                            | (int)swOpenDocOptions_e.swOpenDocOptions_LoadModel;
                        drawing = swApp.OpenDoc6(path, (int)swDocumentTypes_e.swDocDRAWING,
                            openOptions, "",
                            ref openErrors, ref openWarnings) as ModelDoc2;
                        openedByCommand = drawing != null
                            && !wasOpenBeforeBatch
                            && !IsSameDocument(drawing, original);
                        Debug.WriteLine("[CHECK BALLOON] OpenDoc6 errors=" + openErrors
                            + ", warnings=" + openWarnings
                            + ", openedByCommand=" + openedByCommand);
                    }
                    if (drawing == null)
                    {
                        var failedUnit = new UnitBalloonCheckResult
                        {
                            UnitName = Path.GetFileNameWithoutExtension(path),
                            DrawingPath = path,
                            Status = DrawingBomCheckStatus.NG,
                            BomDataErrorCount = 1,
                            Note = "Không mở được Drawing để kiểm tra."
                        };
                        failedUnit.Rows.Add(new BalloonCheckErrorRow
                        {
                            UnitDrawing = failedUnit.UnitName,
                            KetQua = "NG",
                            BoPhanSo = "",
                            ChiTiet = "Không mở được Drawing: " + path
                        });
                        combined.UnitResults.Add(failedUnit);
                        combined.BomDataErrorCount++;
                        continue;
                    }

                    try
                    {
                        int activateErrors = 0;
                        swApp.ActivateDoc3(drawing.GetTitle(), false, 0, ref activateErrors);
                        ModelDoc2 activeAfterActivate = swApp.ActiveDoc as ModelDoc2;
                        string targetPath = GetModelPath(drawing);
                        string activePath = GetModelPath(activeAfterActivate);
                        Debug.WriteLine("[CHECK BALLOON] ActivateDoc3 errors=" + activateErrors
                            + ", target=" + targetPath + ", active=" + activePath);

                        bool activatedTarget = activeAfterActivate != null
                            && string.Equals(targetPath, activePath, StringComparison.OrdinalIgnoreCase);
                        bool drawingReady = activatedTarget && WaitForDrawingReady(drawing);
                        if (!drawingReady)
                        {
                            var failedUnit = new UnitBalloonCheckResult
                            {
                                UnitName = Path.GetFileNameWithoutExtension(path),
                                DrawingPath = path,
                                Status = DrawingBomCheckStatus.NG,
                                BomDataErrorCount = 1,
                                Note = activatedTarget
                                    ? "SolidWorks chưa nạp đủ Sheet/View của Drawing để kiểm tra."
                                    : "Không kích hoạt đúng Drawing từ grid."
                            };
                            failedUnit.Rows.Add(new BalloonCheckErrorRow
                            {
                                UnitDrawing = failedUnit.UnitName,
                                KetQua = "NG",
                                BoPhanSo = "",
                                ChiTiet = failedUnit.Note
                            });
                            combined.UnitResults.Add(failedUnit);
                            combined.BomDataErrorCount++;
                            continue;
                        }
                        BalloonCheckResult oneDrawing = Run(drawing);
                        combined.Merge(oneDrawing);
                    }
                    finally
                    {
                        if (openedByCommand)
                        {
                            try { swApp.CloseDoc(drawing.GetTitle()); }
                            catch { }
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    finishProgress?.Invoke();
                }
                finally
                {
                    cancellationRequested = previousCancellation;
                }
            }
            combined.Message = "CHECK BALLOON: "
                + combined.TotalUnits + " Unit | "
                + combined.OkCount + " Đạt (OK) | "
                + combined.NgCount + " Không đạt (NG)"
                + (combined.WarningCount > 0 ? (" | " + combined.WarningCount + " Cảnh báo (Warning)") : "");

            return combined;
        }

        private bool WaitForDrawingReady(ModelDoc2 model)
        {
            DrawingDoc drawing = model as DrawingDoc;
            if (drawing == null)
                return false;
            try { model.ForceRebuild3(false); }
            catch { }

            Stopwatch wait = Stopwatch.StartNew();
            int attempt = 0;
            int lastNamedSheetCount = 0;
            string lastCurrentName = "";
            string lastFirstViewName = "";
            string lastError = "";
            while (wait.Elapsed < TimeSpan.FromSeconds(3))
            {
                if (IsCancellationRequested())
                    return false;
                try
                {
                    if (attempt == 0)
                        LogDrawingApiSnapshot(drawing, "initial");

                    List<DrawingViewGroup> apiViewGroups = GetDrawingViewGroups(drawing, attempt == 0);
                    bool hasModelView = false;
                    foreach (DrawingViewGroup group in apiViewGroups)
                    {
                        if (group.Views.Count > 0)
                        {
                            hasModelView = true;
                            break;
                        }
                    }
                    if (apiViewGroups.Count > 0 && hasModelView)
                    {
                        Debug.WriteLine("[CHECK BALLOON] Drawing ready by GetViews attempt=" + attempt
                            + ", sheets=" + apiViewGroups.Count);
                        return true;
                    }

                    object raw = drawing.GetSheetNames();
                    Array values = raw as Array;
                    int namedSheetCount = 0;
                    if (values != null)
                    {
                        foreach (object value in values)
                        {
                            if (!string.IsNullOrWhiteSpace(Convert.ToString(value)))
                                namedSheetCount++;
                        }
                    }
                    Sheet current = drawing.GetCurrentSheet() as Sheet;
                    string currentName = current == null ? "" : current.GetName() ?? "";

                    if (current == null && values != null)
                    {
                        foreach (object value in values)
                        {
                            string sheetName = Convert.ToString(value);
                            if (string.IsNullOrWhiteSpace(sheetName))
                                continue;
                            drawing.ActivateSheet(sheetName);
                            current = drawing.GetCurrentSheet() as Sheet;
                            currentName = current == null ? "" : current.GetName() ?? "";
                            break;
                        }
                    }

                    SolidWorks.Interop.sldworks.View firstView =
                        drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;

                    lastNamedSheetCount = namedSheetCount;
                    lastCurrentName = currentName;
                    lastFirstViewName = GetViewName(firstView);
                    if ((namedSheetCount > 0 || !string.IsNullOrWhiteSpace(currentName))
                        && current != null && firstView != null)
                    {
                        Debug.WriteLine("[CHECK BALLOON] Drawing ready attempt=" + attempt
                            + ", namedSheets=" + namedSheetCount
                            + ", currentSheet=" + currentName
                            + ", firstView=" + GetViewName(firstView));
                        return true;
                    }

                    if (attempt % 20 == 0)
                    {
                        Debug.WriteLine("[CHECK BALLOON] waiting drawing attempt=" + attempt
                            + ", elapsedMs=" + wait.ElapsedMilliseconds
                            + ", namedSheets=" + namedSheetCount
                            + ", currentSheet=" + currentName
                            + ", firstView=" + lastFirstViewName);
                        if (!string.IsNullOrWhiteSpace(currentName))
                            drawing.ActivateSheet(currentName);
                        try { model.ForceRebuild3(false); }
                        catch { }
                        try { model.GraphicsRedraw2(); }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt % 20 == 0)
                        Debug.WriteLine("[CHECK BALLOON] waiting drawing error=" + ex.Message);
                }
                Application.DoEvents();
                Thread.Sleep(100);
                attempt++;
            }
            Debug.WriteLine("[CHECK BALLOON] Drawing not ready after "
                + wait.ElapsedMilliseconds + " ms: " + model.GetPathName()
                + ", namedSheets=" + lastNamedSheetCount
                + ", currentSheet=" + lastCurrentName
                + ", firstView=" + lastFirstViewName
                + ", lastError=" + lastError);
            return false;
        }

        private List<DrawingViewGroup> GetDrawingViewGroups(DrawingDoc drawing, bool writeLog)
        {
            List<DrawingViewGroup> result = new List<DrawingViewGroup>();
            if (drawing == null)
                return result;

            try
            {
                object rawViews = drawing.GetViews();
                Array groups = rawViews as Array;
                if (groups == null)
                    return result;

                int sheetIndex = 0;
                foreach (object rawGroup in groups)
                {
                    sheetIndex++;
                    Array values = rawGroup as Array;
                    if (values == null || values.Length == 0)
                        continue;

                    DrawingViewGroup group = new DrawingViewGroup();
                    group.SheetName = "Sheet " + sheetIndex;
                    int viewIndex = 0;
                    foreach (object rawView in values)
                    {
                        SolidWorks.Interop.sldworks.View view =
                            rawView as SolidWorks.Interop.sldworks.View;
                        if (view == null)
                            continue;

                        if (viewIndex == 0)
                        {
                            string sheetName = GetViewName(view);
                            if (!string.IsNullOrWhiteSpace(sheetName) && sheetName != "(view)")
                                group.SheetName = sheetName;
                        }
                        else
                        {
                            group.Views.Add(view);
                        }
                        viewIndex++;
                    }
                    result.Add(group);
                }

                if (writeLog)
                {
                    List<string> summary = new List<string>();
                    foreach (DrawingViewGroup group in result)
                        summary.Add(group.SheetName + "=" + group.Views.Count);
                    Debug.WriteLine("[CHECK BALLOON] GetViews groups=" + result.Count
                        + ", modelViews=" + string.Join(",", summary));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON] GetViews ERROR: " + ex.Message);
            }
            return result;
        }

        private void LogInteropIdentity()
        {
            try
            {
                System.Reflection.Assembly interopAssembly = typeof(ModelDoc2).Assembly;
                Debug.WriteLine("[CHECK BALLOON][API] interop=" + interopAssembly.FullName
                    + ", location=" + interopAssembly.Location);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON][API] interop identity error=" + ex.Message);
            }
        }

        private void LogDrawingApiSnapshot(DrawingDoc drawing, string stage)
        {
            if (drawing == null)
                return;

            int sheetCount = -1;
            int viewCount = -1;
            string viewsType = "null";
            int viewGroupCount = -1;
            List<string> groupSizes = new List<string>();
            string error = "";

            try { sheetCount = drawing.GetSheetCount(); }
            catch (Exception ex) { error += " GetSheetCount=" + ex.Message; }

            try { viewCount = drawing.GetViewCount(); }
            catch (Exception ex) { error += " GetViewCount=" + ex.Message; }

            try
            {
                object rawViews = drawing.GetViews();
                viewsType = rawViews == null ? "null" : rawViews.GetType().FullName;
                Array groups = rawViews as Array;
                if (groups != null)
                {
                    viewGroupCount = groups.Length;
                    int index = 0;
                    foreach (object rawGroup in groups)
                    {
                        Array group = rawGroup as Array;
                        groupSizes.Add(index + ":" + (group == null ? -1 : group.Length));
                        index++;
                    }
                }
            }
            catch (Exception ex)
            {
                error += " GetViews=" + ex.Message;
            }

            Debug.WriteLine("[CHECK BALLOON][API] stage=" + stage
                + ", GetSheetCount=" + sheetCount
                + ", GetViewCount=" + viewCount
                + ", GetViewsType=" + viewsType
                + ", groups=" + viewGroupCount
                + ", groupSizes=" + string.Join(",", groupSizes)
                + ", errors=" + error.Trim());
        }

        private string GetModelPath(ModelDoc2 model)
        {
            if (model == null)
                return "";
            try
            {
                string path = model.GetPathName();
                return string.IsNullOrWhiteSpace(path) ? model.GetTitle() ?? "" : path;
            }
            catch { return ""; }
        }

        private string GetDocumentTitle(ModelDoc2 model)
        {
            if (model == null)
                return "";
            try { return model.GetTitle() ?? ""; }
            catch { return ""; }
        }

        private string NormalizeDocumentPath(string path)
        {
            string value = (path ?? "").Trim();
            if (value.Length == 0)
                return "";
            try
            {
                if (Path.IsPathRooted(value))
                    value = Path.GetFullPath(value);
            }
            catch { }
            return value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }

        private List<ModelDoc2> GetOpenDocuments()
        {
            List<ModelDoc2> documents = new List<ModelDoc2>();
            if (swApp == null)
                return documents;
            try
            {
                Array values = ((dynamic)swApp).GetDocuments() as Array;
                if (values == null)
                    return documents;
                foreach (object value in values)
                {
                    ModelDoc2 document = value as ModelDoc2;
                    if (document != null)
                        documents.Add(document);
                }
            }
            catch { }
            return documents;
        }

        private HashSet<string> GetOpenDocumentPaths()
        {
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModelDoc2 document in GetOpenDocuments())
            {
                string path = NormalizeDocumentPath(GetModelPath(document));
                if (path.Length > 0)
                    paths.Add(path);
            }
            return paths;
        }

        private ModelDoc2 FindOpenDocument(string pathOrTitle)
        {
            if (swApp == null || string.IsNullOrWhiteSpace(pathOrTitle))
                return null;
            try
            {
                ModelDoc2 direct = swApp.GetOpenDocumentByName(pathOrTitle) as ModelDoc2;
                if (direct != null)
                    return direct;
            }
            catch { }

            string wanted = NormalizeDocumentPath(pathOrTitle);
            foreach (ModelDoc2 document in GetOpenDocuments())
            {
                if (string.Equals(NormalizeDocumentPath(GetModelPath(document)), wanted,
                    StringComparison.OrdinalIgnoreCase))
                    return document;
            }
            return null;
        }

        private bool IsSameDocument(ModelDoc2 left, ModelDoc2 right)
        {
            if (left == null || right == null)
                return false;
            return string.Equals(
                NormalizeDocumentPath(GetModelPath(left)),
                NormalizeDocumentPath(GetModelPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }

        private void RestoreOriginalDocument(ModelDoc2 original, string originalPath,
            string originalTitle, string originalSheet)
        {
            if (swApp == null)
                return;

            ModelDoc2 target = FindOpenDocument(originalPath);
            if (target == null)
                target = FindOpenDocument(originalTitle);
            if (target == null && original != null)
            {
                try
                {
                    original.GetTitle();
                    target = original;
                }
                catch { }
            }
            if (target == null)
            {
                Debug.WriteLine("[CHECK BALLOON] restore original failed: document is no longer open."
                    + " path=" + originalPath + ", title=" + originalTitle);
                return;
            }

            try
            {
                int activateErrors = 0;
                string title = GetDocumentTitle(target);
                swApp.ActivateDoc3(title, false, 0, ref activateErrors);
                ModelDoc2 active = swApp.ActiveDoc as ModelDoc2;
                DrawingDoc activeDrawing = active as DrawingDoc;
                if (activeDrawing != null && !string.IsNullOrWhiteSpace(originalSheet))
                    activeDrawing.ActivateSheet(originalSheet);
                try { active?.GraphicsRedraw2(); }
                catch { }
                Debug.WriteLine("[CHECK BALLOON] restore original errors=" + activateErrors
                    + ", target=" + originalPath + ", active=" + GetModelPath(active)
                    + ", sheet=" + originalSheet);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON] restore original exception=" + ex.Message);
            }
        }

        private void BuildExpectedFromReferencedAssembly(IEnumerable<DrawingViewGroup> viewGroups,
            BalloonCheckResult result, Dictionary<string, BomItem> bomItems,
            Dictionary<string, string> componentToPart, bool supplementOnly = false)
        {
            ModelDoc2 referencedAssembly = null;
            string referencedConfiguration = "";
            string sourceSheet = "";
            string sourceView = "";

            foreach (DrawingViewGroup group in viewGroups)
            {
                foreach (SolidWorks.Interop.sldworks.View view in group.Views)
                {
                    ModelDoc2 referenced = null;
                    try { referenced = view.ReferencedDocument as ModelDoc2; }
                    catch { }
                    if (referenced != null && referenced.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY)
                    {
                        referencedAssembly = referenced;
                        try { referencedConfiguration = view.ReferencedConfiguration ?? ""; }
                        catch { }
                        sourceSheet = group.SheetName;
                        sourceView = GetViewName(view);
                        break;
                    }
                }
                if (referencedAssembly != null)
                    break;
            }

            if (referencedAssembly == null)
            {
                result.BomDataErrorCount++;
                result.AddRow("KHÔNG CÓ ASSEMBLY", "", "", "", 0, 0, 0,
                    "Không tìm thấy Drawing View gốc tham chiếu assembly.");
                return;
            }

            ConfigurationManager configurationManager = null;
            string originalConfiguration = "";
            try
            {
                configurationManager = referencedAssembly.ConfigurationManager as ConfigurationManager;
                Configuration activeConfiguration = configurationManager == null
                    ? null : configurationManager.ActiveConfiguration as Configuration;
                originalConfiguration = activeConfiguration == null ? "" : activeConfiguration.Name ?? "";
                if (!string.IsNullOrWhiteSpace(referencedConfiguration)
                    && !string.Equals(originalConfiguration, referencedConfiguration, StringComparison.OrdinalIgnoreCase))
                    referencedAssembly.ShowConfiguration2(referencedConfiguration);

                AssemblyDoc assembly = referencedAssembly as AssemblyDoc;
                object[] components = GetTopLevelComponentsForConfiguration(
                    referencedAssembly, referencedConfiguration);
                if (components == null)
                    components = new object[0];

                foreach (object value in components)
                {
                    Application.DoEvents();
                    if (IsCancellationRequested())
                        return;
                    Component2 component = value as Component2;
                    bool include = ShouldIncludeTopLevelComponent(component);
                    if (!include)
                    {
                        Debug.WriteLine("[CHECK BALLOON] expected skip component="
                            + GetComponentDisplayName(component));
                        continue;
                    }

                    string partNumber = GetComponentPartNumber(component).Trim();
                    if (string.IsNullOrWhiteSpace(partNumber))
                        partNumber = GetComponentDisplayName(component);
                    Debug.WriteLine("[CHECK BALLOON] expected include component="
                        + GetComponentDisplayName(component) + ", partNumber=" + partNumber
                        + ", model=" + GetComponentModelKey(component));

                    string normalizedPart = Normalize(partNumber);
                    string componentKey = GetComponentKey(component);
                    string modelKey = GetComponentModelKey(component);

                    if (supplementOnly)
                    {
                        BomItem item;
                        if (bomItems.TryGetValue(normalizedPart, out item))
                        {
                            if (!string.IsNullOrWhiteSpace(componentKey))
                            {
                                item.BomComponentKeys.Add(componentKey);
                                componentToPart[componentKey] = normalizedPart;
                            }
                            if (!string.IsNullOrWhiteSpace(modelKey))
                                componentToPart[modelKey] = normalizedPart;
                        }
                    }
                    else
                    {
                        BomItem item;
                        if (!bomItems.TryGetValue(normalizedPart, out item))
                        {
                            item = new BomItem { PartNumber = partNumber, SheetName = sourceSheet };
                            bomItems.Add(normalizedPart, item);
                        }
                        item.Quantity++;
                        if (!string.IsNullOrWhiteSpace(componentKey))
                        {
                            item.BomComponentKeys.Add(componentKey);
                            componentToPart[componentKey] = normalizedPart;
                        }
                        if (!string.IsNullOrWhiteSpace(modelKey))
                            componentToPart[modelKey] = normalizedPart;
                    }
                }
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(originalConfiguration)
                    && !string.Equals(originalConfiguration, referencedConfiguration, StringComparison.OrdinalIgnoreCase))
                {
                    try { referencedAssembly.ShowConfiguration2(originalConfiguration); }
                    catch { }
                }
            }

            if (!supplementOnly)
                result.BomRowCount = bomItems.Count;
            Debug.WriteLine("[CHECK BALLOON] expected from assembly=" + referencedAssembly.GetPathName()
                + ", configuration=" + referencedConfiguration + ", items=" + bomItems.Count);
        }

        private bool IsCancellationRequested()
        {
            try
            {
                return cancellationRequested != null && cancellationRequested();
            }
            catch
            {
                return false;
            }
        }

        private bool ShouldIncludeTopLevelComponent(Component2 component)
        {
            if (component == null)
                return false;
            if (IsComponentSuppressed(component))
            {
                Debug.WriteLine("[CHECK BALLOON] expected skip suppressed component="
                    + GetComponentDisplayName(component));
                return false;
            }
            try { if (component.IsEnvelope()) return false; }
            catch { }
            try { if (component.ExcludeFromBOM) return false; }
            catch { }
            return true;
        }

        private bool IsComponentSuppressed(Component2 component)
        {
            if (component == null)
                return true;
            try
            {
                int state = component.GetSuppression2();
                return state == (int)swComponentSuppressionState_e.swComponentSuppressed;
            }
            catch { }
            try
            {
                return component.GetSuppression()
                    == (int)swComponentSuppressionState_e.swComponentSuppressed;
            }
            catch
            {
                // An unknown/unloaded state is not proof that the component is
                // suppressed. Keep it instead of deleting a valid BOM item.
                return false;
            }
        }

        private object[] GetTopLevelComponentsForConfiguration(
            ModelDoc2 assemblyModel, string configurationName)
        {
            if (assemblyModel == null)
                return null;

            try
            {
                Configuration configuration = null;
                if (!string.IsNullOrWhiteSpace(configurationName))
                    configuration = assemblyModel.GetConfigurationByName(configurationName) as Configuration;
                if (configuration == null)
                {
                    ConfigurationManager manager = assemblyModel.ConfigurationManager as ConfigurationManager;
                    configuration = manager == null
                        ? null : manager.ActiveConfiguration as Configuration;
                }

                Component2 root = configuration == null
                    ? null : configuration.GetRootComponent3(true) as Component2;
                object[] children = root == null ? null : root.GetChildren() as object[];
                if (children != null)
                {
                    Debug.WriteLine("[CHECK BALLOON] configuration tree="
                        + (configuration == null ? "" : configuration.Name)
                        + ", top components=" + children.Length);
                    return children;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON] configuration tree failed=" + ex.Message);
            }

            AssemblyDoc assembly = assemblyModel as AssemblyDoc;
            return assembly == null ? null : assembly.GetComponents(true) as object[];
        }

        private bool IsComponentOrAncestorSuppressed(Component2 component)
        {
            Component2 current = component;
            int depth = 0;
            while (current != null && depth++ < 32)
            {
                if (IsComponentSuppressed(current))
                    return true;
                try { current = current.GetParent() as Component2; }
                catch { current = null; }
            }
            return false;
        }

        private List<IBomTableAnnotation> GetAllBomTables(DrawingDoc drawing)
        {
            List<IBomTableAnnotation> tables = new List<IBomTableAnnotation>();
            if (drawing == null) return tables;
            HashSet<ITableAnnotation> seen = new HashSet<ITableAnnotation>();
            try
            {
                SolidWorks.Interop.sldworks.View view = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
                while (view != null)
                {
                    ITableAnnotation table = null;
                    try { table = view.GetFirstTableAnnotation() as ITableAnnotation; }
                    catch { }
                    while (table != null)
                    {
                        if (seen.Add(table))
                        {
                            IBomTableAnnotation bom = table as IBomTableAnnotation;
                            if (bom != null)
                                tables.Add(bom);
                        }
                        try { table = table.GetNext() as ITableAnnotation; }
                        catch { table = null; }
                    }
                    try { view = view.GetNextView() as SolidWorks.Interop.sldworks.View; }
                    catch { view = null; }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON] GetAllBomTables error=" + ex.Message);
            }
            return tables;
        }

        private bool ReadAllBomTablesOnDrawing(DrawingDoc drawing, BalloonCheckResult result,
            Dictionary<string, BomItem> bomItems, Dictionary<string, string> componentToPart)
        {
            if (drawing == null) return false;
            List<IBomTableAnnotation> tables = GetAllBomTables(drawing);
            if (tables == null || tables.Count == 0) return false;

            int loadedRows = 0;
            foreach (IBomTableAnnotation bom in tables)
            {
                ITableAnnotation table = bom as ITableAnnotation;
                if (table == null) continue;

                string sheetName = "";
                try
                {
                    Annotation ann = table != null ? table.GetAnnotation() as Annotation : null;
                    SolidWorks.Interop.sldworks.View view = ann == null ? null : ((dynamic)ann).GetSheet() as SolidWorks.Interop.sldworks.View;
                    sheetName = view == null ? "" : view.Name ?? "";
                }
                catch { }

                int partCol = FindColumnIndex(table, "部品番号", "図面番号", "図番", "PART NO", "PART NUMBER", "PARTNO", "品名", "ITEM");
                int qtyCol = FindColumnIndex(table, "個数", "数量", "QTY", "QTY.", "QUANTITY", "数");
                int itemNoCol = FindColumnIndex(table, "INO", "ITEM NO", "ITEM NO.", "ITEMNO", "項番", "番号", "NO", "NO.");

                if (partCol < 0 || qtyCol < 0)
                    continue;

                for (int r = 1; r < table.RowCount; r++)
                {
                    string partNumber = SafeCellText(table, r, partCol).Trim();
                    if (string.IsNullOrWhiteSpace(partNumber))
                        continue;

                    string qtyText = SafeCellText(table, r, qtyCol);
                    int qty;
                    if (!TryParseQuantity(qtyText, out qty) || qty <= 0)
                        qty = 1;

                    string itemNo = itemNoCol >= 0 ? SafeCellText(table, r, itemNoCol).Trim() : "";
                    string normalizedPart = Normalize(partNumber);
                    BomItem item;
                    if (!bomItems.TryGetValue(normalizedPart, out item))
                    {
                        item = new BomItem
                        {
                            PartNumber = partNumber,
                            ItemNumber = itemNo,
                            SheetName = string.IsNullOrWhiteSpace(sheetName) ? "Sheet 1" : sheetName,
                            Quantity = 0
                        };
                        bomItems.Add(normalizedPart, item);
                    }
                    if (!string.IsNullOrWhiteSpace(itemNo) && string.IsNullOrWhiteSpace(item.ItemNumber))
                        item.ItemNumber = itemNo;
                    item.Quantity += qty;
                    loadedRows++;

                    object[] components = null;
                    try { components = bom.GetComponents2(r, "") as object[]; }
                    catch { }
                    if (components != null)
                    {
                        foreach (object value in components)
                        {
                            Component2 comp = value as Component2;
                            if (comp == null) continue;
                            string key = GetComponentKey(comp);
                            if (!string.IsNullOrWhiteSpace(key))
                            {
                                item.BomComponentKeys.Add(key);
                                componentToPart[key] = normalizedPart;
                            }
                            string modelKey = GetComponentModelKey(comp);
                            if (!string.IsNullOrWhiteSpace(modelKey))
                                componentToPart[modelKey] = normalizedPart;
                        }
                    }
                }
            }

            if (loadedRows > 0)
            {
                result.BomRowCount = bomItems.Count;
                Debug.WriteLine("[CHECK BALLOON] loaded from sheet BOM tables: items=" + bomItems.Count);
                return true;
            }
            return false;
        }

        private int FindColumnIndex(ITableAnnotation table, params string[] candidateNames)
        {
            if (table == null || candidateNames == null) return -1;
            for (int col = 0; col < table.ColumnCount; col++)
            {
                string header = Normalize(SafeCellText(table, 0, col)).ToUpperInvariant();
                foreach (string candidate in candidateNames)
                {
                    if (header == Normalize(candidate).ToUpperInvariant())
                        return col;
                }
            }
            return -1;
        }

        private void ReadBomTablesOnCurrentSheet(DrawingDoc drawing, BalloonCheckResult result,
            Dictionary<string, BomItem> bomItems, Dictionary<string, string> componentToPart, string sheet)
        {
            ReadAllBomTablesOnDrawing(drawing, result, bomItems, componentToPart);
        }

        private void ReadBomTable(ITableAnnotation table, BalloonCheckResult result,
            Dictionary<string, BomItem> bomItems, Dictionary<string, string> componentToPart, string sheet)
        {
            IBomTableAnnotation bom = table as IBomTableAnnotation;
            if (bom == null)
                return;

            int partColumn = FindColumn(table, "部品番号");
            int quantityColumn = FindColumn(table, "個数");
            if (quantityColumn < 0)
                quantityColumn = FindColumn(table, "数量");
            if (partColumn < 0 || quantityColumn < 0)
            {
                result.BomDataErrorCount++;
                result.AddRow("LỖI BOM", sheet, "", "", 0, 0, 0,
                    "Bảng BOM không có đủ cột 部品番号 và 個数/数量.");
                return;
            }

            for (int row = 1; row < table.RowCount; row++)
            {
                string partNumber = SafeCellText(table, row, partColumn).Trim();
                int quantity;
                if (string.IsNullOrWhiteSpace(partNumber))
                    continue;
                if (!TryParseQuantity(SafeCellText(table, row, quantityColumn), out quantity))
                {
                    result.BomDataErrorCount++;
                    result.AddRow("LỖI BOM", sheet, "", partNumber, 0, 0, 0,
                        "Không đọc được 数量 ở dòng BOM " + (row + 1) + ".");
                    continue;
                }

                string normalizedPart = Normalize(partNumber);
                BomItem item;
                if (!bomItems.TryGetValue(normalizedPart, out item))
                {
                    item = new BomItem { PartNumber = partNumber, SheetName = sheet };
                    bomItems.Add(normalizedPart, item);
                }
                item.Quantity += quantity;
                result.BomRowCount++;

                object[] components = null;
                try { components = bom.GetComponents2(row, "") as object[]; }
                catch { }
                if (components == null)
                    continue;
                foreach (object value in components)
                {
                    Component2 component = value as Component2;
                    string key = GetComponentKey(component);
                    if (string.IsNullOrWhiteSpace(key))
                        continue;
                    item.BomComponentKeys.Add(key);
                    componentToPart[key] = normalizedPart;
                    string modelKey = GetComponentModelKey(component);
                    if (!string.IsNullOrWhiteSpace(modelKey))
                        componentToPart[modelKey] = normalizedPart;
                }
            }
        }

        private void ScanView(SolidWorks.Interop.sldworks.View view, string sheet,
            Dictionary<string, BomItem> bomItems, Dictionary<string, string> componentToPart,
            BalloonCheckResult result)
        {
            string viewName = GetViewName(view);
            int balloonCount = 0;
            Note note = null;
            try { note = view.GetFirstNote() as Note; }
            catch { }
            while (note != null)
            {
                Note next = null;
                try { next = note.GetNext() as Note; }
                catch { }

                if (IsBomBalloon(note))
                {
                    string balloonText = GetBalloonText(note).Trim();
                    Annotation annotation = null;
                    try { annotation = note.GetAnnotation() as Annotation; }
                    catch { }
                    Component2 component = GetAttachedComponent(annotation, view);

                    if (component == null)
                    {
                        // Check if balloon text directly matches any bomItem or itemNo before declaring it dangling
                        BomItem directItem = null;
                        if (!string.IsNullOrWhiteSpace(balloonText))
                        {
                            bomItems.TryGetValue(Normalize(balloonText), out directItem);
                            if (directItem == null)
                            {
                                foreach (var b in bomItems.Values)
                                {
                                    if (!string.IsNullOrWhiteSpace(b.ItemNumber) &&
                                        string.Equals(Normalize(b.ItemNumber), Normalize(balloonText), StringComparison.OrdinalIgnoreCase))
                                    {
                                        directItem = b;
                                        break;
                                    }
                                }
                            }
                        }

                        int attachedCount = 0;
                        try { object[] att = GetAttachedEntities(annotation); attachedCount = att != null ? att.Length : 0; }
                        catch { }

                        if (directItem != null && attachedCount > 0)
                        {
                            balloonCount++;
                            result.TotalBalloonFoundCount++;
                            directItem.TotalBalloonCount++;
                            directItem.FoundViews.Add(viewName);
                            note = next;
                            continue;
                        }

                        result.DanglingCount++;
                        result.AddDanglingRow(result.UnitName, sheet, viewName, balloonText,
                            "Leader không còn trỏ vào component (Dangling).");
                        note = next;
                        continue;
                    }

                    if (IsComponentOrAncestorSuppressed(component))
                    {
                        Debug.WriteLine("[CHECK BALLOON] ignore balloon on suppressed component="
                            + GetComponentDisplayName(component) + ", view=" + viewName);
                        note = next;
                        continue;
                    }

                    balloonCount++;
                    result.TotalBalloonFoundCount++;

                    Component2 matchedComponent;
                    BomItem item = ResolveExpectedItem(
                        component, bomItems, componentToPart, out matchedComponent);
                    if (item == null && !string.IsNullOrWhiteSpace(balloonText))
                    {
                        bomItems.TryGetValue(Normalize(balloonText), out item);
                        if (item == null)
                        {
                            foreach (var b in bomItems.Values)
                            {
                                if (!string.IsNullOrWhiteSpace(b.ItemNumber) &&
                                    string.Equals(Normalize(b.ItemNumber), Normalize(balloonText), StringComparison.OrdinalIgnoreCase))
                                {
                                    item = b;
                                    break;
                                }
                            }
                        }
                    }

                    if (item == null)
                    {
                        result.UnknownCount++;
                        result.AddDanglingRow(result.UnitName, sheet, viewName, balloonText,
                            "Balloon trỏ vào " + GetComponentDisplayName(component) + " nhưng không thuộc danh mục Assembly/BOM.");
                        note = next;
                        continue;
                    }

                    item.TotalBalloonCount++;
                    item.FoundViews.Add(viewName);
                }
                note = next;
            }
            Debug.WriteLine("[CHECK BALLOON] scan sheet=" + sheet + ", view=" + viewName
                + ", balloons=" + balloonCount);
        }

        private void BuildBomSummary(Dictionary<string, BomItem> bomItems, BalloonCheckResult result)
        {
            List<BomItem> sortedItems = new List<BomItem>(bomItems.Values);
            sortedItems.Sort(delegate(BomItem left, BomItem right)
            {
                return ComparePartNumbers(left == null ? "" : left.PartNumber,
                    right == null ? "" : right.PartNumber);
            });

            foreach (BomItem item in sortedItems)
            {
                int required = item.Quantity;
                int actual = item.TotalBalloonCount;
                int diff = actual - required;

                result.ExpectedCount += required;
                result.ValidCount += Math.Min(actual, required);

                string viewsString = item.FoundViews.Count > 0
                    ? string.Join(", ", item.FoundViews)
                    : "(Chưa có)";

                string status;
                string detail;

                if (actual < required)
                {
                    status = "NG";
                    int missing = required - actual;
                    result.MissingCount += missing;
                    result.MissingItemCount++;

                    detail = actual == 0
                        ? "CHƯA ĐÁNH BALLOON (0/" + required + ")"
                        : "THIẾU " + missing + " BALLOON (" + actual + "/" + required + ")";
                }
                else
                {
                    status = "OK";
                    if (actual == required)
                    {
                        detail = "Đủ balloon (" + actual + "/" + required + ")";
                    }
                    else
                    {
                        int excess = actual - required;
                        result.ExcessCount += excess;
                        // Balloon đánh dư không sao, kết quả vẫn OK
                        detail = "Đủ balloon (" + actual + "/" + required + " - Dư " + excess + " bóng)";
                    }
                }

                result.AddRow(status, item.SheetName, viewsString, item.PartNumber,
                    required, actual, detail, item.ItemNumber);
            }

            if (bomItems.Count == 0)
            {
                result.BomDataErrorCount++;
                result.AddRow("LỖI DỮ LIỆU", "", "", "", 0, 0,
                    "Không lấy được danh mục chi tiết từ assembly/BOM của Drawing.");
            }
        }

        private void MarkMissingComponents(ModelDoc2 drawingModel,
            IEnumerable<DrawingViewGroup> viewGroups,
            Dictionary<string, BomItem> bomItems,
            BalloonCheckResult result)
        {
            // Da luoc bo de khong boi xanh man hinh va khong chen dong loi gia
        }

        private BomItem ResolveExpectedItem(Component2 component,
            Dictionary<string, BomItem> bomItems, Dictionary<string, string> componentToPart,
            out Component2 matchedComponent)
        {
            matchedComponent = null;
            Component2 current = component;
            int depth = 0;
            while (current != null && depth++ < 32)
            {
                string normalizedPart;
                BomItem item;
                string componentKey = GetComponentKey(current);
                if (!string.IsNullOrWhiteSpace(componentKey)
                    && componentToPart.TryGetValue(componentKey, out normalizedPart)
                    && bomItems.TryGetValue(normalizedPart, out item))
                {
                    matchedComponent = current;
                    return item;
                }

                string modelKey = GetComponentModelKey(current);
                if (!string.IsNullOrWhiteSpace(modelKey)
                    && componentToPart.TryGetValue(modelKey, out normalizedPart)
                    && bomItems.TryGetValue(normalizedPart, out item))
                {
                    matchedComponent = current;
                    return item;
                }

                string partNumber = GetComponentPartNumber(current);
                if (!string.IsNullOrWhiteSpace(partNumber)
                    && bomItems.TryGetValue(Normalize(partNumber), out item))
                {
                    matchedComponent = current;
                    return item;
                }

                try { current = current.GetParent() as Component2; }
                catch { current = null; }
            }
            return null;
        }

        private int ComparePartNumbers(string left, string right)
        {
            string[] leftParts = Regex.Split(left ?? "", "(\\d+)");
            string[] rightParts = Regex.Split(right ?? "", "(\\d+)");
            int count = Math.Min(leftParts.Length, rightParts.Length);
            for (int i = 0; i < count; i++)
            {
                int leftNumber;
                int rightNumber;
                bool leftIsNumber = int.TryParse(leftParts[i], out leftNumber);
                bool rightIsNumber = int.TryParse(rightParts[i], out rightNumber);
                int comparison = leftIsNumber && rightIsNumber
                    ? leftNumber.CompareTo(rightNumber)
                    : string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase);
                if (comparison != 0)
                    return comparison;
            }
            return leftParts.Length.CompareTo(rightParts.Length);
        }

        private bool IsBomBalloon(Note note)
        {
            try { return ((dynamic)note).IsBomBalloon(); }
            catch { return false; }
        }

        private string GetBalloonText(Note note)
        {
            try { return Convert.ToString(((dynamic)note).GetBomBalloonText(true)) ?? ""; }
            catch { }
            try { return Convert.ToString(((dynamic)note).GetText()) ?? ""; }
            catch { return ""; }
        }

        private Component2 GetAttachedComponent(Annotation annotation, SolidWorks.Interop.sldworks.View view)
        {
            if (annotation == null)
                return null;
            object[] entities = GetAttachedEntities(annotation);
            if (entities == null || entities.Length == 0)
                return null;
            foreach (object value in entities)
            {
                Entity entity = value as Entity;
                if (entity != null)
                {
                    Component2 component = null;
                    if (view != null)
                    {
                        try
                        {
                            DrawingComponent dc = entity.GetDrawingComponent(view) as DrawingComponent;
                            component = dc == null ? null : dc.Component as Component2;
                        }
                        catch { }
                        if (component == null)
                        {
                            try
                            {
                                SolidWorks.Interop.sldworks.View baseView = view.GetBaseView() as SolidWorks.Interop.sldworks.View;
                                if (baseView != null)
                                {
                                    DrawingComponent dc = entity.GetDrawingComponent(baseView) as DrawingComponent;
                                    component = dc == null ? null : dc.Component as Component2;
                                }
                            }
                            catch { }
                        }
                    }
                    if (component == null)
                    {
                        try { component = entity.GetComponent() as Component2; }
                        catch { }
                    }
                    if (component != null)
                        return component;
                }
                DrawingComponent drawingComponent = value as DrawingComponent;
                if (drawingComponent != null)
                {
                    try
                    {
                        Component2 component = drawingComponent.Component as Component2;
                        if (component != null)
                            return component;
                    }
                    catch { }
                }
            }
            return null;
        }

        private object[] GetAttachedEntities(Annotation annotation)
        {
            if (annotation == null)
                return null;
            object raw = null;
            try { raw = ((dynamic)annotation).GetAttachedEntities3(); }
            catch { }
            if (raw == null)
            {
                try { raw = ((dynamic)annotation).GetAttachedEntities2(); }
                catch { }
            }
            if (raw == null)
            {
                try { raw = ((dynamic)annotation).GetAttachedEntities(); }
                catch { }
            }
            if (raw == null)
                return null;

            Array arr = raw as Array;
            if (arr != null)
            {
                object[] list = new object[arr.Length];
                int idx = 0;
                foreach (object o in arr)
                    list[idx++] = o;
                return list;
            }
            return raw as object[];
        }

        private string GetComponentPartNumber(Component2 component)
        {
            if (component == null)
                return "";
            ModelDoc2 model = null;
            bool openedForProperty = false;
            try
            {
                string configuration = "";
                string path = "";
                try { configuration = component.ReferencedConfiguration ?? ""; }
                catch { }
                try { model = component.GetModelDoc2() as ModelDoc2; }
                catch { }
                try { path = component.GetPathName() ?? ""; }
                catch { }

                if (model == null && !string.IsNullOrWhiteSpace(path))
                {
                    model = swApp.GetOpenDocumentByName(path) as ModelDoc2;
                    if (model == null)
                    {
                        int errors = 0;
                        int warnings = 0;
                        int documentType = string.Equals(Path.GetExtension(path), ".SLDASM",
                            StringComparison.OrdinalIgnoreCase)
                            ? (int)swDocumentTypes_e.swDocASSEMBLY
                            : (int)swDocumentTypes_e.swDocPART;
                        model = OpenComponentDocumentSilently(
                            path, documentType, ref errors, ref warnings);
                        openedForProperty = model != null;
                    }
                }
                if (model == null)
                    return "";
                string value = ReadCustomProperty(model, configuration, "部品番号");
                if (string.IsNullOrWhiteSpace(value))
                    value = ReadCustomProperty(model, "", "部品番号");
                if (string.IsNullOrWhiteSpace(value))
                {
                    if (!string.IsNullOrWhiteSpace(path))
                        value = Path.GetFileNameWithoutExtension(path);
                    else
                        value = GetComponentDisplayName(component);
                }
                return value ?? "";
            }
            catch { return ""; }
            finally
            {
                if (openedForProperty && model != null)
                {
                    try { swApp.CloseDoc(model.GetTitle()); }
                    catch { }
                }
            }
        }

        private ModelDoc2 OpenComponentDocumentSilently(
            string path,
            int documentType,
            ref int errors,
            ref int warnings)
        {
            if (swApp == null || string.IsNullOrWhiteSpace(path))
                return null;

            ModelDoc2 alreadyOpen = swApp.GetOpenDocumentByName(path) as ModelDoc2;
            if (alreadyOpen != null)
                return alreadyOpen;

            bool visibilityChanged = false;
            try
            {
                // Silent suppresses dialogs; DocumentVisible(false) also prevents
                // the component document from appearing while its properties are read.
                swApp.DocumentVisible(false, documentType);
                visibilityChanged = true;

                ModelDoc2 opened = swApp.OpenDoc6(
                    path,
                    documentType,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    "",
                    ref errors,
                    ref warnings) as ModelDoc2;
                Debug.WriteLine("[CHECK BALLOON] silent component open type=" + documentType
                    + ", errors=" + errors + ", warnings=" + warnings + ", path=" + path);
                return opened;
            }
            finally
            {
                if (visibilityChanged)
                {
                    try { swApp.DocumentVisible(true, documentType); }
                    catch { }
                }
            }
        }

        private string ReadCustomProperty(ModelDoc2 model, string configuration, string propertyName)
        {
            try
            {
                CustomPropertyManager manager = model.Extension.get_CustomPropertyManager(configuration ?? "");
                string raw = "";
                string resolved = "";
                bool wasResolved = false;
                bool link = false;
                ((dynamic)manager).Get6(propertyName, false, out raw, out resolved, out wasResolved, out link);
                return string.IsNullOrWhiteSpace(resolved) ? raw ?? "" : resolved;
            }
            catch { return ""; }
        }

        private int FindColumn(ITableAnnotation table, string name)
        {
            string wanted = Normalize(name);
            for (int column = 0; column < table.ColumnCount; column++)
            {
                if (string.Equals(Normalize(SafeCellText(table, 0, column)), wanted,
                    StringComparison.OrdinalIgnoreCase))
                    return column;
            }
            return -1;
        }

        private string SafeCellText(ITableAnnotation table, int row, int column)
        {
            try { return table == null || column < 0 ? "" : table.get_Text(row, column) ?? ""; }
            catch { return ""; }
        }

        private bool TryParseQuantity(string value, out int quantity)
        {
            quantity = 0;
            string text = (value ?? "").Trim().Replace(",", "");
            double number;
            if (!double.TryParse(text, out number) || number < 0)
                return false;
            quantity = Convert.ToInt32(number);
            return true;
        }

        private string GetCurrentSheetName(DrawingDoc drawing)
        {
            try
            {
                Sheet sheet = drawing.GetCurrentSheet() as Sheet;
                return sheet == null ? "" : sheet.GetName() ?? "";
            }
            catch { return ""; }
        }

        private List<string> GetDrawingSheetNames(DrawingDoc drawing)
        {
            List<string> names = new List<string>();
            if (drawing == null)
                return names;
            try
            {
                object raw = drawing.GetSheetNames();
                Array values = raw as Array;
                if (values != null)
                {
                    foreach (object value in values)
                    {
                        string name = Convert.ToString(value);
                        if (!string.IsNullOrWhiteSpace(name))
                            names.Add(name);
                    }
                }
                Debug.WriteLine("[CHECK BALLOON] GetSheetNames type="
                    + (raw == null ? "null" : raw.GetType().FullName)
                    + ", count=" + names.Count);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON] GetSheetNames ERROR: " + ex.Message);
            }
            if (names.Count == 0)
            {
                string current = GetCurrentSheetName(drawing);
                if (!string.IsNullOrWhiteSpace(current))
                    names.Add(current);
            }
            return names;
        }

        private string GetDocumentDisplayName(ModelDoc2 model)
        {
            if (model == null)
                return "";
            try
            {
                string path = model.GetPathName();
                if (!string.IsNullOrWhiteSpace(path))
                    return Path.GetFileNameWithoutExtension(path);
                return model.GetTitle() ?? "";
            }
            catch { return ""; }
        }

        private string GetViewName(SolidWorks.Interop.sldworks.View view)
        {
            try { return view == null ? "(view)" : view.Name ?? "(view)"; }
            catch { return "(view)"; }
        }

        private string Normalize(string value)
        {
            return (value ?? "").Replace(" ", "").Replace("　", "")
                .Replace("\r", "").Replace("\n", "").Trim();
        }

        private bool IsPropertyLinkText(string value)
        {
            string text = (value ?? "").Trim();
            return text.StartsWith("$PRP", StringComparison.OrdinalIgnoreCase);
        }

        private string GetComponentModelKey(Component2 component)
        {
            if (component == null)
                return "";
            string path = "";
            string configuration = "";
            try { path = component.GetPathName() ?? ""; }
            catch { }
            try { configuration = component.ReferencedConfiguration ?? ""; }
            catch { }
            if (string.IsNullOrWhiteSpace(path))
                return "";
            return "MODEL|" + path.Trim().ToUpperInvariant() + "|"
                + configuration.Trim().ToUpperInvariant();
        }

        private string GetComponentKey(Component2 component)
        {
            if (component == null)
                return "";
            string name = "";
            string path = "";
            string configuration = "";
            try { name = component.Name2 ?? ""; }
            catch { }
            try { path = component.GetPathName() ?? ""; }
            catch { }
            try { configuration = component.ReferencedConfiguration ?? ""; }
            catch { }
            return path.Trim().ToUpperInvariant() + "|" + configuration.Trim().ToUpperInvariant()
                + "|" + name.Trim().ToUpperInvariant();
        }

        private string GetComponentDisplayName(Component2 component)
        {
            if (component == null)
                return "(unknown)";
            try { return component.Name2 ?? component.GetPathName() ?? "(unknown)"; }
            catch { return "(unknown)"; }
        }

        private sealed class BomItem
        {
            public string ItemNumber { get; set; } = "";
            public string PartNumber { get; set; }
            public string SheetName { get; set; }
            public int Quantity { get; set; }
            public int TotalBalloonCount { get; set; }
            public int DuplicateBalloonCount { get; set; }
            public int WrongTextCount { get; set; }
            public HashSet<string> FoundViews { get; private set; }
            public HashSet<string> BomComponentKeys { get; private set; }
            public HashSet<string> BalloonComponentKeys { get; private set; }

            public BomItem()
            {
                FoundViews = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                BomComponentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                BalloonComponentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
