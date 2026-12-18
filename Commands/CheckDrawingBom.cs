using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using ADDIN.Commands.DxfChecking;

namespace ADDIN.Commands
{
    public enum DrawingBomCheckStatus
    {
        OK,
        NG,
        Warning,
        NotApplicable
    }

    // Link integrity must be checked independently of displayed values.
    internal enum DrawingGobanLinkAuditState
    {
        NotApplicable,
        Valid,
        Invalid,
        Unavailable,
        Ambiguous
    }

    internal sealed class DrawingValueLocation
    {
        public double X { get; set; }
        public double Y { get; set; }
        public string ViewName { get; set; } = "";
        public string SheetName { get; set; } = "";
        public string Text { get; set; } = "";
    }

    internal sealed class DrawingDisplayedData
    {
        public Dictionary<string, DrawingValueLocation> ValueLocations
        { get; } = new Dictionary<string, DrawingValueLocation>();

        // 4 trường cốt lõi (Cụm góc dưới bên phải)
        public string PartNumber { get; set; } = "";
        public string Width { get; set; } = "";
        public string Length { get; set; } = "";
        public string Quantity { get; set; } = "";

        public string PartNumberRaw { get; set; } = "";
        public string WidthRaw { get; set; } = "";
        public string LengthRaw { get; set; } = "";
        public string QuantityRaw { get; set; } = "";

        public string PartNumberSource { get; set; } = "MANUAL_OR_STATIC";
        public string WidthSource { get; set; } = "MANUAL_OR_STATIC";
        public string LengthSource { get; set; } = "MANUAL_OR_STATIC";
        public string QuantitySource { get; set; } = "MANUAL_OR_STATIC";

        // Cụm góc dưới bên phải (Bảng 合番)
        public string Goban { get; set; } = "";
        // True only if Drawing itself contains an unresolved display link in
        // the 合番 value cell. This is not a real empty user-entered string.
        public bool GobanDisplayUnavailable { get; set; }
        public DrawingGobanLinkAuditState GobanLinkAuditState { get; set; } =
            DrawingGobanLinkAuditState.NotApplicable;
        public string GobanLinkRawExpression { get; set; } = "";
        public int GobanLinkTableIndex { get; set; } = -1;

        // Cụm góc dưới bên trái (Tên file & DXF)
        public string PartFileName { get; set; } = "";
        public string DxfFileName { get; set; } = "";

        // Cụm góc trên bên trái (Khung tên công trình)
        public string Material { get; set; } = "";
        public string Thickness { get; set; } = "";
        public string Finish { get; set; } = "";
        public string ProductName { get; set; } = "";
        public string SiteName { get; set; } = "";
        public string JobNo { get; set; } = "";
        public string TehaiNo { get; set; } = "";

        public bool HeaderFound { get; set; }
        public double HeaderY { get; set; }
    }

    internal sealed class DrawingBomFieldResult
    {
        public string FieldName { get; set; } = "";
        public string BomValue { get; set; } = "";
        public string DrawingValue { get; set; } = "";
        public string Source { get; set; } = "MANUAL_OR_STATIC";
        public DrawingBomCheckStatus Status { get; set; } = DrawingBomCheckStatus.OK;
        public string Message { get; set; } = "";

        public bool HasDrawingLocation { get; set; }
        public double DrawingX { get; set; }
        public double DrawingY { get; set; }
        public string DrawingViewName { get; set; } = "";
    }

    internal sealed class DrawingPropertyLinkReportRow
    {
        public string FieldName { get; set; } = "";
        public string DisplayOrReferenceValue { get; set; } = "";
        public string DisplayOrReferenceSource { get; set; } = "";
        public string DrawingRaw { get; set; } = "";
        public string PropertyValue { get; set; } = "";
        public string BomValue { get; set; } = "";
        public DrawingBomCheckStatus LinkStatus { get; set; } = DrawingBomCheckStatus.Warning;
        public DrawingBomCheckStatus PropertyStatus { get; set; } = DrawingBomCheckStatus.Warning;
        public DrawingBomCheckStatus DisplayStatus { get; set; } = DrawingBomCheckStatus.Warning;
        public string Note { get; set; } = "";
    }

    internal sealed class ModelPropertyLinkAudit
    {
        public string PropertyName { get; set; } = "";
        public string RawExpression { get; set; } = "";
        public string ResolvedValue { get; set; } = "";
        public string Scope { get; set; } = "";
        public bool Exists { get; set; }
        public bool IsLinked { get; set; }
    }

    internal sealed class DrawingCheckItemResult
    {
        public int BomRowIndex { get; set; } = -1;
        public string BomItemNumber { get; set; } = "";
        public string PartNumber { get; set; } = "";
        public string Component { get; set; } = "";
        public string PartPath { get; set; } = "";
        public string DrawingPath { get; set; } = "";
        public string Goban { get; set; } = "";
        public bool IsSharedUnitConsumer { get; set; }
        public string SharedDrawingBaseComponent { get; set; } = "";
        public DrawingBomCheckStatus Status { get; set; } = DrawingBomCheckStatus.OK;
        public List<DrawingBomFieldResult> Fields { get; } = new List<DrawingBomFieldResult>();
        public string Note { get; set; } = "";
        public List<DrawingPropertyLinkReportRow> PropertyLinkRows { get; } =
            new List<DrawingPropertyLinkReportRow>();
    }

    internal sealed class DrawingBatchCheckResult
    {
        public List<DrawingCheckItemResult> Items { get; } = new List<DrawingCheckItemResult>();
        public List<SharedUnitMergeGroup> SharedMergeGroups { get; } = new List<SharedUnitMergeGroup>();
        public List<SharedUnitMergeMember> BomUnitCatalog { get; } = new List<SharedUnitMergeMember>();
        public int TotalSelected { get; set; }
        public int ProcessedCount { get; set; }
        public bool Canceled { get; set; }
        public string Message { get; set; } = "";
        public string ReportPath { get; set; } = "";
        public string ReportDirectory { get; set; } = "";

        public int OkCount
        {
            get
            {
                int c = 0;
                foreach (var it in Items) if (it.Status == DrawingBomCheckStatus.OK) c++;
                return c;
            }
        }

        public int NgCount
        {
            get
            {
                int c = 0;
                foreach (var it in Items) if (it.Status == DrawingBomCheckStatus.NG) c++;
                return c;
            }
        }

        public int WarningCount
        {
            get
            {
                int c = 0;
                foreach (var it in Items) if (it.Status == DrawingBomCheckStatus.Warning) c++;
                return c;
            }
        }
    }

    internal class CheckDrawingBom
    {
        // TABLE PARSING RULES (2026-09):
        // - Không dùng tọa độ để NHẬN DIỆN table/cell.
        // - Nhận diện bằng header + row + column + linked property.
        // - X/Y chỉ dùng sau cùng cho Navigate NG.
        // - Part Drawing hỗ trợ 2 dạng 合番/数量:
        //     A) 合番 | 数量 với nhiều data row.
        //     B) 合番 | BR-02:35枚.
        // - Assembly summary không hard-code row=1.
        // - 数量 của cả COMPONENT và UNIT: Drawing ↔ đúng dòng SolidWorks BOM.
        //   Không dùng Custom Property 数量/Qty của 3D Part/Assembly làm Expected.
        private readonly ISldWorks swApp;
        private readonly DataGridView bomGrid;
        // Diagnostic-only switch: strictly hidden Drawing API, not the native UI hook.
        private bool strictHiddenBatch;
        // Probe at most one linked-Goban Drawing table export per batch.
        // Result is diagnostic evidence only, never a BOM comparison source.
        private bool gobanTableExportProbeDone;

        // Per-batch UNIT / Assembly context (strictly .SLDASM only; never used for Part .SLDPRT).
        private UnitAssemblyIndex activeUnitAssemblyIndex;
        private Dictionary<string, List<UnitDrawingCoverageEntry>> activeUnitDrawingCoverage;
        private HashSet<string> activeScannedUnitDrawingPaths;
        private Dictionary<string, TableDiagnosticInfo> activeOutsideSheetSummaryTables;
        private Dictionary<string, List<UnitDrawingCoverageEntry>> activeOutsideSheetCoverageByGoban;
        private HashSet<string> activeMissingSummaryTableDrawings;


        private const double NumericTolerance = 0.01; // 0.01 mm tolerance cho W, L, 板厚
        private const double HeaderYBandTolerance = 0.010; // 10mm band độ chênh Y giữa các Header
        private const double ValueMaxYDistance = 0.025; // 25mm khoảng cách tối đa bên dưới Header

        // FRAME SCOPE V2: Note lọc theo vị trí Note; Table lọc theo table anchor.
        // Chỉ đọc dữ liệu nằm TRONG phạm vi Sheet hiện tại.
        // Không hard-code A4/A3/A2: width/height lấy trực tiếp từ ISheet.
        private const double DrawingFrameEpsilon = 0.0002; // 0.2 mm, chống sai số số thực ở biên

        private sealed class SheetFrameBounds
        {
            public bool IsValid { get; set; }
            public double MinX { get; set; }
            public double MinY { get; set; }
            public double MaxX { get; set; }
            public double MaxY { get; set; }
            public string Source { get; set; } = "";

            public bool Contains(double x, double y)
            {
                if (!IsValid) return true;
                return x >= MinX - DrawingFrameEpsilon &&
                       x <= MaxX + DrawingFrameEpsilon &&
                       y >= MinY - DrawingFrameEpsilon &&
                       y <= MaxY + DrawingFrameEpsilon;
            }
        }

        private sealed class NgNavigationTarget
        {
            public DrawingCheckItemResult Item { get; set; }
            public DrawingBomFieldResult Field { get; set; }
        }

        public CheckDrawingBom(ISldWorks app, DataGridView grid = null)
        {
            swApp = app;
            bomGrid = grid;
        }

        #region Batch Execution Engine (Silent & Multi-Field)

        public DrawingBatchCheckResult RunBatch(
            Action<int> beginProgress,
            Action<int, int> updateProgress,
            Action finishProgress,
            Func<bool> isCancelRequested, bool silent = false, string reportDirectory = null)
        {
            DrawingBatchCheckResult result = new DrawingBatchCheckResult();
            DrawingCommandDisplayScope displayScope = null;
            string originalTitle = "";
            bool progressStarted = false;
            bool progressFinished = false;

            try
            {
                LogDebug("==================================================");
                LogDebug("START CHECK DRAWING BOM — PRECISE MULTI-BLOCK BATCH");
                LogDebug("==================================================");
#if DEBUG
                RunGobanLinkSelfTests();
#endif

                if (swApp == null)
                {
                    if (!silent) ShowWarning("Chưa kết nối SOLIDWORKS."); result.Message = "Chưa kết nối SOLIDWORKS.";
                    return result;
                }

                if (bomGrid == null || bomGrid.Rows.Count == 0)
                {
                    result.Message = "Hãy Load BOM trước khi kiểm tra Drawing."; if (!silent) ShowWarning(result.Message);
                    return result;
                }

                List<DataGridViewRow> checkedRows = new List<DataGridViewRow>();
                foreach (DataGridViewRow row in bomGrid.Rows)
                {
                    if (row.IsNewRow)
                        continue;

                    bool isChecked = Convert.ToBoolean(row.Cells[0].Value ?? false);
                    if (isChecked)
                    {
                        checkedRows.Add(row);
                    }
                }

                result.TotalSelected = checkedRows.Count;

                if (checkedRows.Count == 0)
                {
                    result.Message = "Hãy tick ít nhất một chi tiết trước khi CHECK DRAWING.";
                    if (!silent) ShowWarning(result.Message);
                    return result;
                }

                LogDebug($"Total selected BOM rows = {checkedRows.Count}");
                strictHiddenBatch = silent;
                gobanTableExportProbeDone = false;

                ModelDoc2 originalDocument = swApp.ActiveDoc as ModelDoc2;
                originalTitle = originalDocument != null ? originalDocument.GetTitle() : "";

                List<string> searchDirectories = BuildSearchDirectories(originalDocument);

                progressStarted = true;
                beginProgress?.Invoke(checkedRows.Count);
                if (isCancelRequested != null && isCancelRequested())
                {
                    result.Canceled = true;
                    result.Message = "Đã hủy CHECK DRAWING.";
                    return result;
                }
                if (silent)
                    LogDebug("[STRICT HIDDEN SCOPE] DrawingCommandDisplayScope=SKIPPED; native GUI untouched");

                var cdAsmAtStart = CdSnapshotOpenAssemblies("BATCH_START");

                // UNIT / Assembly index & shared-drawing coverage (strictly .SLDASM rows from live Assembly + BOM).
                activeUnitAssemblyIndex = BuildUnitAssemblyIndex(searchDirectories);
                activeUnitDrawingCoverage = new Dictionary<string, List<UnitDrawingCoverageEntry>>(StringComparer.OrdinalIgnoreCase);
                activeScannedUnitDrawingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                activeOutsideSheetSummaryTables = new Dictionary<string, TableDiagnosticInfo>(StringComparer.OrdinalIgnoreCase);
                activeOutsideSheetCoverageByGoban = new Dictionary<string, List<UnitDrawingCoverageEntry>>(StringComparer.OrdinalIgnoreCase);
                activeMissingSummaryTableDrawings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pendingSharedUnitSlots = new List<PendingSharedUnitSlot>();
                var unitItemsByDrawingPath = new Dictionary<string, DrawingCheckItemResult>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < checkedRows.Count; i++)
                {
                    if (isCancelRequested != null && isCancelRequested())
                    {
                        LogDebug($"[CANCEL] Batch cancel requested at item {i + 1}/{checkedRows.Count}");
                        result.Canceled = true;
                        break;
                    }

                    DataGridViewRow row = checkedRows[i];
                    updateProgress?.Invoke(i + 1, checkedRows.Count);

                    string buhinNo = GetCellText(row, 1);
                    string fileName = GetCellText(row, 5);
                    string componentName = Path.GetFileNameWithoutExtension(fileName);
                    if (string.IsNullOrWhiteSpace(componentName))
                        componentName = fileName;

                    DrawingCheckItemResult itemResult = new DrawingCheckItemResult
                    {
                        BomRowIndex = row.Index,
                        BomItemNumber = GetBomNumberValues(row)?.ItemNumber ?? "",
                        PartNumber = buhinNo,
                        Component = componentName
                    };

                    ModelDoc2 drawingDoc = null;
                    bool openedByCommand = false;

                    try
                    {
                        string resolvedPartPath = "";
                        string drawingPath = ResolveDrawingPath(row, searchDirectories, out resolvedPartPath);

                        itemResult.PartPath = resolvedPartPath;
                        itemResult.DrawingPath = drawingPath;

                        if (string.IsNullOrWhiteSpace(drawingPath) || !File.Exists(drawingPath))
                        {
                            bool isUnitRow =
                                IsAssemblyModelPath(resolvedPartPath) ||
                                IsAssemblyModelPath(fileName) ||
                                (activeUnitAssemblyIndex != null && activeUnitAssemblyIndex.FindByRowIndex(row.Index) != null);

                            if (isUnitRow)
                            {
                                // Pass 2 will resolve shared UNIT drawings (共通図) from scanned drawings or
                                // live Assembly shared-component siblings while preserving BOM row order.
                                int slotIndex = result.Items.Count;
                                result.Items.Add(itemResult);
                                pendingSharedUnitSlots.Add(new PendingSharedUnitSlot
                                {
                                    ResultIndex = slotIndex,
                                    BomRow = row,
                                    ResolvedPartPath = resolvedPartPath,
                                    FileName = fileName
                                });
                                continue;
                            }

                            itemResult.Status = DrawingBomCheckStatus.Warning;
                            itemResult.Note = "Drawing not found";
                            itemResult.Fields.Add(new DrawingBomFieldResult
                            {
                                FieldName = "Drawing",
                                Status = DrawingBomCheckStatus.Warning,
                                Message = "Không tìm thấy file Drawing tương ứng."
                            });
                            result.Items.Add(itemResult);
                            result.ProcessedCount++;
                            continue;
                        }

                        drawingDoc = OpenDrawingDocumentSilent(drawingPath, out openedByCommand);
                        if (drawingDoc == null)
                        {
                            itemResult.Status = DrawingBomCheckStatus.Warning;
                            itemResult.Note = "Cannot open Drawing: " + Path.GetFileName(drawingPath);
                            itemResult.Fields.Add(new DrawingBomFieldResult
                            {
                                FieldName = "Drawing",
                                Status = DrawingBomCheckStatus.Warning,
                                Message = "Không thể mở file Drawing: " + drawingPath
                            });
                            result.Items.Add(itemResult);
                            result.ProcessedCount++;
                            continue;
                        }

                        // A/B source: existing document reuse versus newly hidden
                        // OpenDoc6. Never claim an existing document is visible
                        // solely because it was already open.
                        string actualOpenPath = "";
                        try { actualOpenPath = drawingDoc.GetPathName() ?? ""; } catch { }
                        LogDebug("[GOBAN AB OPEN] row=" + (i + 1) +
                            " source=" + (openedByCommand
                                ? (strictHiddenBatch ? "NEW_HIDDEN" : "NEW_COMMAND_OPEN")
                                : "REUSED_EXISTING") +
                            " process=" + Process.GetCurrentProcess().Id +
                            " target=\"" + drawingPath + "\"" +
                            " actual=\"" + actualOpenPath + "\"" +
                            " exactPath=" + PathsEqualSafe(drawingPath, actualOpenPath));

                        itemResult = CheckOneDrawing(drawingDoc, row, drawingPath, resolvedPartPath);
                        if (strictHiddenBatch)
                        {
                            LogDebug("[STRICT HIDDEN BATCH] row=" + (i + 1) +
                                " result=" + itemResult.Status + " component=" + (itemResult.Component ?? ""));
                        }

                        LogDebug(
                            $"[DRAWING RESULT] component={itemResult.Component} " +
                            $"model={Path.GetFileName(itemResult.PartPath ?? "")} " +
                            $"drawing={Path.GetFileName(drawingPath)} status={itemResult.Status}");

                        if (IsAssemblyModelPath(itemResult.PartPath) || IsAssemblyModelPath(fileName))
                        {
                            string normDrwPath = SafeNormalizeFullPath(drawingPath);
                            if (!string.IsNullOrWhiteSpace(normDrwPath))
                            {
                                activeScannedUnitDrawingPaths.Add(normDrwPath);
                                unitItemsByDrawingPath[normDrwPath] = itemResult;
                            }
                        }

                        result.Items.Add(itemResult);
                        result.ProcessedCount++;
                    }
                    catch (Exception exItem)
                    {
                        LogDebug($"[ITEM ERROR] Row {row.Index} ({buhinNo}): {exItem.Message}");
                        itemResult.Status = DrawingBomCheckStatus.Warning;
                        itemResult.Note = "Lỗi xử lý: " + exItem.Message;
                        result.Items.Add(itemResult);
                        result.ProcessedCount++;
                    }
                    finally
                    {
                        // Checkpoint logging: native crashes may occur inside CloseDoc
                        // before any managed catch block or batch summary can run.
                        LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " CloseDrawing BEGIN openedByCommand=" + openedByCommand);
                        if (openedByCommand && drawingDoc != null)
                        {
                            try
                            {
                                string closeTitle = drawingDoc.GetTitle();
                                string actualPath = drawingDoc.GetPathName();
                                string intendedPath = itemResult.DrawingPath ?? "";
                                bool samePath =
                                    !string.IsNullOrWhiteSpace(actualPath) &&
                                    !string.IsNullOrWhiteSpace(intendedPath) &&
                                    string.Equals(Path.GetFullPath(actualPath), Path.GetFullPath(intendedPath),
                                        StringComparison.OrdinalIgnoreCase);
                                bool readOnly = drawingDoc.IsOpenedReadOnly();
                                LogDebug("[BATCH CLEANUP] row=" + (i + 1) +
                                    " OwnedDrawingVerify samePath=" + samePath +
                                    " readOnly=" + readOnly + " title=" + closeTitle);
                                if (!samePath)
                                {
                                    // Fail closed: do not risk closing a different document.
                                    LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " QuitDoc SKIPPED path mismatch");
                                }
                                else
                                {
                                    // QuitDoc closes without saving. This is safe because openedByCommand == true
                                    // guarantees this document was opened specifically for this check item.
                                    LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " QuitDoc CALL title=" + closeTitle);
                                    swApp.QuitDoc(closeTitle);
                                    LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " QuitDoc RETURN");
                                }
                            }
                            catch (Exception closeError)
                            {
                                LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " QuitDoc ERROR " + closeError);
                                try { SafeCloseDocument(drawingDoc.GetTitle()); } catch { }
                            }
                        }
                        LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " RestoreActive CALL");
                        RestoreBatchActiveDocument(originalTitle);
                        LogDebug("[BATCH CLEANUP] row=" + (i + 1) + " RestoreActive RETURN");

                        var cdAsmAfterRow = CdSnapshotOpenAssemblies("ROW_" + (i + 1));
                        foreach (var entry in cdAsmAfterRow)
                        {
                            bool existedAtStart = cdAsmAtStart != null && cdAsmAtStart.ContainsKey(entry.Key);
                            LogDebug("[CD ASM OWNERSHIP] row=" + (i + 1) + " existedAtBatchStart=" +
                                existedAtStart + " path=\"" + entry.Key + "\" " + entry.Value);
                        }
                    }
                }

                // Pass 2 (UNIT / Assembly only): resolve shared UNIT drawings (共通図) and run cross-drawing audits.
                if (!result.Canceled)
                {
                    ResolvePendingSharedUnitRows(
                        result,
                        pendingSharedUnitSlots,
                        originalTitle,
                        cdAsmAtStart,
                        unitItemsByDrawingPath);

                    HashSet<string> outsidePaths =
                        activeOutsideSheetSummaryTables != null && activeOutsideSheetSummaryTables.Count > 0
                            ? new HashSet<string>(activeOutsideSheetSummaryTables.Keys, StringComparer.OrdinalIgnoreCase)
                            : null;

                    HashSet<string> missingPaths =
                        activeMissingSummaryTableDrawings != null && activeMissingSummaryTableDrawings.Count > 0
                            ? new HashSet<string>(activeMissingSummaryTableDrawings, StringComparer.OrdinalIgnoreCase)
                            : null;

                    ApplyCrossDrawingUnitAudits(
                        result.Items,
                        activeUnitAssemblyIndex,
                        activeUnitDrawingCoverage,
                        outsidePaths,
                        missingPaths,
                        activeOutsideSheetCoverageByGoban);

                    List<SharedUnitMergeGroup> mergeGroups = BuildSharedUnitMergeGroups(
                        result.Items,
                        activeUnitAssemblyIndex,
                        activeUnitDrawingCoverage,
                        outsidePaths,
                        missingPaths);
                    result.SharedMergeGroups.Clear();
                    result.SharedMergeGroups.AddRange(mergeGroups);

                    result.BomUnitCatalog.Clear();
                    result.BomUnitCatalog.AddRange(BuildBomUnitCatalog(activeUnitAssemblyIndex));
                }

                if (!strictHiddenBatch && originalDocument != null && !string.IsNullOrEmpty(originalTitle))
                {
                    try
                    {
                        int activateErrors = 0;
                        swApp.ActivateDoc3(originalTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors);
                    }
                    catch { }
                }

                displayScope?.Dispose();
                displayScope = null;
                progressFinished = true;
                finishProgress?.Invoke();

                // On-Demand Export: chỉ lưu kết quả trong bộ nhớ để hiển thị Preview trước.
                // Tuyệt đối không tự động tạo hoặc mở file Excel trong RunBatch().
                result.ReportDirectory = reportDirectory ?? "";
                result.ReportPath = "";
                result.Message = (result.Canceled ? "Đã dừng sau " : "Đã kiểm tra ") +
                    result.ProcessedCount + "/" + result.TotalSelected + " dòng BOM · " +
                    result.OkCount + " khớp · " + result.NgCount + " sai lệch · " + result.WarningCount + " cần xem lại";

                if (!silent) ShowBatchSummaryDialog(result);
            }
            catch (Exception ex)
            {
                LogDebug($"[BATCH ERROR] {ex}");
                result.Message = ex.Message;
                if (!silent) MessageBox.Show(
                    "Đã xảy ra lỗi khi thực hiện CHECK DRAWING Batch:\n" + ex.Message,
                    "CHECK DRAWING — ERROR",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            finally
            {
                activeUnitAssemblyIndex = null;
                activeUnitDrawingCoverage = null;
                activeScannedUnitDrawingPaths = null;
                activeOutsideSheetSummaryTables = null;
                activeOutsideSheetCoverageByGoban = null;
                activeMissingSummaryTableDrawings = null;
                try { _isolatedFlatSideVerifier?.Dispose(); }
                catch { }
                _isolatedFlatSideVerifier = null;
                RestoreBatchActiveDocument(originalTitle);
                displayScope?.Dispose();
                strictHiddenBatch = false;
                if (progressStarted && !progressFinished)
                {
                    progressFinished = true;
                    finishProgress?.Invoke();
                }
            }
            return result;
        }

        #endregion

        internal sealed class DrawingReferenceSnapshot : BomDrawingReference { }

        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions]
        [System.Security.SecurityCritical]
        private void SafeCloseDocument(string title)
        {
            if (string.IsNullOrWhiteSpace(title) || swApp == null) return;
            try
            {
                swApp.CloseDoc(title);
            }
            catch (Exception ex)
            {
                LogDebug("[SAFE CLOSE DOC] " + title + ": " + ex.Message);
            }
        }

        private void RestoreBatchActiveDocument(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return;
            try
            {
                ModelDoc2 current = swApp.ActiveDoc as ModelDoc2;
                if (current != null && string.Equals(current.GetTitle(), title, StringComparison.OrdinalIgnoreCase)) return;
                int errors = 0;
                swApp.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            }
            catch (Exception ex) { LogDebug("[RESTORE ACTIVE DRAWING] " + ex.Message); }
        }

        #region Single Drawing Check (CheckOneDrawing - Complete 12-Field Verification)

        public DrawingCheckItemResult CheckOneDrawing(
            ModelDoc2 drawingModel,
            DataGridViewRow bomRow,
            string drawingPath = "",
            string partPath = "")
        {
            string buhinNoBom = GetCellText(bomRow, 1);
            string fileNameBom = GetCellText(bomRow, 5);
            string bomQuantity = GetBomQuantityFromRow(bomRow);
            string componentName = Path.GetFileNameWithoutExtension(fileNameBom);
            if (string.IsNullOrWhiteSpace(componentName))
                componentName = fileNameBom;

            LogDebug(
                $"[BOM QTY ROW] row={((bomRow != null) ? bomRow.Index : -1)} " +
                $"component=\"{componentName}\" partNo=\"{buhinNoBom}\" quantity=\"{bomQuantity}\"");

            DrawingCheckItemResult itemResult = new DrawingCheckItemResult
            {
                BomRowIndex = bomRow != null ? bomRow.Index : -1,
                BomItemNumber = GetBomNumberValues(bomRow)?.ItemNumber ?? "",
                PartNumber = buhinNoBom,
                Component = componentName,
                PartPath = partPath,
                DrawingPath = !string.IsNullOrEmpty(drawingPath)
                    ? drawingPath
                    : (drawingModel != null ? drawingModel.GetPathName() : "")
            };

            if (drawingModel == null)
            {
                itemResult.Status = DrawingBomCheckStatus.Warning;
                itemResult.Note = "Drawing document is null";
                return itemResult;
            }

            DrawingDoc drawing = drawingModel as DrawingDoc;
            if (drawing == null)
            {
                itemResult.Status = DrawingBomCheckStatus.Warning;
                itemResult.Note = "Document không phải DrawingDoc";
                return itemResult;
            }

            // Hide without activating. Linked text will be explicitly marked unverified.
            if (!strictHiddenBatch)
                ActivateDrawingForDisplayRead(drawingModel, drawing);
            else
                LogDebug("[STRICT HIDDEN READ] ActivateDoc3=SKIPPED");
            Sheet activeSheet = drawing.GetCurrentSheet() as Sheet;
            string sheetName = ResolveCurrentSheetName(drawing, activeSheet);

            LogDebug(
                $"[SHEET RESOLVE] sheet=\"{sheetName}\" " +
                $"filter={(string.IsNullOrWhiteSpace(sheetName) ? "ALL_VIEWS" : "CURRENT_SHEET")}");

            // Read the current displayed Drawing after activation. Forcing a
            // full rebuild here also rebuilds referenced models and can fail on
            // in-context parts with missing assembly references.
            if (!strictHiddenBatch)
                RefreshDrawingBeforeCheck(drawingModel, drawing, sheetName);
            else
                LogDebug("[STRICT HIDDEN READ] GraphicsRedraw2=SKIPPED");

            // 2. Chỉ quét Notes/Tables nằm TRONG phạm vi khung Sheet hiện tại.
            // Nếu SolidWorks trả tên sheet rỗng/space khi Drawing mở silent,
            // scanner vẫn quét view nhưng mọi candidate ngoài khung sẽ bị loại.
            SheetFrameBounds frameBounds = ResolveSheetFrameBounds(activeSheet);
            LogSheetFrameBounds(sheetName, frameBounds);

            List<NoteDiagnosticInfo> notes =
                ScanCurrentSheetNotes(drawing, sheetName, frameBounds);

            List<TableDiagnosticInfo> outsideSheetTables = new List<TableDiagnosticInfo>();
            List<TableDiagnosticInfo> tables =
                ScanCurrentSheetTables(drawing, sheetName, drawingModel, frameBounds, outsideSheetTables);

            // Read-only A/B evidence from the SAME Drawing table that the
            // comparer uses. No property-model fallback, activation or rebuild.
            LogGobanAbDisplayProbe(drawingModel, tables);

            // 3. Trích xuất toàn bộ giá trị Displayed Text từ khung tên
            DrawingDisplayedData drawingData = ExtractAllTitleBlockValues(notes, tables, drawingModel);

            // 4. Xác định Drawing đang tham chiếu Part hay Assembly.
            //    Với Assembly Drawing, KHÔNG bắt buộc phải có 部品番号.
            ModelDoc2 referencedModel;
            string referencedConfiguration;
            GetPrimaryReferencedModel(
                drawing,
                out referencedModel,
                out referencedConfiguration);

            bool isAssemblyDrawing =
                IsAssemblyDocument(referencedModel) ||
                IsAssemblyModelPath(partPath) ||
                IsAssemblyModelPath(fileNameBom);

            if (isAssemblyDrawing)
            {
                int sheetCount = 1;
                try
                {
                    int sc = drawing.GetSheetCount();
                    if (sc > 0)
                        sheetCount = sc;
                }
                catch { }

                return CheckAssemblyDrawing(
                    itemResult,
                    drawing,
                    drawingData,
                    notes,
                    tables,
                    referencedModel,
                    referencedConfiguration,
                    partPath,
                    fileNameBom,
                    bomQuantity,
                    outsideSheetTables,
                    frameBounds,
                    sheetName,
                    sheetCount);
            }

            // Part Drawing template audit uses RAW table text only, not BOM/Part.
            AuditCompactGobanTemplateLink(drawingData, tables);

            // 表/ウラ applies only to Part drawings. UNIT/Assembly drawings
            // return above without inspecting or reporting the flat view side.
            // Restore the existing 表/ウラ ↔ 展開 check for Part Drawings in
            // hidden batch as requested. Never replace the real result with an
            // unconditional diagnostic Warning. CheckFlatDrawingView uses its
            // own disposable Part working copy; keep native crash verification
            // on isolated test files before this change is merged.
            LogDebug("[FLAT SIDE RESTORED] mode=" +
                (strictHiddenBatch ? "STRICT_HIDDEN_BATCH" : "NORMAL") +
                " drawing=\"" + (itemResult.DrawingPath ?? "") + "\"");
            try
            {
                AddFlatPatternSideChecks(itemResult, drawing, sheetName, notes, frameBounds);
            }
            catch (Exception ex)
            {
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "表/ウラ ↔ 展開",
                    Source = "DRAWING_FLAT_SIDE_API_ERROR",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Chưa đọc được mặt của hình trải. Mở bản vẽ và kiểm tra view 展開."
                });
                LogDebug("[FLAT SIDE ERROR] " + ex.Message);
            }

            BomNumberValues bomNumbers = GetBomNumberValues(bomRow);
            itemResult.Fields.Add(CompareBomNumbers(bomNumbers));
            DrawingBomFieldResult gobanTotalField = CompareBomGobanTotal(bomNumbers);
            itemResult.Fields.Add(gobanTotalField);
            LogDebug($"[BOM GOBAN TOTAL] component=\"{componentName}\" total=\"{gobanTotalField.DrawingValue}\" bomQty=\"{gobanTotalField.BomValue}\" status={gobanTotalField.Status}");

            // 5. PART DRAWING: giữ nguyên rule cũ, phải nhận diện được khung tên + 部品番号.
            if (!drawingData.HeaderFound || string.IsNullOrWhiteSpace(drawingData.PartNumber))
            {
                itemResult.Status = DrawingBomCheckStatus.Warning;
                itemResult.Note = "Không tìm thấy khung tên / 部品番号 trên Drawing";
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "部品番号",
                    DrawingValue = "(Not Found)",
                    BomValue = buhinNoBom,
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Không đọc được giá trị 部品番号 trên bản vẽ."
                });
                return itemResult;
            }

            // 6. Đọc các giá trị tương ứng từ BOM và Part Custom Properties.
            // QUAN TRỌNG: 数量 của COMPONENT lấy trực tiếp từ đúng dòng BOM
            // mà SOLIDWORKS đã list từ Assembly lớn. Không dùng Custom Property
            // 数量/Qty của 3D Part làm nguồn chuẩn số lượng.
            LogDebug(
                $"[PART QTY BOM] component=\"{componentName}\" drawing=\"{drawingData.Quantity}\" bom=\"{bomQuantity}\"");

            string bomMaterial = GetCellText(bomRow, 2);
            string bomThickness = GetCellText(bomRow, 3);
            string bomGoban = "";
            string bomW = "";
            string bomL = "";
            string bomJobNo = "";
            string bomTehaiNo = "";
            string bomSiteName = "";
            string bomProductName = "";

            Dictionary<string, ModelPropertyLinkAudit> propertyLinkAudits =
                new Dictionary<string, ModelPropertyLinkAudit>(StringComparer.OrdinalIgnoreCase);

            ReadBomAndComponentProperties(
                bomRow,
                buhinNoBom,
                ref bomW,
                ref bomL,
                ref bomMaterial,
                ref bomThickness,
                ref bomGoban,
                ref bomJobNo,
                ref bomTehaiNo,
                ref bomSiteName,
                ref bomProductName,
                propertyLinkAudits);

            string expectedDxf = "";
            string tehaiToUse = !string.IsNullOrWhiteSpace(bomTehaiNo)
                ? bomTehaiNo
                : drawingData.TehaiNo;

            if (!string.IsNullOrWhiteSpace(tehaiToUse) && !string.IsNullOrWhiteSpace(buhinNoBom))
                expectedDxf = $"{tehaiToUse} / {buhinNoBom}";
            else if (!string.IsNullOrWhiteSpace(buhinNoBom))
                expectedDxf = buhinNoBom;

            string bomColumnW;
            bool hasBomColumnW = TryGetBomDimensionCellValue(bomRow, "W", out bomColumnW);
            string bomColumnL;
            bool hasBomColumnL = TryGetBomDimensionCellValue(bomRow, "L", out bomColumnL);

            string partWValue, partWSource;
            bool partWIsLinked;
            bool hasVerifiedPartW = TryGetVerifiedPartDimensionProperty(
                drawing, activeSheet, sheetName, bomRow, referencedModel,
                referencedConfiguration, itemResult.PartPath, "W",
                out partWValue, out partWSource, out partWIsLinked);

            string partLValue, partLSource;
            bool partLIsLinked;
            bool hasVerifiedPartL = TryGetVerifiedPartDimensionProperty(
                drawing, activeSheet, sheetName, bomRow, referencedModel,
                referencedConfiguration, itemResult.PartPath, "L",
                out partLValue, out partLSource, out partLIsLinked);

            // 7. So sánh 12 trường Part hiện tại
            itemResult.Fields.Add(ComparePartNumber(drawingData.PartNumber, buhinNoBom, drawingData.PartNumberSource));
            DrawingBomFieldResult widthField = CompareWidthLengthField(
                "W", drawingData.Width,
                hasVerifiedPartW, partWValue, partWSource, partWIsLinked,
                hasBomColumnW, bomColumnW);
            itemResult.Fields.Add(widthField);
            LogDebug($"[PART DIM W] component=\"{componentName}\" drawing=\"{drawingData.Width}\" part=\"{partWValue}\" verifiedPart={hasVerifiedPartW} partSource=\"{partWSource}\" linked={partWIsLinked} hasBom={hasBomColumnW} bom=\"{bomColumnW}\" status={widthField.Status}");

            DrawingBomFieldResult lengthField = CompareWidthLengthField(
                "L", drawingData.Length,
                hasVerifiedPartL, partLValue, partLSource, partLIsLinked,
                hasBomColumnL, bomColumnL);
            itemResult.Fields.Add(lengthField);
            LogDebug($"[PART DIM L] component=\"{componentName}\" drawing=\"{drawingData.Length}\" part=\"{partLValue}\" verifiedPart={hasVerifiedPartL} partSource=\"{partLSource}\" linked={partLIsLinked} hasBom={hasBomColumnL} bom=\"{bomColumnL}\" status={lengthField.Status}");
            itemResult.Fields.Add(CompareQuantityField(
                drawingData.Quantity,
                bomQuantity,
                "BOM_QUANTITY"));
            itemResult.Fields.Add(ApplyStrictPropertyLinkAudit(
                CompareMaterialField(drawingData.Material, bomMaterial),
                GetPropertyLinkAudit(propertyLinkAudits, "材質")));
            itemResult.Fields.Add(ApplyRequiredPropertyLinkAudit(
                CompareThicknessField(drawingData.Thickness, bomThickness),
                GetPropertyLinkAudit(propertyLinkAudits, "板厚")));
            DrawingBomFieldResult gobanComparison =
                CompareGobanField(drawingData.Goban, bomGoban);
            if (drawingData.GobanDisplayUnavailable)
            {
                // Never replace a Drawing value with $PRPSHEET, the model
                // property, or a value from BOM. All verified values must
                // have come from the Drawing displayed-text accessors.
                gobanComparison.DrawingValue = "(Chưa đọc được chữ hiển thị)";
                gobanComparison.Source = "DRAWING_TABLE_DISPLAY_UNAVAILABLE";
                gobanComparison.Status = DrawingBomCheckStatus.Warning;
                gobanComparison.Message =
                    "Drawing có ô 合番 liên kết, nhưng các API DisplayedText2/DisplayedText " +
                    "đều không trả về chữ thực tế khi bản vẽ đang ẩn. " +
                    "Không sử dụng $PRPSHEET hoặc Custom Property làm giá trị Drawing.";
            }
            // A hard-coded Drawing cell may equal BOM but must still be NG.
            ApplyGobanTemplateLinkAudit(gobanComparison, drawingData);

            // Detailed Property link verification: updates gobanComparison and itemResult.PropertyLinkRows
            AddGobanPropertyLinkReportRow(
                itemResult, drawingData, gobanComparison, bomRow, referencedModel,
                referencedConfiguration, sheetName, drawing, activeSheet);

            itemResult.Fields.Add(gobanComparison);

            itemResult.Fields.Add(CompareFileNameField(drawingData.PartFileName, componentName));
            itemResult.Fields.Add(CompareDxfField(drawingData.DxfFileName, expectedDxf));
            itemResult.Fields.Add(CompareOptionalStringField("品名", drawingData.ProductName, bomProductName));
            itemResult.Fields.Add(CompareOptionalStringField("現場名", drawingData.SiteName, bomSiteName));
            itemResult.Fields.Add(CompareOptionalStringField("工事番号", drawingData.JobNo, bomJobNo));

            // Gắn tọa độ cho các field Part nào đã bắt được Note thật trên Drawing.
            AttachPartDrawingLocations(itemResult, drawingData);

            AddPartTableBoundaryChecks(itemResult, tables, outsideSheetTables, frameBounds);

            FinalizeItemResult(itemResult, "BOM");
            return itemResult;
        }

        #endregion

        #region Title Block Exact Geometric & Property Recognition (3 Blocks)

        private static string CdExplainFlatSideWarning(
            string decisionCode, CdDirectFlatSideProbe probe,
            CdWorkingCopyBlockAssessment blockAssessment, FlatDrawingViewSideResult workingCopy)
        {
            if (probe != null && probe.IsolatedWorkerAttempted && !probe.IsolatedWorkerSucceeded)
                return "Không xác minh được mặt trải trên bản sao bản vẽ.\r\nMở bản vẽ và kiểm tra hướng nhìn của hình trải.";
            if (decisionCode == "WC_BOTH_SIDES_PINK_AMBIGUOUS")
                return "Cả hai mặt đều có màu hồng.\r\nKiểm tra lại màu của hai mặt trong trạng thái hiển thị mà bản vẽ sử dụng.";
            if (decisionCode == "DIRECT_WORKCOPY_DISAGREE")
                return "Hình trải trên bản vẽ và Part đã lưu cho kết quả khác nhau.\r\nKiểm tra hướng nhìn và trạng thái hiển thị của hình trải.";

            if (probe?.DrawingDirty == true || blockAssessment?.DrawingDirty == true || decisionCode == "DIRTY_DRAWING_UNVERIFIED")
            {
                return "Bản vẽ có thay đổi chưa lưu.\r\nKiểm tra hướng nhìn và màu hai mặt của hình trải trên bản vẽ.";
            }
            if (probe?.PartDirty == true || blockAssessment?.PartDirty == true)
                return "Part 3D có thay đổi chưa lưu.\r\nXem lại và lưu Part nếu các thay đổi là đúng, rồi cập nhật bản vẽ và chạy lại.";

            if (blockAssessment?.OtherDirtyDependencyPaths.Count > 0)
            {
                string file = Path.GetFileName(blockAssessment.OtherDirtyDependencyPaths[0]);
                return "Tệp tham chiếu " + file + " có thay đổi chưa lưu.\r\nXem lại tệp này trước khi chạy lại.";
            }
            if (probe != null && probe.Geom2DAvailable && !probe.Geom2DVerified)
                return "Khung bao của hình trải trên bản vẽ khác với Part 3D.\r\nKiểm tra view đang dùng đúng Part và cấu hình.";
            if ((workingCopy?.Message ?? "").IndexOf("không có màu hồng", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Không thấy mặt hồng trong trạng thái hiển thị của hình trải.\r\nKiểm tra màu mặt ウラ trong cấu hình mà bản vẽ tham chiếu.";

            return "Chưa đối chiếu được hình trải với Part đã lưu.\r\nMở bản vẽ và kiểm tra Part, cấu hình và trạng thái hiển thị của hình trải.";
        }

        private static void MergeIsolatedVisibleResult(
            CdIsolatedVerifyResult isoRes,
            ref FlatDrawingViewSideResult direct,
            ref CdDirectFlatSideProbe probe,
            string originalExpectedPartPath)
        {
            if (isoRes == null || !isoRes.Success || isoRes.Result == null || isoRes.Probe == null)
                return;

            CdDirectFlatSideProbe liveProbe = probe;
            CdDirectFlatSideProbe isoProbe = isoRes.Probe;

            // Preserve LIVE session freshness & external reference truth while taking
            // visual body/2D-geom/color evidence from the isolated visible copy.
            isoProbe.DrawingPath = liveProbe.DrawingPath;
            isoProbe.DrawingExists = liveProbe.DrawingExists;
            isoProbe.DrawingDirty = liveProbe.DrawingDirty;
            isoProbe.DrawingVisible = liveProbe.DrawingVisible;
            isoProbe.DrawingNeedsRebuild2 = liveProbe.DrawingNeedsRebuild2;
            isoProbe.OutOfDateViewCount = liveProbe.OutOfDateViewCount;
            isoProbe.ExpectedPartPath = originalExpectedPartPath ?? liveProbe.ExpectedPartPath;
            isoProbe.ViewReferencedPartPath = liveProbe.ViewReferencedPartPath;
            isoProbe.PartExists = liveProbe.PartExists;
            isoProbe.PartDirty = liveProbe.PartDirty;
            isoProbe.PartNeedsRebuild2 = liveProbe.PartNeedsRebuild2;
            isoProbe.RequestedConfigDirty = liveProbe.RequestedConfigDirty;
            isoProbe.RequestedConfigNeedsRebuild = liveProbe.RequestedConfigNeedsRebuild;
            isoProbe.PartExternalRefCount = liveProbe.PartExternalRefCount;
            isoProbe.ExternalRefs.Clear();
            isoProbe.ExternalRefs.AddRange(liveProbe.ExternalRefs);
            isoProbe.IsolatedWorkerAttempted = true;
            isoProbe.IsolatedWorkerSucceeded = true;
            isoProbe.IsolatedWorkerErrorReason = "";
            isoProbe.IsolatedWorkerSafetyViolation = false;
            isoProbe.IsolatedWorkerQuarantinedPid = isoRes.QuarantinedWorkerPid;

            direct = isoRes.Result;
            probe = isoProbe;
        }

        private sealed class CdCachedSideAudit
        {
            public FlatDrawingViewSideResult Side { get; set; }
            public bool? ObservedPink { get; set; }
        }

        private static string CdFlatSideName(bool pink)
        {
            return pink ? "mặt hồng (ウラ)" : "mặt màu (表)";
        }

        private static string CdFormatFlatSideValue(string expected, bool? verifiedPink, bool? observedPink)
        {
            if (verifiedPink.HasValue)
                return "Nhãn " + expected + " · " + CdFlatSideName(verifiedPink.Value);
            if (observedPink.HasValue)
                return "Nhãn " + expected + " · Sơ bộ: " + CdFlatSideName(observedPink.Value);
            return "Nhãn " + expected + " · Chưa rõ mặt";
        }

        private static string CdDescribeFlatSide(string expected, bool pink)
        {
            bool matches = CompareFlatSideMarker(expected, pink) == DrawingBomCheckStatus.OK;
            return CdFlatSideName(pink) + (matches ? " khớp nhãn " : " lệch nhãn ") + expected + ".";
        }

        internal static bool? CdResolveAuditDirectPink(
            FlatDrawingViewSideResult direct,
            CdDirectFlatSideProbe probe)
        {
            if (probe != null && probe.IsolatedWorkerAttempted && !probe.IsolatedWorkerSucceeded)
                return null;
            return direct != null ? direct.PinkFacingViewer : null;
        }

        internal static FlatDrawingViewSideResult CdResolveViewSideOutcome(
            FlatDrawingViewSideResult direct,
            FlatDrawingViewSideResult workingCopy,
            CdDirectFlatSideProbe probe,
            CdWorkingCopyBlockAssessment blockAssessment,
            CdFlatSidePolicyDecision decision)
        {
            bool isolatedFailed = probe != null && probe.IsolatedWorkerAttempted && !probe.IsolatedWorkerSucceeded;
            if (!isolatedFailed)
            {
                if (decision?.Choice == CdFlatSideChoice.UseDirectRead)
                    return direct;
                if (decision?.Choice != CdFlatSideChoice.Unknown && workingCopy.PinkFacingViewer.HasValue)
                    return workingCopy;
            }

            return new FlatDrawingViewSideResult
            {
                ViewName = direct.ViewName,
                Configuration = direct.Configuration,
                DisplayState = direct.DisplayState,
                Message = CdExplainFlatSideWarning(decision?.Code, probe, blockAssessment, workingCopy)
            };
        }

        private static string CdFormatFlatSideWarning(string expected, bool? observedPink, string reason)
        {
            string observation = observedPink.HasValue
                ? "Đọc sơ bộ trên bản vẽ: " + CdDescribeFlatSide(expected, observedPink.Value)
                : "Chưa xác định được mặt đang thấy trên bản vẽ.";
            return observation + "\r\n" + reason;
        }

        private void AddFlatPatternSideChecks(DrawingCheckItemResult itemResult,
            DrawingDoc drawing, string sheetName, List<NoteDiagnosticInfo> notes, SheetFrameBounds frameBounds)
        {
            var markers = notes.Where(n => !n.IsHidden && NormalizeFlatSideMarker(n.DisplayedText) != ""
                && (!n.HasPosition || IsNoteInsideFrame(n, frameBounds))).ToList();
            markers.AddRange(ScanFlatSideBlockMarkers(drawing, sheetName, frameBounds));
            if (markers.Count == 0) return;
            if (frameBounds == null || !frameBounds.IsValid)
            {
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "表/ウラ ↔ 展開",
                    BomValue = "表 → mặt màu; ウラ → mặt hồng",
                    Source = "DRAWING_FLAT_SIDE",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Không đọc được phạm vi bản vẽ để chọn view 展開."
                });
                return;
            }
            var views = new List<SolidWorks.Interop.sldworks.View>();
            var excludedViewNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            SolidWorks.Interop.sldworks.View view = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
            while (view != null)
            {
                if (IsViewOnSheet(view, sheetName) && view.Type != (int)swDrawingViewTypes_e.swDrawingSheet)
                {
                    if (IsFlatViewInsideFrame(view, frameBounds) && UraOmoteChecker.IsFlatDrawingView(view))
                        views.Add(view);
                    else
                        excludedViewNames.Add(view.Name ?? "");
                }
                view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
            }
            var field = new DrawingBomFieldResult
            {
                FieldName = "表/ウラ ↔ 展開",
                BomValue = "表: mặt màu · ウラ: mặt hồng",
                Source = "DRAWING_FLAT_SIDE",
                Status = DrawingBomCheckStatus.OK
            };
            var checker = new UraOmoteChecker(swApp);
            var actual = new List<string>();
            var messages = new List<string>();
            var sideAuditCache = new Dictionary<string, CdCachedSideAudit>(StringComparer.OrdinalIgnoreCase);
            foreach (NoteDiagnosticInfo marker in markers)
            {
                string expected = NormalizeFlatSideMarker(marker.DisplayedText);
                var candidates = views.Where(v => string.Equals(v.Name, marker.ViewName, StringComparison.OrdinalIgnoreCase)).ToList();
                // Never reassign notes from a formed, hidden or off-sheet view.
                if (candidates.Count == 0 && excludedViewNames.Contains(marker.ViewName ?? "")) continue;
                if (candidates.Count == 0 && marker.HasPosition)
                {
                    candidates = views.Where(v => IsFlatMarkerInsideOutline(marker.X, marker.Y, GetFlatViewOutline(v))).ToList();
                }
                DrawingBomCheckStatus status;
                string message;
                if (candidates.Count != 1)
                {
                    status = DrawingBomCheckStatus.Warning;
                    message = "Chưa xác định được hình trải mang nhãn " + expected + ".\r\nKiểm tra vị trí nhãn trên bản vẽ.";
                    actual.Add("Nhãn " + expected + " · Chưa xác định hình trải");
                }
                else
                {
                    string name = candidates[0].Name ?? "";
                    CdCachedSideAudit auditEntry;
                    if (!sideAuditCache.TryGetValue(name, out auditEntry))
                    {
                        auditEntry = CdReadViewSideAudit(checker, candidates[0], drawing as ModelDoc2, itemResult.PartPath);
                        sideAuditCache[name] = auditEntry;
                    }
                    FlatDrawingViewSideResult side = auditEntry.Side;
                    status = CompareFlatSideMarker(expected, side.PinkFacingViewer);
                    if (side.PinkFacingViewer.HasValue)
                    {
                        message = CdDescribeFlatSide(expected, side.PinkFacingViewer.Value);
                        if (status == DrawingBomCheckStatus.NG)
                            message += "\r\nKiểm tra hướng nhìn của hình trải và nhãn trên bản vẽ.";
                    }
                    else
                    {
                        message = CdFormatFlatSideWarning(expected, auditEntry.ObservedPink, side.Message);
                    }
                    string value = CdFormatFlatSideValue(expected, side.PinkFacingViewer, auditEntry.ObservedPink);
                    actual.Add(markers.Count > 1 ? name + " · " + value : value);
                    if (markers.Count > 1) message = name + "\r\n" + message;
                }

                if (!field.HasDrawingLocation || status == DrawingBomCheckStatus.NG)
                {
                    field.HasDrawingLocation = marker.HasPosition;
                    field.DrawingX = marker.X;
                    field.DrawingY = marker.Y;
                    field.DrawingViewName = candidates.Count == 1 ? candidates[0].Name : marker.ViewName;

                    if (!field.HasDrawingLocation && candidates.Count == 1)
                    {
                        try
                        {
                            double[] outline = GetFlatViewOutline(candidates[0]);
                            if (outline != null && outline.Length >= 4)
                            {
                                field.DrawingX = (outline[0] + outline[2]) / 2.0;
                                field.DrawingY = (outline[1] + outline[3]) / 2.0;
                                field.HasDrawingLocation = true;
                            }
                        }
                        catch { }
                    }
                }
                if (status == DrawingBomCheckStatus.NG || field.Status != DrawingBomCheckStatus.NG && status == DrawingBomCheckStatus.Warning)
                    field.Status = status;
                messages.Add(message);
                LogDebug($"[FLAT SIDE NOTE] text={expected} owner={marker.ViewName} status={status} message={message}");
            }
            if (actual.Count == 0) return;
            field.DrawingValue = string.Join("\r\n", actual);
            field.Message = string.Join("\r\n\r\n", messages);
            itemResult.Fields.Add(field);
        }

        private static bool CdCanUseDrawingSide(FlatDrawingViewSideResult direct, CdDirectFlatSideProbe probe)
        {
            return direct?.PinkFacingViewer.HasValue == true && probe != null &&
                probe.ViewModelLoaded && probe.ViewSuppressState == 0 &&
                !probe.ViewModelOutOfDate && !probe.ViewLightweight &&
                probe.PartExists && CdExactPath(probe.ViewReferencedPartPath, probe.ExpectedPartPath) &&
                (!probe.Geom2DAvailable || probe.Geom2DVerified);
        }

        private CdCachedSideAudit CdReadViewSideAudit(
            UraOmoteChecker checker, SolidWorks.Interop.sldworks.View view, ModelDoc2 drawing, string expectedPartPath)
        {
            string name = view.Name ?? "";
            CdDirectFlatSideProbe probe;
            FlatDrawingViewSideResult direct = CdTryFlatSideReadOnlyDetailed(view, drawing, expectedPartPath, out probe);
            // A resolved drawing side is sufficient for this drawing check.
            if (CdCanUseDrawingSide(direct, probe))
            {
                LogDebug("[FLAT SIDE VERDICT] view=" + name + " source=DRAWING_VIEW direct=" + direct.PinkFacingViewer);
                return new CdCachedSideAudit { Side = direct };
            }

            FlatDrawingViewSideResult workingCopy =
                checker.CheckFlatDrawingView(view);

            bool pilotEnabled = CdIsReviewedFlatSidePilotEnabled();
            bool isolatedEnabled = CdIsIsolatedVisibleVerifierEnabled();
            bool needIsolatedVisible = isolatedEnabled && (
                !direct.PinkFacingViewer.HasValue ||
                !string.Equals(probe.BodyResolutionMethod, "VISIBLE_ENTITIES2", StringComparison.Ordinal) ||
                !probe.Geom2DVerified ||
                (pilotEnabled && !workingCopy.PinkFacingViewer.HasValue));

            if (needIsolatedVisible)
            {
                if (_isolatedFlatSideVerifier == null)
                    _isolatedFlatSideVerifier = new CdIsolatedVisibleFlatSideVerifier(LogDebug);

                string drwPath = "";
                try { drwPath = drawing?.GetPathName() ?? ""; } catch { drwPath = ""; }
                string candSheetName = "";
                try { candSheetName = (view.Sheet as Sheet)?.GetName() ?? ""; } catch { candSheetName = ""; }

                CdIsolatedVerifyResult isoRes = _isolatedFlatSideVerifier.VerifyView(
                    drwPath,
                    candSheetName,
                    name,
                    expectedPartPath,
                    (ISldWorks wApp, SolidWorks.Interop.sldworks.View wView, ModelDoc2 wDrw, string wPartPath, out CdDirectFlatSideProbe wProbe) =>
                        CdTryFlatSideDetailedOnSession(wApp, wView, wDrw, wPartPath, true, out wProbe));

                if (isoRes != null && isoRes.Success && isoRes.Result != null && isoRes.Probe != null)
                {
                    MergeIsolatedVisibleResult(isoRes, ref direct, ref probe, expectedPartPath);
                    LogDebug("[CD ISO VERIFIER OK] view=" + name +
                        " restarted=" + isoRes.RestartedWorker +
                        " direct=" + direct.PinkFacingViewer +
                        " bodySrc=" + probe.BodyResolutionMethod +
                        " bbox2d=" + probe.Geom2DVerified +
                        " dW=" + probe.Geom2DDeltaWMm.ToString("F3", CultureInfo.InvariantCulture) +
                        " dH=" + probe.Geom2DDeltaHMm.ToString("F3", CultureInfo.InvariantCulture));
                }
                else
                {
                    if (probe == null)
                        probe = new CdDirectFlatSideProbe();
                    probe.IsolatedWorkerAttempted = true;
                    probe.IsolatedWorkerSucceeded = false;
                    probe.IsolatedWorkerErrorReason = isoRes != null ? (isoRes.ErrorReason ?? "UNKNOWN") : "NULL_ISOLATED_RESULT";
                    probe.IsolatedWorkerSafetyViolation = isoRes != null && isoRes.SafetyViolation;
                    probe.IsolatedWorkerQuarantinedPid = isoRes != null ? isoRes.QuarantinedWorkerPid : null;

                    LogDebug("[CD ISO VERIFIER FAIL] view=" + name +
                        " safety=" + probe.IsolatedWorkerSafetyViolation +
                        " quarantinedPid=" + (probe.IsolatedWorkerQuarantinedPid ?? 0) +
                        " err=" + probe.IsolatedWorkerErrorReason);
                }
            }

            CdWorkingCopyBlockAssessment blockAssessment =
                CdClassifyWorkingCopyBlock(view, drawing, expectedPartPath, workingCopy, probe);

            CdFlatSideProof proof = CdBuildCandidateFlatSideProof(
                view,
                drawing,
                expectedPartPath,
                direct,
                probe,
                blockAssessment);

            CdFlatSidePolicyInput input = new CdFlatSidePolicyInput
            {
                PilotEnabled = pilotEnabled,
                DirectPinkFacingViewer = direct.PinkFacingViewer,
                WorkingCopyPinkFacingViewer = workingCopy.PinkFacingViewer,
                WorkingCopyFrontPinkMm2 = workingCopy.FrontPinkAreaMm2,
                WorkingCopyBackPinkMm2 = workingCopy.BackPinkAreaMm2,
                WorkingCopyBlockedSpecificallyByDirtyAssembly =
                    blockAssessment.BlockedSpecificallyByDirtyAssembly,
                OwnerDrawingDirty = probe != null && probe.DrawingDirty,
                DirectProof = proof
            };

            CdFlatSidePolicyDecision decision = CdFlatSidePilotPolicy.Evaluate(input);
            LogDebug("[CD PROVENANCE] " + CdFormatProvenanceLog(probe, proof, blockAssessment, workingCopy));
            LogDebug("[CD PILOT DECISION] view=" + name +
                " enabled=" + input.PilotEnabled +
                " action=" + decision.Choice +
                " code=" + decision.Code +
                " direct=" + direct.PinkFacingViewer +
                " legacy=" + workingCopy.PinkFacingViewer +
                " wcFrontPinkMm2=" + workingCopy.FrontPinkAreaMm2.ToString("F1", CultureInfo.InvariantCulture) +
                " wcBackPinkMm2=" + workingCopy.BackPinkAreaMm2.ToString("F1", CultureInfo.InvariantCulture) +
                " blockKind=" + blockAssessment.BlockCategory +
                " proofComplete=" + proof.IsComplete +
                " reason=" + decision.Explanation);

            bool bothPinkLegacy = workingCopy.FrontPinkAreaMm2 > 1e-6 && workingCopy.BackPinkAreaMm2 > 1e-6;
            if (decision.Code == "DIRECT_WORKCOPY_DISAGREE" ||
                decision.Code == "WC_BOTH_SIDES_PINK_AMBIGUOUS" ||
                (!input.PilotEnabled && direct.PinkFacingViewer.HasValue &&
                 ((workingCopy.PinkFacingViewer.HasValue && direct.PinkFacingViewer.Value != workingCopy.PinkFacingViewer.Value) ||
                  bothPinkLegacy)))
            {
                LogDebug("[DIRECT_WORKCOPY_DISAGREE] view=" + name +
                    " mode=" + (input.PilotEnabled ? "pilot" : "shadow") +
                    " code=" + decision.Code +
                    " direct=" + direct.PinkFacingViewer +
                    " fallback=" + workingCopy.PinkFacingViewer +
                    " wcFrontMm2=" + workingCopy.FrontPinkAreaMm2.ToString("F1", CultureInfo.InvariantCulture) +
                    " wcBackMm2=" + workingCopy.BackPinkAreaMm2.ToString("F1", CultureInfo.InvariantCulture) +
                    " directMsg=" + direct.Message +
                    " fallbackMsg=" + workingCopy.Message);
            }

            LogDebug("[FLAT SIDE EVIDENCE] view=" + name + " direct=" + direct.Message +
                " savedPart=" + workingCopy.Message + " block=" + blockAssessment.Detail);
            return new CdCachedSideAudit
            {
                Side = CdResolveViewSideOutcome(direct, workingCopy, probe, blockAssessment, decision),
                ObservedPink = CdResolveAuditDirectPink(direct, probe)
            };
        }

        private List<NoteDiagnosticInfo> ScanFlatSideBlockMarkers(
            DrawingDoc drawing, string sheetName, SheetFrameBounds frameBounds)
        {
            var result = new List<NoteDiagnosticInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MathUtility math = swApp.GetMathUtility() as MathUtility;
            SolidWorks.Interop.sldworks.View view = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
            while (view != null)
            {
                try
                {
                    if (IsViewOnSheet(view, sheetName))
                    {
                        Sketch sketch = view.GetSketch() as Sketch;
                        Array instances = sketch?.GetSketchBlockInstances() as Array;
                        if (instances != null)
                        {
                            MathTransform sketchToSheet = sketch.ModelToSketchTransform?.IInverse();
                            foreach (object instanceObject in instances)
                            {
                                SketchBlockInstance instance = instanceObject as SketchBlockInstance;
                                if (instance == null || instance.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                                    continue;
                                // Read placed instances on this sheet, not unused block definitions.
                                Array blockNotes = instance.Definition?.GetNotes() as Array;
                                if (blockNotes == null) continue;
                                foreach (object noteObject in blockNotes)
                                {
                                    Note note = noteObject as Note;
                                    if (note == null) continue;
                                    Annotation annotation = note.GetAnnotation() as Annotation;
                                    NoteDiagnosticInfo info = ExtractNoteInfo(note, annotation, view.Name, sheetName, result.Count + 1);
                                    if (info.IsHidden || NormalizeFlatSideMarker(info.DisplayedText) == "") continue;
                                    info.Name = "Block:" + instance.Name + "/" + info.Name;
                                    info.Type = "Block note";
                                    info.Source = "SKETCH_BLOCK";
                                    info.HasPosition = false;
                                    try
                                    {
                                        double[] local = annotation?.GetPosition() as double[];
                                        MathTransform blockToSketch = instance.BlockToSketchTransform;
                                        if (math != null && local != null && local.Length >= 3
                                            && blockToSketch != null && sketchToSheet != null)
                                        {
                                            MathPoint point = math.CreatePoint(local) as MathPoint;
                                            point = point?.MultiplyTransform(blockToSketch) as MathPoint;
                                            point = point?.MultiplyTransform(sketchToSheet) as MathPoint;
                                            double[] position = point?.ArrayData as double[];
                                            if (position != null && position.Length >= 2)
                                            {
                                                info.X = position[0];
                                                info.Y = position[1];
                                                info.HasPosition = true;
                                            }
                                        }
                                    }
                                    catch { }
                                    if (!info.HasPosition)
                                    {
                                        try
                                        {
                                            MathPoint instPt = instance.InstancePosition;
                                            if (instPt != null && sketchToSheet != null)
                                            {
                                                instPt = instPt.MultiplyTransform(sketchToSheet) as MathPoint;
                                                double[] instCoords = instPt?.ArrayData as double[];
                                                if (instCoords != null && instCoords.Length >= 2)
                                                {
                                                    info.X = instCoords[0];
                                                    info.Y = instCoords[1];
                                                    info.HasPosition = true;
                                                }
                                            }
                                        }
                                        catch { }
                                    }
                                    if (!info.HasPosition || IsNoteInsideFrame(info, frameBounds))
                                        TryAddUniqueNote(result, seen, info);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { LogDebug("[FLAT SIDE BLOCK] view=" + view.Name + " error=" + ex.Message); }
                view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
            }
            return result;
        }

        internal static string NormalizeFlatSideMarker(string text)
        {
            string value = Regex.Replace(text ?? "", "<[^>]*>", "").Normalize(NormalizationForm.FormKC);
            value = Regex.Replace(value, @"[\s()○◯〇]", "");
            return value == "表" || value == "ウラ" ? value : "";
        }

        internal static bool IsFlatMarkerInsideOutline(double x, double y, double[] outline)
        {
            const double allowance = 0.003;
            return outline != null && outline.Length >= 4
                && x >= outline[0]-allowance && x <= outline[2]+allowance
                && y >= outline[1]-allowance && y <= outline[3]+allowance;
        }

        private static double[] GetFlatViewOutline(SolidWorks.Interop.sldworks.View view)
        {
            try { return view.GetOutline() as double[]; }
            catch { return null; }
        }

        private static bool IsFlatViewInsideFrame(SolidWorks.Interop.sldworks.View view, SheetFrameBounds frameBounds)
        {
            if (view == null || frameBounds == null || !frameBounds.IsValid) return false;
            try
            {
                return view.GetVisible() && IsFlatViewOutlineInsideFrame(GetFlatViewOutline(view),
                    frameBounds.MinX, frameBounds.MinY, frameBounds.MaxX, frameBounds.MaxY);
            }
            catch { return false; }
        }

        internal static bool IsFlatViewOutlineInsideFrame(double[] outline, double minX, double minY, double maxX, double maxY)
        {
            if (outline == null || outline.Length < 4 || maxX <= minX || maxY <= minY) return false;
            for (int i = 0; i < 4; i++)
                if (double.IsNaN(outline[i]) || double.IsInfinity(outline[i])) return false;
            return outline[2] > outline[0] && outline[3] > outline[1]
                && outline[0] >= minX - DrawingFrameEpsilon && outline[2] <= maxX + DrawingFrameEpsilon
                && outline[1] >= minY - DrawingFrameEpsilon && outline[3] <= maxY + DrawingFrameEpsilon;
        }

        internal static DrawingBomCheckStatus CompareFlatSideMarker(string marker, bool? pinkFacingViewer)
        {
            if ((marker != "表" && marker != "ウラ") || !pinkFacingViewer.HasValue)
                return DrawingBomCheckStatus.Warning;
            return pinkFacingViewer.Value == (marker == "ウラ") ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.NG;
        }

        #region Direct Read-Only Flat Side Verification (PR #62 Shadow / Fail-Closed)

        // Keep both false in user-facing builds until independent freshness + body proof
        // is established across all target cases.
        private const bool CdEnableDirectFlatSideVerdict = false;
        private const bool CdEnableReviewedFlatSidePilot = false;
        private const bool CdEnableIsolatedVisibleVerification = false;

        // Isolated test-harness opt-in ONLY (always defaults to false in production).
        internal static bool CdReviewedFlatSidePilotOptInForTestsOnly = false;
        internal static bool CdIsolatedVisibleVerificationOptInForTestsOnly = false;

        private CdIsolatedVisibleFlatSideVerifier _isolatedFlatSideVerifier;

        private static bool CdIsIsolatedVisibleVerifierEnabled()
        {
            return CdEnableIsolatedVisibleVerification || CdIsolatedVisibleVerificationOptInForTestsOnly;
        }

        private static bool CdIsReviewedFlatSidePilotEnabled()
        {
            return CdEnableReviewedFlatSidePilot ||
                   CdEnableDirectFlatSideVerdict ||
                   CdReviewedFlatSidePilotOptInForTestsOnly;
        }

        internal sealed class CdExternalRefRecord
        {
            public string FeatureName { get; set; } = "";
            public string ReferencedPath { get; set; } = "";
            public int Status { get; set; }
        }

        internal sealed class CdDirectFlatSideProbe
        {
            public string DrawingPath { get; set; } = "";
            public bool DrawingExists { get; set; }
            public bool DrawingDirty { get; set; }
            public bool DrawingVisible { get; set; }
            public string SheetName { get; set; } = "";
            public string ViewName { get; set; } = "";
            public bool ViewModelLoaded { get; set; }
            public int ViewSuppressState { get; set; }
            public bool ViewModelOutOfDate { get; set; }
            public bool ViewDisableAutoUpdate { get; set; }
            public bool ViewLightweight { get; set; }
            public int ViewSelectiveBodyCount { get; set; }
            public string ViewReferencedPartPath { get; set; } = "";
            public string ExpectedPartPath { get; set; } = "";
            public bool PartExists { get; set; }
            public bool PartDirty { get; set; }
            public int PartNeedsRebuild2 { get; set; } = -1;
            public string ActiveModelConfig { get; set; } = "";
            public string RequestedConfig { get; set; } = "";
            public bool ActiveConfigMatchesRequested { get; set; }
            public bool RequestedConfigExists { get; set; }
            public bool RequestedConfigDirty { get; set; }
            public bool RequestedConfigNeedsRebuild { get; set; }
            public string DisplayState { get; set; } = "";
            public bool DisplayStateFound { get; set; }
            public bool DisplayStateLinkedToConfig { get; set; }
            public string BodyResolutionMethod { get; set; } = "NONE";
            public int VisibleFaceCount { get; set; }
            public int MatchedVisibleFaceCount { get; set; }
            public int BodyFaceCount { get; set; }
            public int ActiveConfigSolidBodyCount { get; set; } = -1;
            public int DisplayStateBodyCount { get; set; }
            public bool MultipleBodiesAmbiguous { get; set; }
            public bool BodyIsSheetMetal { get; set; }
            public int FrontPlanarFaceCount { get; set; }
            public int BackPlanarFaceCount { get; set; }
            public double TotalPositiveAreaMm2 { get; set; }
            public double TotalNegativeAreaMm2 { get; set; }
            public double TotalOtherAreaMm2 { get; set; }
            public double FrontPinkAreaMm2 { get; set; }
            public double BackPinkAreaMm2 { get; set; }
            public string FrontAppearanceSources { get; set; } = "";
            public string BackAppearanceSources { get; set; } = "";
            public string CombinedAppearanceSources { get; set; } = "";
            public bool AllPlanarFacesResolvedUnambiguously { get; set; }
            public bool HasExplicitPinkOnOneSideOnly { get; set; }
            public bool Geom2DAvailable { get; set; }
            public bool Geom2DVerified { get; set; }
            public double Geom2DDeltaWMm { get; set; }
            public double Geom2DDeltaHMm { get; set; }
            public int Geom2DArcCount { get; set; }
            public string Geom2DFailureReason { get; set; } = "";
            public string WorkerMode { get; set; } = "LIVE_HIDDEN";
            public int DrawingNeedsRebuild2 { get; set; } = -1;
            public int OutOfDateViewCount { get; set; }
            public int PartExternalRefCount { get; set; } = -1;
            public List<CdExternalRefRecord> ExternalRefs { get; } = new List<CdExternalRefRecord>();
            public List<string> FaceAuditSummary { get; } = new List<string>();
            public bool IsolatedWorkerAttempted { get; set; }
            public bool IsolatedWorkerSucceeded { get; set; }
            public bool IsolatedWorkerSafetyViolation { get; set; }
            public string IsolatedWorkerErrorReason { get; set; } = "";
            public int? IsolatedWorkerQuarantinedPid { get; set; }
            public bool? VerdictPinkFacingViewer { get; set; }
            public string FailureReason { get; set; } = "";
        }

        internal sealed class CdWorkingCopyBlockAssessment
        {
            public bool BlockedSpecificallyByDirtyAssembly { get; set; }
            public bool DrawingDirty { get; set; }
            public bool PartDirty { get; set; }
            public string BlockCategory { get; set; } = "NONE";
            public List<string> MatchedDirtyAssemblyPaths { get; } = new List<string>();
            public List<string> OtherDirtyDependencyPaths { get; } = new List<string>();
            public string Detail { get; set; } = "";
        }

        private static bool CdExactPath(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
                return false;
            try
            {
                return string.Equals(
                    Path.GetFullPath(a.Trim()),
                    Path.GetFullPath(b.Trim()),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static string CdNormalizeFullPathOrEmpty(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try { return Path.GetFullPath(path.Trim()); }
            catch { return path.Trim(); }
        }

        private bool CdDependencyArrayContainsPath(Array deps, string targetPath)
        {
            if (deps == null || string.IsNullOrWhiteSpace(targetPath)) return false;
            int lb = deps.GetLowerBound(0);
            for (int i = 1; i < deps.Length; i += 2)
            {
                string depPath = Convert.ToString(deps.GetValue(lb + i) ?? "");
                if (CdExactPath(depPath, targetPath)) return true;
            }
            return false;
        }

        private ModelDoc2 CdFindOpenDocByPath(string targetPath)
        {
            if (swApp == null || string.IsNullOrWhiteSpace(targetPath)) return null;
            try
            {
                Array docs = swApp.GetDocuments() as Array;
                if (docs == null) return null;
                foreach (object docObj in docs)
                {
                    ModelDoc2 doc = docObj as ModelDoc2;
                    if (doc == null) continue;
                    if (CdExactPath(doc.GetPathName(), targetPath))
                        return doc;
                }
            }
            catch { }
            return null;
        }

        private static string CdExtractTrailingPathToken(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return "";
            int idx = msg.LastIndexOf(": ", StringComparison.Ordinal);
            if (idx < 0 || idx + 2 >= msg.Length) return "";
            string tail = msg.Substring(idx + 2).Trim();
            return tail.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ||
                   tail.EndsWith(".SLDPRT", StringComparison.OrdinalIgnoreCase) ||
                   tail.EndsWith(".SLDDRW", StringComparison.OrdinalIgnoreCase)
                ? tail : "";
        }

        // Structured classifier at the CHECK DRAWING call boundary:
        // verifies dirty state using live SOLIDWORKS COM docs & dependency graph,
        // NOT localized message strings alone.
        private CdWorkingCopyBlockAssessment CdClassifyWorkingCopyBlock(
            SolidWorks.Interop.sldworks.View view,
            ModelDoc2 ownerDrawing,
            string expectedPartPath,
            FlatDrawingViewSideResult workingCopy,
            CdDirectFlatSideProbe probe)
        {
            var assessment = new CdWorkingCopyBlockAssessment();
            try
            {
                if (workingCopy == null || workingCopy.PinkFacingViewer.HasValue)
                {
                    assessment.BlockCategory = "NOT_BLOCKED";
                    return assessment;
                }

                string drawingPath = ownerDrawing != null ? (ownerDrawing.GetPathName() ?? "") : "";
                bool drawingDirty = false;
                try { drawingDirty = ownerDrawing != null && ownerDrawing.GetSaveFlag(); } catch { }
                assessment.DrawingDirty = drawingDirty;

                ModelDoc2 partDoc = view != null ? view.ReferencedDocument as ModelDoc2 : null;
                if (partDoc == null && !string.IsNullOrWhiteSpace(expectedPartPath))
                    partDoc = CdFindOpenDocByPath(expectedPartPath);
                bool partDirty = false;
                try { partDirty = partDoc != null && partDoc.GetSaveFlag(); } catch { }
                assessment.PartDirty = partDirty;

                // Populate dirty assembly / dependency lists before returning DIRTY_DRAWING or DIRTY_PART
                // so diagnostics and provenance logs reflect actual dirty assemblies (e.g. SB1-fr3).
                string partFullPath = !string.IsNullOrWhiteSpace(expectedPartPath)
                    ? expectedPartPath
                    : (partDoc != null ? (partDoc.GetPathName() ?? "") : "");

                Array partDeps = !string.IsNullOrWhiteSpace(partFullPath)
                    ? swApp?.GetDocumentDependencies2(partFullPath, true, true, false) as Array : null;
                Array drawingDeps = !string.IsNullOrWhiteSpace(drawingPath)
                    ? swApp?.GetDocumentDependencies2(drawingPath, true, true, false) as Array : null;

                var extRefAsmPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (probe != null)
                {
                    foreach (CdExternalRefRecord er in probe.ExternalRefs)
                    {
                        if (!string.IsNullOrWhiteSpace(er.ReferencedPath) &&
                            er.ReferencedPath.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase))
                            extRefAsmPaths.Add(CdNormalizeFullPathOrEmpty(er.ReferencedPath));
                    }
                }

                var openDocs = swApp?.GetDocuments() as Array;
                if (openDocs != null)
                {
                    foreach (object docObj in openDocs)
                    {
                        ModelDoc2 doc = docObj as ModelDoc2;
                        if (doc == null) continue;
                        bool docDirty = false;
                        try { docDirty = doc.GetSaveFlag(); } catch { }
                        if (!docDirty) continue;

                        string docPath = CdNormalizeFullPathOrEmpty(doc.GetPathName());
                        if (string.IsNullOrWhiteSpace(docPath)) continue;
                        if (CdExactPath(docPath, drawingPath)) continue;
                        if (CdExactPath(docPath, partFullPath))
                        {
                            assessment.PartDirty = true;
                            partDirty = true;
                            continue;
                        }

                        bool isAsm = IsAssemblyDocument(doc);
                        bool related = false;
                        if (extRefAsmPaths.Contains(docPath)) related = true;
                        else if (CdDependencyArrayContainsPath(partDeps, docPath)) related = true;
                        else if (CdDependencyArrayContainsPath(drawingDeps, docPath)) related = true;
                        else if (isAsm && !string.IsNullOrWhiteSpace(partFullPath))
                        {
                            try
                            {
                                Array asmDeps = swApp.GetDocumentDependencies2(docPath, true, true, false) as Array;
                                if (CdDependencyArrayContainsPath(asmDeps, partFullPath))
                                    related = true;
                            }
                            catch { }
                        }

                        if (!related) continue;
                        if (isAsm)
                            assessment.MatchedDirtyAssemblyPaths.Add(docPath);
                        else
                            assessment.OtherDirtyDependencyPaths.Add(docPath);
                    }
                }

                if (drawingDirty)
                {
                    assessment.BlockCategory = "DIRTY_DRAWING";
                    assessment.Detail = "Owner drawing has unsaved changes.";
                    return assessment;
                }
                if (partDirty)
                {
                    assessment.BlockCategory = "DIRTY_PART";
                    assessment.Detail = "Referenced part has unsaved changes.";
                    return assessment;
                }

                // If Working Copy actually measured pink area on either face, it was NOT
                // blocked at CheckPartWorkingCopy's dirty-reference gate; it failed later
                // during paint/geometry classification.
                if (workingCopy.FrontPinkAreaMm2 > 1e-6 || workingCopy.BackPinkAreaMm2 > 1e-6)
                {
                    assessment.BlockCategory = "COLOR_OR_GEOMETRY_UNKNOWN";
                    assessment.Detail = "Working Copy measured pink area but remained indeterminate.";
                    return assessment;
                }

                if (view == null || !view.IsModelLoaded() || view.SuppressState != 0 ||
                    string.IsNullOrWhiteSpace(view.ReferencedConfiguration) ||
                    string.IsNullOrWhiteSpace(view.DisplayState))
                {
                    assessment.BlockCategory = "VIEW_OR_CONFIG_UNAVAILABLE";
                    assessment.Detail = "Drawing view model/config/display-state is unavailable.";
                    return assessment;
                }

                if (assessment.OtherDirtyDependencyPaths.Count > 0)
                {
                    assessment.BlockCategory = "DIRTY_NON_ASSEMBLY_DEP";
                    assessment.Detail = "Dirty non-assembly dependency: " + string.Join("; ", assessment.OtherDirtyDependencyPaths);
                    return assessment;
                }

                string wcMsg = workingCopy.Message ?? "";
                string reportedDirtyPath = CdExtractTrailingPathToken(wcMsg);
                bool wcReportsPaintMissing =
                    wcMsg.IndexOf("không có màu hồng", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    wcMsg.IndexOf("khong co mau hong", StringComparison.OrdinalIgnoreCase) >= 0;

                if (assessment.MatchedDirtyAssemblyPaths.Count > 0 && !wcReportsPaintMissing)
                {
                    if (!string.IsNullOrWhiteSpace(reportedDirtyPath))
                    {
                        bool reportedIsMatchedAsm = assessment.MatchedDirtyAssemblyPaths.Any(p => CdExactPath(p, reportedDirtyPath));
                        if (!reportedIsMatchedAsm)
                        {
                            assessment.BlockCategory = "DIRTY_PATH_MISMATCH";
                            assessment.Detail = "Reported dirty ref does not match structurally matched open dirty assemblies: " + reportedDirtyPath;
                            return assessment;
                        }
                    }
                    assessment.BlockedSpecificallyByDirtyAssembly = true;
                    assessment.BlockCategory = "DIRTY_ASSEMBLY_ONLY";
                    assessment.Detail = "Verified clean Drawing+Part; open dirty related assemblies=" +
                        string.Join("; ", assessment.MatchedDirtyAssemblyPaths);
                    return assessment;
                }

                assessment.BlockCategory = wcReportsPaintMissing ? "COLOR_OR_GEOMETRY_UNKNOWN" : "UNRELATED_OR_UNVERIFIED_WC_BLOCK";
                assessment.Detail = wcMsg;
            }
            catch (Exception ex)
            {
                assessment.BlockCategory = "CLASSIFIER_ERROR";
                assessment.Detail = ex.Message;
            }
            return assessment;
        }

        private CdFlatSideProof CdBuildCandidateFlatSideProof(
            SolidWorks.Interop.sldworks.View view,
            ModelDoc2 ownerDrawing,
            string expectedPartPath,
            FlatDrawingViewSideResult direct,
            CdDirectFlatSideProbe probe,
            CdWorkingCopyBlockAssessment blockAssessment)
        {
            var proof = new CdFlatSideProof();
            try
            {
                if (view == null || ownerDrawing == null || direct == null || probe == null)
                    return proof;

                proof.BodyResolutionMethod = probe.BodyResolutionMethod;
                proof.AppearanceSources = probe.CombinedAppearanceSources;

                proof.DrawingPathVerified = probe.DrawingExists && !string.IsNullOrWhiteSpace(probe.DrawingPath);
                proof.ReferencedPartPathVerified = probe.PartExists &&
                    CdExactPath(probe.ViewReferencedPartPath, expectedPartPath);
                proof.ConfigurationVerified = probe.RequestedConfigExists &&
                    probe.ViewModelLoaded &&
                    probe.ViewSuppressState == 0 &&
                    string.Equals(direct.Configuration, probe.RequestedConfig, StringComparison.OrdinalIgnoreCase);
                proof.DisplayStateVerified = probe.DisplayStateFound &&
                    !string.IsNullOrWhiteSpace(probe.DisplayState) &&
                    string.Equals(direct.DisplayState, probe.DisplayState, StringComparison.OrdinalIgnoreCase);

                bool visibleBodyVerified =
                    string.Equals(probe.BodyResolutionMethod, "VISIBLE_ENTITIES2", StringComparison.Ordinal) &&
                    probe.VisibleFaceCount > 0 &&
                    probe.MatchedVisibleFaceCount == probe.VisibleFaceCount &&
                    !probe.MultipleBodiesAmbiguous &&
                    probe.ViewSelectiveBodyCount <= 1 &&
                    probe.FrontPlanarFaceCount >= 1 &&
                    probe.BackPlanarFaceCount >= 1 &&
                    probe.TotalPositiveAreaMm2 > 0 &&
                    probe.TotalNegativeAreaMm2 > 0;
                bool geom2dOk = !probe.Geom2DAvailable || probe.Geom2DVerified;
                if (string.Equals(probe.WorkerMode, "ISOLATED_VISIBLE_COPY", StringComparison.Ordinal))
                    geom2dOk = probe.Geom2DAvailable && probe.Geom2DVerified;
                proof.DrawingView2DGeometryVerified = probe.Geom2DVerified;
                proof.View2DGeomDeltaWMm = probe.Geom2DAvailable ? (double?)probe.Geom2DDeltaWMm : null;
                proof.View2DGeomDeltaHMm = probe.Geom2DAvailable ? (double?)probe.Geom2DDeltaHMm : null;
                proof.View2DGeomArcCount = probe.Geom2DAvailable ? (int?)probe.Geom2DArcCount : null;
                proof.WorkerMode = probe.WorkerMode;
                proof.FlatPatternBodyVerified = visibleBodyVerified && geom2dOk;

                proof.FaceColorCompleteAndUnambiguous =
                    direct.PinkFacingViewer.HasValue &&
                    probe.AllPlanarFacesResolvedUnambiguously &&
                    probe.HasExplicitPinkOnOneSideOnly;

                // Freshness audit: fail closed unless every link in the chain is clean AND
                // no non-locked in-context external references link to an open dirty assembly, AND
                // view faces were directly obtained from VISIBLE_ENTITIES2 (not hidden DS inference).
                var freshnessBlocks = new List<string>();
                if (probe.DrawingDirty) freshnessBlocks.Add("drawing_dirty");
                if (probe.PartDirty) freshnessBlocks.Add("part_dirty");
                if (probe.RequestedConfigDirty) freshnessBlocks.Add("cfg_dirty");
                if (probe.RequestedConfigNeedsRebuild) freshnessBlocks.Add("cfg_needs_rebuild");
                if (probe.PartNeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt)
                    freshnessBlocks.Add("part_needs_rebuild=" + probe.PartNeedsRebuild2);
                if (probe.ViewModelOutOfDate) freshnessBlocks.Add("view_out_of_date");
                if (probe.ViewDisableAutoUpdate) freshnessBlocks.Add("view_disable_auto_update");
                if (probe.ViewLightweight) freshnessBlocks.Add("view_lightweight");
                if (!visibleBodyVerified)
                    freshnessBlocks.Add("body_not_visible_entities2(" + probe.BodyResolutionMethod + ")");
                if (probe.Geom2DAvailable && !probe.Geom2DVerified)
                    freshnessBlocks.Add("bbox2d_mismatch(" + probe.Geom2DFailureReason + ")");
                else if (string.Equals(probe.WorkerMode, "ISOLATED_VISIBLE_COPY", StringComparison.Ordinal) && !probe.Geom2DAvailable)
                    freshnessBlocks.Add("bbox2d_unavailable_in_isolated_visible");
                if (probe.IsolatedWorkerAttempted && !probe.IsolatedWorkerSucceeded)
                    freshnessBlocks.Add("isolated_worker_failed(" + (probe.IsolatedWorkerErrorReason ?? "UNKNOWN") + ")");

                if (probe.PartExternalRefCount < 0)
                {
                    freshnessBlocks.Add("ext_ref_count_unavailable");
                }
                else if (probe.PartExternalRefCount > 0)
                {
                    // Check whether any non-locked external reference points to an open dirty assembly
                    // or is currently unresolved/out-of-context/broken/dangling while dirty assemblies exist.
                    int nonLockedDirtyOrOpenExtRefs = 0;
                    foreach (CdExternalRefRecord er in probe.ExternalRefs)
                    {
                        bool isLocked = er.Status == (int)swExternalReferenceStatus_e.swExternalReferenceLocked;
                        if (isLocked) continue;

                        bool targetIsDirtyOpen = blockAssessment != null &&
                            blockAssessment.MatchedDirtyAssemblyPaths.Any(p => CdExactPath(p, er.ReferencedPath));
                        ModelDoc2 targetDoc = CdFindOpenDocByPath(er.ReferencedPath);
                        bool targetDocDirty = false;
                        try { targetDocDirty = targetDoc != null && targetDoc.GetSaveFlag(); } catch { }

                        if (targetIsDirtyOpen || targetDocDirty)
                        {
                            nonLockedDirtyOrOpenExtRefs++;
                        }
                        else if (er.Status != (int)swExternalReferenceStatus_e.swExternalReferenceInContext &&
                                 blockAssessment != null &&
                                 blockAssessment.MatchedDirtyAssemblyPaths.Count > 0)
                        {
                            nonLockedDirtyOrOpenExtRefs++;
                        }
                    }

                    if (nonLockedDirtyOrOpenExtRefs > 0)
                    {
                        freshnessBlocks.Add("non_locked_ext_refs_to_dirty_asm=" + nonLockedDirtyOrOpenExtRefs + "/" + probe.PartExternalRefCount);
                    }
                    else if (blockAssessment != null && blockAssessment.MatchedDirtyAssemblyPaths.Count > 0 &&
                             probe.ExternalRefs.Count == 0)
                    {
                        freshnessBlocks.Add("ext_refs_detail_unavailable_count=" + probe.PartExternalRefCount);
                    }
                }

                proof.SourceFreshnessVerified = freshnessBlocks.Count == 0;
                proof.FreshnessReason = freshnessBlocks.Count == 0
                    ? "VERIFIED_CLEAN_VISIBLE_AND_NO_DIRTY_INCONTEXT_EXTREF"
                    : "UNVERIFIED: " + string.Join("; ", freshnessBlocks);
                proof.ProvenanceSummary =
                    "draw=" + Path.GetFileName(probe.DrawingPath) +
                    " sheet=" + probe.SheetName +
                    " view=" + probe.ViewName +
                    " cfg=" + probe.RequestedConfig +
                    " activeCfg=" + probe.ActiveModelConfig +
                    " ds=" + probe.DisplayState +
                    " body=" + probe.BodyResolutionMethod +
                    " extRefs=" + probe.PartExternalRefCount +
                    " fresh=" + proof.SourceFreshnessVerified;
            }
            catch (Exception ex)
            {
                proof.SourceFreshnessVerified = false;
                proof.FreshnessReason = "PROOF_ERROR: " + ex.Message;
                LogDebug("[CD PILOT PROOF ERROR] " + ex.Message);
            }
            return proof;
        }

        private static string CdFormatProvenanceLog(
            CdDirectFlatSideProbe probe,
            CdFlatSideProof proof,
            CdWorkingCopyBlockAssessment blockAssessment,
            FlatDrawingViewSideResult workingCopy)
        {
            if (probe == null || proof == null) return "unavailable";
            string asmList = blockAssessment != null && blockAssessment.MatchedDirtyAssemblyPaths.Count > 0
                ? string.Join("|", blockAssessment.MatchedDirtyAssemblyPaths.Select(Path.GetFileName))
                : "none";
            string extStatuses = probe.ExternalRefs.Count > 0
                ? string.Join(",", probe.ExternalRefs.Select(e => e.Status).Distinct())
                : "none";
            string workerMeta = string.Format(CultureInfo.InvariantCulture,
                "worker={0} bbox2d={1}({2:F3}/{3:F3},arcs={4}) drawRebuild2={5} outOfDateViews={6} ",
                probe.WorkerMode ?? "LIVE_HIDDEN",
                probe.Geom2DAvailable ? (probe.Geom2DVerified ? "MATCH" : "MISMATCH") : "UNAVAIL",
                probe.Geom2DDeltaWMm,
                probe.Geom2DDeltaHMm,
                probe.Geom2DArcCount,
                probe.DrawingNeedsRebuild2,
                probe.OutOfDateViewCount);
            return workerMeta + string.Format(CultureInfo.InvariantCulture,
                "view={0} sheet={1} draw=\"{2}\" part=\"{3}\" expectedPart=\"{4}\" activeCfg=\"{5}\" viewCfg=\"{6}\" ds=\"{7}\" bodySrc={8} vis={9}/{10} selBodies={11} activeBodies={12} frontFaces={13} backFaces={14} frontPinkMm2={15:F1} backPinkMm2={16:F1} frontSrc={17} backSrc={18} extRefs={19} extStatuses=[{20}] drawDirty={21} partDirty={22} cfgDirty={23} cfgRebuild={24} partRebuild2={25} viewOutOfDate={26} disableAuto={27} lightweight={28} wcBlock={29} dirtyAsms=[{30}] proof=[D={31},P={32},C={33},DS={34},Body={35},Color={36},Fresh={37}] freshnessReason=\"{38}\" faceAudit=[{39}]",
                probe.ViewName,
                probe.SheetName,
                probe.DrawingPath,
                probe.ViewReferencedPartPath,
                probe.ExpectedPartPath,
                probe.ActiveModelConfig,
                probe.RequestedConfig,
                probe.DisplayState,
                probe.BodyResolutionMethod,
                probe.MatchedVisibleFaceCount,
                probe.VisibleFaceCount,
                probe.ViewSelectiveBodyCount,
                probe.ActiveConfigSolidBodyCount,
                probe.FrontPlanarFaceCount,
                probe.BackPlanarFaceCount,
                probe.FrontPinkAreaMm2,
                probe.BackPinkAreaMm2,
                probe.FrontAppearanceSources,
                probe.BackAppearanceSources,
                probe.PartExternalRefCount,
                extStatuses,
                probe.DrawingDirty,
                probe.PartDirty,
                probe.RequestedConfigDirty,
                probe.RequestedConfigNeedsRebuild,
                probe.PartNeedsRebuild2,
                probe.ViewModelOutOfDate,
                probe.ViewDisableAutoUpdate,
                probe.ViewLightweight,
                blockAssessment != null ? blockAssessment.BlockCategory : "NONE",
                asmList,
                proof.DrawingPathVerified,
                proof.ReferencedPartPathVerified,
                proof.ConfigurationVerified,
                proof.DisplayStateVerified,
                proof.FlatPatternBodyVerified,
                proof.FaceColorCompleteAndUnambiguous,
                proof.SourceFreshnessVerified,
                proof.FreshnessReason,
                string.Join(" ; ", probe.FaceAuditSummary.Take(8)));
        }

        private static bool CdSameFace(Face2 first, Face2 second)
        {
            if (first == null || second == null) return false;
            try { return first.IsSame(second); } catch { return false; }
        }

        private static bool CdPink(double[] m)
        {
            if (m == null || m.Length < 3) return false;
            double r = m[0], g = m[1], b = m[2];
            if (r < 0 || r > 1 || g < 0 || g > 1 || b < 0 || b > 1) return false;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            // Same recognition thresholds as UraOmoteChecker.IsPinkMaterial.
            return r > 0.45 && r >= g + 0.08 && b >= g - 0.05 && max - min > 0.08;
        }

        // Unlike CdPink(), this is a *data-quality* guard. White/default paint
        // may be valid; missing or unassigned RGB must be treated as UNKNOWN.
        private static bool CdKnownRgb(double[] rgb)
        {
            if (rgb == null || rgb.Length < 3) return false;
            for (int i = 0; i < 3; i++)
            {
                if (double.IsNaN(rgb[i]) || double.IsInfinity(rgb[i]) ||
                    rgb[i] < 0.0 || rgb[i] > 1.0)
                    return false;
            }
            return true;
        }

        private sealed class CdAppearanceEntry
        {
            public object Entity;
            public double[] Rgb;
            private bool _facesLoaded;
            private Face2[] _ownedFaces;

            public Face2[] GetOwnedFaces()
            {
                if (_facesLoaded) return _ownedFaces;
                _facesLoaded = true;
                try
                {
                    Array raw = (Entity as Body2)?.GetFaces() as Array
                        ?? (Entity as Feature)?.GetFaces() as Array;
                    if (raw == null || raw.Length == 0) return null;
                    var list = new List<Face2>(raw.Length);
                    foreach (object item in raw)
                    {
                        Face2 f = item as Face2;
                        if (f != null) list.Add(f);
                    }
                    _ownedFaces = list.ToArray();
                }
                catch
                {
                    _ownedFaces = null;
                }
                return _ownedFaces;
            }
        }

        private bool CdSameObject(object first, object second)
        {
            if (first == null || second == null) return false;
            if (ReferenceEquals(first, second)) return true;
            try
            {
                return swApp != null &&
                    swApp.IsSame(first, second) == (int)swObjectEquality.swObjectSame;
            }
            catch { return false; }
        }

        private static bool CdSameRgb(double[] first, double[] second)
        {
            if (!CdKnownRgb(first) || !CdKnownRgb(second)) return false;
            for (int i = 0; i < 3; i++)
                if (Math.Abs(first[i] - second[i]) > 1e-4) return false;
            return true;
        }

        private static double[] CdDisplayStateRgb(Array properties, int index)
        {
            if (properties == null || index < 0) return null;
            try
            {
                object value = index < properties.Length
                    ? properties.GetValue(index + properties.GetLowerBound(0)) : null;
                Array nested = value as Array;
                if (nested != null && nested.Length >= 3)
                {
                    int lb = nested.GetLowerBound(0);
                    return new[] { Convert.ToDouble(nested.GetValue(lb)),
                        Convert.ToDouble(nested.GetValue(lb + 1)),
                        Convert.ToDouble(nested.GetValue(lb + 2)) };
                }
                int off = index * 9 + properties.GetLowerBound(0);
                if (properties.Length < (index + 1) * 9) return null;
                return new[] { Convert.ToDouble(properties.GetValue(off)),
                    Convert.ToDouble(properties.GetValue(off + 1)),
                    Convert.ToDouble(properties.GetValue(off + 2)) };
            }
            catch { return null; }
        }

        private static bool CdTryReadDisplayStateEntries(
            Array entities, Array values, string levelName,
            out List<CdAppearanceEntry> entries, out string error)
        {
            entries = new List<CdAppearanceEntry>();
            error = null;
            if (entities == null || entities.Length == 0) return true;
            if (values == null)
            {
                error = levelName + " display-state property values unavailable";
                return false;
            }
            int elb = entities.GetLowerBound(0);
            for (int i = 0; i < entities.Length; i++)
            {
                object entity = entities.GetValue(elb + i);
                if (entity == null) continue;
                entries.Add(new CdAppearanceEntry
                {
                    Entity = entity,
                    Rgb = CdDisplayStateRgb(values, i)
                });
            }
            return true;
        }

        private bool CdEntryMatches(CdAppearanceEntry entry, object target, Face2 ownerFace, bool isFaceLevel)
        {
            if (entry == null) return false;
            if (isFaceLevel)
                return CdSameFace(target as Face2, entry.Entity as Face2);
            if (CdSameObject(target, entry.Entity))
                return true;
            if (ownerFace == null) return false;
            if (entry.Entity is Body2 || entry.Entity is Feature)
            {
                Face2[] owned = entry.GetOwnedFaces();
                if (owned != null)
                {
                    foreach (Face2 f in owned)
                    {
                        if (CdSameFace(ownerFace, f)) return true;
                    }
                }
            }
            return false;
        }

        private bool CdResolveAppearanceLevel(
            object target,
            Face2 ownerFace,
            List<CdAppearanceEntry> legacyEntries,
            List<CdAppearanceEntry> renderEntries,
            bool isFaceLevel,
            string levelName,
            out double[] resolvedRgb,
            out string conflictReason)
        {
            resolvedRgb = null;
            conflictReason = null;
            if (target == null && (isFaceLevel || ownerFace == null)) return true;

            double[] legacyRgb = null;
            if (legacyEntries != null)
            {
                foreach (CdAppearanceEntry entry in legacyEntries)
                {
                    if (!CdEntryMatches(entry, target, ownerFace, isFaceLevel)) continue;
                    if (!CdKnownRgb(entry.Rgb))
                    {
                        conflictReason = levelName + " display-state color is invalid";
                        return false;
                    }
                    if (legacyRgb != null && !CdSameRgb(legacyRgb, entry.Rgb))
                    {
                        conflictReason = "conflicting legacy " + levelName + " display-state colors";
                        return false;
                    }
                    legacyRgb = entry.Rgb;
                }
            }

            double[] renderRgb = null;
            if (renderEntries != null)
            {
                foreach (CdAppearanceEntry entry in renderEntries)
                {
                    if (!CdEntryMatches(entry, target, ownerFace, isFaceLevel)) continue;
                    if (!CdKnownRgb(entry.Rgb))
                    {
                        conflictReason = levelName + " render color is invalid";
                        return false;
                    }
                    if (renderRgb != null && !CdSameRgb(renderRgb, entry.Rgb))
                    {
                        conflictReason = "conflicting " + levelName + " render materials";
                        return false;
                    }
                    renderRgb = entry.Rgb;
                }
            }

            if (legacyRgb != null && renderRgb != null && CdPink(legacyRgb) != CdPink(renderRgb))
            {
                conflictReason = "conflicting " + levelName + " paint from render and legacy sources";
                return false;
            }
            resolvedRgb = renderRgb ?? legacyRgb;
            return true;
        }

        private static double CdFaceViewZ(Face2 face, MathUtility math, MathTransform viewXform)
        {
            try
            {
                double[] normal = face == null ? null : face.Normal as double[];
                if (normal == null || normal.Length < 3) return 0;
                MathVector v = math.CreateVector(normal) as MathVector;
                v = v == null ? null : v.MultiplyTransform(viewXform) as MathVector;
                double[] xyz = v == null ? null : v.ArrayData as double[];
                if (xyz == null || xyz.Length < 3) return 0;
                double len = Math.Sqrt(xyz[0] * xyz[0] + xyz[1] * xyz[1] + xyz[2] * xyz[2]);
                return len > 1e-12 ? xyz[2] / len : 0;
            }
            catch { return 0; }
        }

        private bool CdIsDrawingHiddenForView(SolidWorks.Interop.sldworks.View view, ModelDoc2 ownerDrawing)
        {
            if (ownerDrawing != null)
            {
                try { return !ownerDrawing.Visible; } catch { return strictHiddenBatch; }
            }
            if (strictHiddenBatch) return true;
            try
            {
                Array docs = swApp?.GetDocuments() as Array;
                if (docs == null) return false;
                foreach (object docObj in docs)
                {
                    ModelDoc2 doc = docObj as ModelDoc2;
                    DrawingDoc drw = docObj as DrawingDoc;
                    if (doc == null || drw == null) continue;
                    SolidWorks.Interop.sldworks.View cur = drw.GetFirstView() as SolidWorks.Interop.sldworks.View;
                    while (cur != null)
                    {
                        if (CdSameObject(cur, view)) return !doc.Visible;
                        cur = cur.GetNextView() as SolidWorks.Interop.sldworks.View;
                    }
                }
            }
            catch { }
            return false;
        }

        private Body2 CdResolveHiddenFlatBody(
            SolidWorks.Interop.sldworks.View view,
            PartDoc part,
            bool activeConfigSame,
            List<CdAppearanceEntry> dsFaceEntries,
            MathUtility math,
            MathTransform xform,
            out string failReason)
        {
            failReason = null;
            if (!view.IsModelLoaded() || view.SuppressState != 0)
            {
                failReason = "GetVisibleEntities2 empty and hidden view model not loaded/suppressed";
                return null;
            }

            var candidateBodies = new List<Body2>();
            foreach (CdAppearanceEntry entry in dsFaceEntries)
            {
                Face2 face = entry.Entity as Face2;
                Body2 candidate = face?.GetBody() as Body2;
                if (candidate == null) continue;
                bool seen = false;
                foreach (Body2 existing in candidateBodies)
                {
                    if (CdSameObject(existing, candidate)) { seen = true; break; }
                }
                if (!seen) candidateBodies.Add(candidate);
            }
            if (candidateBodies.Count == 0)
            {
                failReason = "GetVisibleEntities2 empty in hidden view and display-state has no explicit face body";
                return null;
            }
            if (candidateBodies.Count > 1)
            {
                failReason = "hidden-view display-state faces span multiple bodies";
                return null;
            }

            Body2 body = candidateBodies[0];
            if (!activeConfigSame)
            {
                Array activeBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
                if (activeBodies != null)
                {
                    foreach (object activeObj in activeBodies)
                    {
                        if (CdSameObject(body, activeObj))
                        {
                            failReason = "hidden-view body matches active non-flat configuration body";
                            return null;
                        }
                    }
                }
            }

            Array bodyFaces = body.GetFaces() as Array;
            if (bodyFaces == null || bodyFaces.Length == 0)
            {
                failReason = "hidden-view flat-pattern body faces unavailable";
                return null;
            }
            double posA = 0, negA = 0, otherA = 0;
            foreach (object faceObj in bodyFaces)
            {
                Face2 f = faceObj as Face2;
                if (f == null) continue;
                double area = f.GetArea();
                if (area <= 0) continue;
                double z = CdFaceViewZ(f, math, xform);
                if (z >= 0.98) posA += area;
                else if (z <= -0.98) negA += area;
                else otherA += area;
            }
            double totalA = posA + negA + otherA;
            if (posA <= 1e-12 || negA <= 1e-12 || totalA <= 0 ||
                (posA + negA) / totalA < 0.60 ||
                Math.Min(posA, negA) < Math.Max(posA, negA) * 0.70)
            {
                failReason = "hidden-view body failed flat-pattern geometry verification";
                return null;
            }
            return body;
        }

        private static void CdReadExternalReferences(ModelDoc2 model, CdDirectFlatSideProbe probe)
        {
            if (model == null || probe == null) return;
            try
            {
                ModelDocExtension ext = model.Extension;
                if (ext == null) return;
                int count = ext.ListExternalFileReferencesCount();
                probe.PartExternalRefCount = count;
                if (count <= 0) return;

                object mp = null, comp = null, feat = null, dt = null, st = null, rfn = null, fc = null, co = null, cn = null;
                ext.ListExternalFileReferences2(out mp, out comp, out feat, out dt, out st, out rfn, out fc, out co, out cn);
                Array aMp = mp as Array;
                Array aFeat = feat as Array;
                Array aSt = st as Array;
                if (aMp == null) return;

                int lbMp = aMp.GetLowerBound(0);
                int lbFeat = aFeat != null ? aFeat.GetLowerBound(0) : 0;
                int lbSt = aSt != null ? aSt.GetLowerBound(0) : 0;
                for (int i = 0; i < aMp.Length; i++)
                {
                    string refPath = Convert.ToString(aMp.GetValue(lbMp + i) ?? "");
                    string featName = aFeat != null && i < aFeat.Length
                        ? Convert.ToString(aFeat.GetValue(lbFeat + i) ?? "") : "";
                    int status = -1;
                    if (aSt != null && i < aSt.Length)
                    {
                        try { status = Convert.ToInt32(aSt.GetValue(lbSt + i)); }
                        catch { status = -1; }
                    }
                    probe.ExternalRefs.Add(new CdExternalRefRecord
                    {
                        FeatureName = featName,
                        ReferencedPath = refPath,
                        Status = status
                    });
                }
            }
            catch { }
        }

        private FlatDrawingViewSideResult CdTryFlatSideReadOnly(
            SolidWorks.Interop.sldworks.View view)
        {
            CdDirectFlatSideProbe _;
            return CdTryFlatSideReadOnlyDetailed(view, null, null, out _);
        }

        private FlatDrawingViewSideResult CdTryFlatSideReadOnlyCore(
            SolidWorks.Interop.sldworks.View view, ModelDoc2 ownerDrawing)
        {
            CdDirectFlatSideProbe _;
            return CdTryFlatSideReadOnlyDetailed(view, ownerDrawing, null, out _);
        }

        // This method MUST be fail-closed: null PinkFacingViewer means no direct verdict.
        // Reading a face's color without verifying its exact Configuration, Display State,
        // and actual view visibility MUST NOT produce an OK/NG verdict.
        private FlatDrawingViewSideResult CdTryFlatSideReadOnlyDetailed(
            SolidWorks.Interop.sldworks.View view,
            ModelDoc2 ownerDrawing,
            string expectedPartPath,
            out CdDirectFlatSideProbe probe)
        {
            return CdTryFlatSideDetailedOnSession(
                swApp, view, ownerDrawing, expectedPartPath, allowIsolatedCopyActivation: false, out probe);
        }

        private static int CdCountOutOfDateViewsOnActiveSheet(ModelDoc2 ownerDrawing)
        {
            DrawingDoc drw = ownerDrawing as DrawingDoc;
            if (drw == null) return 0;
            int count = 0;
            try
            {
                SolidWorks.Interop.sldworks.View cur =
                    drw.GetFirstView() as SolidWorks.Interop.sldworks.View;
                while (cur != null)
                {
                    try
                    {
                        if (cur.Type != (int)swDrawingViewTypes_e.swDrawingSheet &&
                            cur.IsModelOutOfDate())
                        {
                            count++;
                        }
                    }
                    catch { }
                    cur = cur.GetNextView() as SolidWorks.Interop.sldworks.View;
                }
            }
            catch { }
            return count;
        }

        private static double CdGetViewScaleSafe(SolidWorks.Interop.sldworks.View view, MathTransform xform)
        {
            try
            {
                double s = view.ScaleDecimal;
                if (s > 1e-9 && !double.IsNaN(s) && !double.IsInfinity(s))
                    return s;
            }
            catch { }
            try
            {
                double[] xd = xform?.ArrayData as double[];
                if (xd != null && xd.Length >= 13 && xd[12] > 1e-9)
                    return xd[12];
            }
            catch { }
            return 1.0;
        }

        private static void CdReleaseComObjectSafe(object comObj)
        {
            if (comObj != null && System.Runtime.InteropServices.Marshal.IsComObject(comObj))
            {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(comObj); }
                catch { }
            }
        }

        private static void CdAccumulateTransformedPointMm(
            MathUtility math,
            MathTransform xform,
            double scale,
            object rawPt,
            ref double minX,
            ref double maxX,
            ref double minY,
            ref double maxY,
            ref bool hasPoint)
        {
            double[] arr = rawPt as double[];
            if (arr == null || arr.Length < 3 || math == null || xform == null)
                return;
            MathPoint mp = null;
            MathPoint tp = null;
            try
            {
                mp = math.CreatePoint(new[] { arr[0], arr[1], arr[2] }) as MathPoint;
                if (mp == null) return;
                tp = mp.MultiplyTransform(xform) as MathPoint;
                double[] td = tp?.ArrayData as double[];
                if (td == null || td.Length < 2) return;
                double xMm = (td[0] / scale) * 1000.0;
                double yMm = (td[1] / scale) * 1000.0;
                if (double.IsNaN(xMm) || double.IsInfinity(xMm) ||
                    double.IsNaN(yMm) || double.IsInfinity(yMm))
                    return;
                if (xMm < minX) minX = xMm;
                if (xMm > maxX) maxX = xMm;
                if (yMm < minY) minY = yMm;
                if (yMm > maxY) maxY = yMm;
                hasPoint = true;
            }
            finally
            {
                CdReleaseComObjectSafe(tp);
                CdReleaseComObjectSafe(mp);
            }
        }

        private static void CdAccumulate2DPoint(
            DxfPoint pt,
            ref double minX,
            ref double maxX,
            ref double minY,
            ref double maxY,
            ref bool hasAny)
        {
            if (double.IsNaN(pt.X) || double.IsInfinity(pt.X) ||
                double.IsNaN(pt.Y) || double.IsInfinity(pt.Y))
                return;

            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.Y > maxY) maxY = pt.Y;
            hasAny = true;
        }

        // Compute tight 2D edge bounds via curve evaluation & arc cardinal extrema.
        // Do NOT read e.Bounds for ARC edges because DxfGeometry.Circle sets e.Bounds
        // to the full-circle AABB rather than the swept arc AABB.
        internal static void CdAccumulateTightEdgeBounds(
            DxfEdge e,
            ref double minX,
            ref double maxX,
            ref double minY,
            ref double maxY,
            ref bool hasAny)
        {
            if (e == null) return;

            double eMinX = double.PositiveInfinity, eMinY = double.PositiveInfinity;
            double eMaxX = double.NegativeInfinity, eMaxY = double.NegativeInfinity;
            bool edgeAdded = false;

            string edgeType = e.Type ?? "";
            if (string.Equals(edgeType, "LINE", StringComparison.OrdinalIgnoreCase))
            {
                CdAccumulate2DPoint(e.Start, ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                CdAccumulate2DPoint(e.End, ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
            }
            else if (string.Equals(edgeType, "ARC", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(edgeType, "CIRCLE", StringComparison.OrdinalIgnoreCase))
            {
                if (e.Evaluate != null)
                {
                    CdAccumulate2DPoint(e.At(0.0), ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                    CdAccumulate2DPoint(e.At(1.0), ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                }
                else
                {
                    CdAccumulate2DPoint(e.Start, ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                    CdAccumulate2DPoint(e.End, ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                }

                if (e.Radius > 0 && Math.Abs(e.Sweep) > 1e-12)
                {
                    const double halfPi = Math.PI / 2.0;
                    double lo = Math.Min(e.StartAngle, e.StartAngle + e.Sweep);
                    double hi = Math.Max(e.StartAngle, e.StartAngle + e.Sweep);
                    int kStart = (int)Math.Ceiling(lo / halfPi - 1e-9);
                    int kEnd = (int)Math.Floor(hi / halfPi + 1e-9);
                    if (kEnd - kStart > 16) kEnd = kStart + 16;

                    for (int k = kStart; k <= kEnd; k++)
                    {
                        double angle = k * halfPi;
                        double t = (angle - e.StartAngle) / e.Sweep;
                        if (t >= -1e-9 && t <= 1.0 + 1e-9)
                        {
                            double clampedT = Math.Max(0.0, Math.Min(1.0, t));
                            DxfPoint cardinalPt = e.Evaluate != null
                                ? e.At(clampedT)
                                : new DxfPoint(
                                    e.Center.X + Math.Cos(angle) * e.Radius,
                                    e.Center.Y + Math.Sin(angle) * e.Radius);
                            CdAccumulate2DPoint(cardinalPt, ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                        }
                    }

                    if (e.Evaluate != null)
                    {
                        const int arcSteps = 32;
                        for (int s = 1; s < arcSteps; s++)
                            CdAccumulate2DPoint(e.At(s / (double)arcSteps), ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                    }
                }
                else if (e.Evaluate != null)
                {
                    const int fallbackSteps = 64;
                    for (int s = 0; s <= fallbackSteps; s++)
                        CdAccumulate2DPoint(e.At(s / (double)fallbackSteps), ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
                }
            }
            else if (e.Evaluate != null)
            {
                const int curveSteps = 64;
                for (int s = 0; s <= curveSteps; s++)
                    CdAccumulate2DPoint(e.At(s / (double)curveSteps), ref eMinX, ref eMaxX, ref eMinY, ref eMaxY, ref edgeAdded);
            }

            if (!edgeAdded)
            {
                DxfBox b = e.Bounds;
                if (!double.IsInfinity(b.MinX) && !double.IsInfinity(b.MaxX) &&
                    !double.IsInfinity(b.MinY) && !double.IsInfinity(b.MaxY))
                {
                    eMinX = b.MinX;
                    eMaxX = b.MaxX;
                    eMinY = b.MinY;
                    eMaxY = b.MaxY;
                    edgeAdded = true;
                }
            }

            if (edgeAdded)
            {
                if (eMinX < minX) minX = eMinX;
                if (eMaxX > maxX) maxX = eMaxX;
                if (eMinY < minY) minY = eMinY;
                if (eMaxY > maxY) maxY = eMaxY;
                hasAny = true;
            }
        }

        private static void CdVerifyView2DGeometryMatchesBody(
            SolidWorks.Interop.sldworks.View view,
            Body2 body,
            MathUtility math,
            MathTransform xform,
            CdDirectFlatSideProbe probe,
            bool skipLiveDrawingGraphics)
        {
            if (probe == null || view == null || body == null || math == null || xform == null)
                return;

            // The display-state body can be read while the Drawing is hidden,
            // but it does not prove that the view has a graphics context.
            // GetPolyLinesAndCurves can fail in native code in that context.
            if (skipLiveDrawingGraphics || !probe.DrawingVisible ||
                !string.Equals(probe.BodyResolutionMethod, "VISIBLE_ENTITIES2", StringComparison.Ordinal))
            {
                probe.Geom2DAvailable = false;
                probe.Geom2DVerified = false;
                probe.Geom2DFailureReason = "view_graphics_not_verified";
                LogDebug("[FLAT 2D BBOX SKIP] view=" + probe.ViewName +
                    " reason=" + probe.Geom2DFailureReason + " silent=" + skipLiveDrawingGraphics +
                    " drawingVisible=" + probe.DrawingVisible + " bodySource=" + probe.BodyResolutionMethod);
                return;
            }

            double[] rawBuffer = null;
            LogDebug("[FLAT 2D BBOX BEGIN] view=" + probe.ViewName);
            try { rawBuffer = view.GetPolyLinesAndCurves((short)1) as double[]; }
            catch { rawBuffer = null; }
            LogDebug("[FLAT 2D BBOX END] view=" + probe.ViewName +
                " bufferLength=" + (rawBuffer?.Length ?? 0));

            if (rawBuffer == null || rawBuffer.Length == 0)
            {
                probe.Geom2DAvailable = false;
                probe.Geom2DFailureReason = "view_polylines_empty";
                return;
            }

            DrawingNormalizationReport report;
            List<DxfEdge> viewEdges = DrawingViewCurveBuffer.Read(rawBuffer, 1.0, out report, false);
            if (viewEdges == null || viewEdges.Count == 0)
            {
                probe.Geom2DAvailable = false;
                probe.Geom2DFailureReason = "parsed_view_edges_empty";
                return;
            }

            double plcMinX = double.PositiveInfinity, plcMinY = double.PositiveInfinity;
            double plcMaxX = double.NegativeInfinity, plcMaxY = double.NegativeInfinity;
            bool hasPlc = false;
            int arcCount = 0;

            foreach (DxfEdge e in viewEdges)
            {
                if (e == null) continue;
                if (string.Equals(e.Type, "ARC", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.Type, "CIRCLE", StringComparison.OrdinalIgnoreCase))
                {
                    arcCount++;
                }
                CdAccumulateTightEdgeBounds(e, ref plcMinX, ref plcMaxX, ref plcMinY, ref plcMaxY, ref hasPlc);
            }

            probe.Geom2DArcCount = arcCount;
            if (!hasPlc)
            {
                probe.Geom2DAvailable = false;
                probe.Geom2DFailureReason = "view_edge_bounds_invalid";
                return;
            }

            Array bodyEdges = null;
            try { bodyEdges = body.GetEdges() as Array; }
            catch { bodyEdges = null; }
            if (bodyEdges == null || bodyEdges.Length == 0)
            {
                probe.Geom2DAvailable = true;
                probe.Geom2DVerified = false;
                probe.Geom2DFailureReason = "body_edges_empty";
                return;
            }

            double scale = CdGetViewScaleSafe(view, xform);
            double bMinX = double.PositiveInfinity, bMinY = double.PositiveInfinity;
            double bMaxX = double.NegativeInfinity, bMaxY = double.NegativeInfinity;
            bool hasBodyPts = false;

            foreach (object edgeObj in bodyEdges)
            {
                Edge edge = edgeObj as Edge;
                if (edge == null) continue;
                CurveParamData cpd = null;
                try
                {
                    try { cpd = edge.GetCurveParams3(); } catch { cpd = null; }
                    if (cpd != null)
                    {
                        CdAccumulateTransformedPointMm(math, xform, scale, cpd.StartPoint, ref bMinX, ref bMaxX, ref bMinY, ref bMaxY, ref hasBodyPts);
                        CdAccumulateTransformedPointMm(math, xform, scale, cpd.EndPoint, ref bMinX, ref bMaxX, ref bMinY, ref bMaxY, ref hasBodyPts);
                        bool isLine = cpd.CurveType == (int)swCurveTypes_e.LINE_TYPE;
                        double uMin = cpd.UMinValue;
                        double uMax = cpd.UMaxValue;
                        if (!isLine && !double.IsNaN(uMin) && !double.IsNaN(uMax) && Math.Abs(uMax - uMin) > 1e-12)
                        {
                            const int steps = 32;
                            for (int s = 1; s < steps; s++)
                            {
                                double u = uMin + (uMax - uMin) * (s / (double)steps);
                                object ev = null;
                                try { ev = edge.Evaluate2(u, 0); } catch { ev = null; }
                                CdAccumulateTransformedPointMm(math, xform, scale, ev, ref bMinX, ref bMaxX, ref bMinY, ref bMaxY, ref hasBodyPts);
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            Vertex sv = edge.GetStartVertex() as Vertex;
                            Vertex ev = edge.GetEndVertex() as Vertex;
                            if (sv != null) CdAccumulateTransformedPointMm(math, xform, scale, sv.GetPoint(), ref bMinX, ref bMaxX, ref bMinY, ref bMaxY, ref hasBodyPts);
                            if (ev != null) CdAccumulateTransformedPointMm(math, xform, scale, ev.GetPoint(), ref bMinX, ref bMaxX, ref bMinY, ref bMaxY, ref hasBodyPts);
                        }
                        catch { }
                    }
                }
                finally
                {
                    CdReleaseComObjectSafe(cpd);
                }
            }

            if (!hasBodyPts)
            {
                probe.Geom2DAvailable = true;
                probe.Geom2DVerified = false;
                probe.Geom2DFailureReason = "body_edge_projection_empty";
                return;
            }

            double plcW = plcMaxX - plcMinX;
            double plcH = plcMaxY - plcMinY;
            double bodyW = bMaxX - bMinX;
            double bodyH = bMaxY - bMinY;
            double dW = Math.Abs(plcW - bodyW);
            double dH = Math.Abs(plcH - bodyH);

            probe.Geom2DAvailable = true;
            probe.Geom2DDeltaWMm = dW;
            probe.Geom2DDeltaHMm = dH;

            const double toleranceMm = 0.35;
            if (dW <= toleranceMm && dH <= toleranceMm)
            {
                probe.Geom2DVerified = true;
                probe.Geom2DFailureReason = "";
            }
            else
            {
                probe.Geom2DVerified = false;
                probe.Geom2DFailureReason = string.Format(CultureInfo.InvariantCulture,
                    "bbox_mismatch(view={0:F2}x{1:F2},body={2:F2}x{3:F2},dW={4:F3},dH={5:F3})",
                    plcW, plcH, bodyW, bodyH, dW, dH);
            }
        }

        internal FlatDrawingViewSideResult CdTryFlatSideDetailedOnSession(
            ISldWorks sessionApp,
            SolidWorks.Interop.sldworks.View view,
            ModelDoc2 ownerDrawing,
            string expectedPartPath,
            bool allowIsolatedCopyActivation,
            out CdDirectFlatSideProbe probe)
        {
            ISldWorks activeSw = sessionApp ?? swApp;
            FlatDrawingViewSideResult result = new FlatDrawingViewSideResult();
            probe = new CdDirectFlatSideProbe
            {
                ExpectedPartPath = expectedPartPath ?? "",
                WorkerMode = allowIsolatedCopyActivation ? "ISOLATED_VISIBLE_COPY" : "LIVE_HIDDEN"
            };
            string reason = "not started";
            try
            {
                if (ownerDrawing != null)
                {
                    try { probe.DrawingPath = ownerDrawing.GetPathName() ?? ""; } catch { }
                    try { probe.DrawingExists = !string.IsNullOrWhiteSpace(probe.DrawingPath) && File.Exists(probe.DrawingPath); } catch { }
                    try { probe.DrawingDirty = ownerDrawing.GetSaveFlag(); } catch { }
                    try { probe.DrawingVisible = ownerDrawing.Visible; } catch { }
                    try { probe.DrawingNeedsRebuild2 = ownerDrawing.Extension != null ? ownerDrawing.Extension.NeedsRebuild2 : -1; } catch { }
                    probe.OutOfDateViewCount = CdCountOutOfDateViewsOnActiveSheet(ownerDrawing);
                }

                if (view == null) { reason = "view null"; return result; }
                result.ViewName = view.Name ?? "";
                probe.ViewName = result.ViewName;
                try { probe.SheetName = (view.Sheet as Sheet)?.GetName() ?? ""; } catch { }
                try { probe.ViewModelLoaded = view.IsModelLoaded(); } catch { }
                try { probe.ViewSuppressState = view.SuppressState; } catch { }
                try { probe.ViewModelOutOfDate = view.IsModelOutOfDate(); } catch { }
                try { probe.ViewDisableAutoUpdate = view.DisableAutoUpdate; } catch { }
                try { probe.ViewLightweight = view.IsLightweight(); } catch { }
                try { probe.ViewSelectiveBodyCount = view.GetBodiesCount(); } catch { }

                result.Configuration = view.ReferencedConfiguration ?? "";
                result.DisplayState = view.DisplayState ?? "";
                probe.RequestedConfig = result.Configuration;
                probe.DisplayState = result.DisplayState;

                ModelDoc2 model = view.ReferencedDocument as ModelDoc2;
                PartDoc part = model as PartDoc;
                if (model != null)
                {
                    try { probe.ViewReferencedPartPath = model.GetPathName() ?? ""; } catch { }
                    try { probe.PartExists = !string.IsNullOrWhiteSpace(probe.ViewReferencedPartPath) && File.Exists(probe.ViewReferencedPartPath); } catch { }
                    try { probe.PartDirty = model.GetSaveFlag(); } catch { }
                    try { probe.PartNeedsRebuild2 = model.Extension != null ? model.Extension.NeedsRebuild2 : -1; } catch { }
                    try { probe.DisplayStateLinkedToConfig = model.ConfigurationManager != null && model.ConfigurationManager.LinkDisplayStatesToConfigurations; } catch { }
                    CdReadExternalReferences(model, probe);
                }

                if (model == null || part == null || result.Configuration.Length == 0 ||
                    result.DisplayState.Length == 0)
                { reason = "Part, config or display-state unavailable"; return result; }

                // Crucial guard: In live read-only mode, never activate a different config or mutate the user's model.
                // ONLY inside isolated temp copies (allowIsolatedCopyActivation == true) may we activate
                // (RequestedConfiguration, DisplayState) before reading visible bodies & RenderMaterials.
                Configuration activeCfg = model.ConfigurationManager.ActiveConfiguration;
                probe.ActiveModelConfig = activeCfg != null ? (activeCfg.Name ?? "") : "";
                bool activeConfigSame = activeCfg != null && string.Equals(activeCfg.Name,
                    result.Configuration, StringComparison.OrdinalIgnoreCase);
                probe.ActiveConfigMatchesRequested = activeConfigSame;
                Configuration cfg = activeConfigSame
                    ? activeCfg
                    : model.GetConfigurationByName(result.Configuration) as Configuration;
                if (cfg == null)
                {
                    reason = "referenced config differs from active model config and not found by name";
                    return result;
                }
                probe.RequestedConfigExists = true;
                try { probe.RequestedConfigDirty = cfg.IsDirty(); } catch { }
                try { probe.RequestedConfigNeedsRebuild = cfg.NeedsRebuild; } catch { }

                Array states = cfg.GetDisplayStates() as Array;
                bool stateFound = false;
                if (states != null)
                    foreach (object state in states)
                        if (string.Equals(Convert.ToString(state), result.DisplayState,
                            StringComparison.OrdinalIgnoreCase)) stateFound = true;
                probe.DisplayStateFound = stateFound;
                if (!stateFound)
                { reason = "view display-state not found in referenced config"; return result; }

                if (allowIsolatedCopyActivation)
                {
                    if (!activeConfigSame)
                    {
                        bool switched = false;
                        try { switched = model.ShowConfiguration2(result.Configuration); } catch { }
                        if (!switched)
                        {
                            reason = "isolated copy failed ShowConfiguration2(" + result.Configuration + ")";
                            return result;
                        }
                        activeCfg = model.ConfigurationManager.ActiveConfiguration;
                        probe.ActiveModelConfig = activeCfg != null ? (activeCfg.Name ?? "") : "";
                        activeConfigSame = activeCfg != null && string.Equals(activeCfg.Name,
                            result.Configuration, StringComparison.OrdinalIgnoreCase);
                        probe.ActiveConfigMatchesRequested = activeConfigSame;
                        if (!activeConfigSame || activeCfg == null)
                        {
                            reason = "isolated copy active config did not switch to " + result.Configuration;
                            return result;
                        }
                        cfg = activeCfg;
                    }
                    try { cfg.ApplyDisplayState(result.DisplayState); } catch { }
                }

                MathUtility math = activeSw?.GetMathUtility() as MathUtility;
                MathTransform xform = view.ModelToViewTransform;
                if (math == null || xform == null)
                { reason = "view transform unavailable"; return result; }

                // Read 4-level Display State properties scoped strictly to (Configuration, DisplayState):
                // Face (4) > Feature (3) > Body (2) > Model (1).
                // Never ApplyDisplayState, ActivateDoc, switch configuration, or read un-scoped face properties.
                object rawFaces, rawFeats, rawBodies;
                Array faceValues = cfg.GetDisplayStateFaceProperties(result.DisplayState, out rawFaces) as Array;
                Array featValues = cfg.GetDisplayStateFeatureProperties(result.DisplayState, out rawFeats) as Array;
                Array bodyValues = cfg.GetDisplayStateBodyProperties(result.DisplayState, out rawBodies) as Array;

                List<CdAppearanceEntry> dsFaceEntries, dsFeatureEntries, dsBodyEntries;
                string entryError;
                if (!CdTryReadDisplayStateEntries(rawFaces as Array, faceValues, "face", out dsFaceEntries, out entryError) ||
                    !CdTryReadDisplayStateEntries(rawFeats as Array, featValues, "feature", out dsFeatureEntries, out entryError) ||
                    !CdTryReadDisplayStateEntries(rawBodies as Array, bodyValues, "body", out dsBodyEntries, out entryError))
                {
                    reason = entryError;
                    return result;
                }
                probe.DisplayStateBodyCount = dsBodyEntries.Count;

                // Official SOLIDWORKS 2024 IView API. Get visible faces for THIS view.
                Array visible = view.GetVisibleEntities2(null,
                    (int)swViewEntityType_e.swViewEntityType_Face) as Array;
                if (visible == null || visible.Length == 0)
                {
                    Component2 comp = (view.RootDrawingComponent as DrawingComponent)?.Component;
                    if (comp != null)
                        visible = view.GetVisibleEntities2(comp, (int)swViewEntityType_e.swViewEntityType_Face) as Array;
                }

                Body2 body;
                Array bodyFaces;
                string bodySource;
                if (visible != null && visible.Length > 0)
                {
                    probe.VisibleFaceCount = visible.Length;
                    // Fail closed on a missing flat body. NEVER fall back to Part.GetBodies2:
                    // that reads the active configuration, possibly the folded body.
                    Face2 visibleFace = visible.GetValue(visible.GetLowerBound(0)) as Face2;
                    body = visibleFace?.GetBody() as Body2;
                    if (body == null)
                    { reason = "visible face has no verified flat-pattern body"; return result; }

                    if (probe.ViewSelectiveBodyCount > 1)
                    {
                        probe.MultipleBodiesAmbiguous = true;
                        reason = "view displays multiple selective bodies";
                        return result;
                    }
                    if (probe.ViewSelectiveBodyCount == 1)
                    {
                        Array viewBodies = view.Bodies as Array;
                        if (viewBodies != null && viewBodies.Length == 1 &&
                            !CdSameObject(viewBodies.GetValue(viewBodies.GetLowerBound(0)), body))
                        {
                            probe.MultipleBodiesAmbiguous = true;
                            reason = "visible face body differs from view selective body";
                            return result;
                        }
                    }
                    if (activeConfigSame)
                    {
                        Array activeSolidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
                        probe.ActiveConfigSolidBodyCount = activeSolidBodies != null ? activeSolidBodies.Length : 0;
                        if (probe.ActiveConfigSolidBodyCount > 1 && probe.ViewSelectiveBodyCount <= 0)
                        {
                            probe.MultipleBodiesAmbiguous = true;
                            reason = "active flat configuration contains multiple solid bodies";
                            return result;
                        }
                    }

                    bodyFaces = body.GetFaces() as Array;
                    if (bodyFaces == null || bodyFaces.Length == 0)
                    { reason = "flat-pattern body faces unavailable"; return result; }
                    probe.BodyFaceCount = bodyFaces.Length;
                    try { probe.BodyIsSheetMetal = body.IsSheetMetal(); } catch { }

                    // Every returned visible face must actually belong to THIS one body.
                    // A mixed-body / unmatched face invalidates the direct conclusion.
                    int matchedVisibleFaces = 0;
                    foreach (object obj in visible)
                    {
                        Face2 viewFace = obj as Face2;
                        if (viewFace == null)
                        { reason = "visible view entity is not a Face2"; return result; }
                        bool matched = false;
                        foreach (object faceObject in bodyFaces)
                        {
                            if (CdSameFace(viewFace, faceObject as Face2))
                            { matched = true; break; }
                        }
                        if (!matched)
                        { reason = "visible face is not in the selected flat-pattern body"; return result; }
                        matchedVisibleFaces++;
                    }
                    probe.MatchedVisibleFaceCount = matchedVisibleFaces;
                    if (matchedVisibleFaces != visible.Length)
                    { reason = "visible face to body coverage is incomplete"; return result; }

                    double visiblePositive = 0, visibleNegative = 0;
                    foreach (object item in visible)
                    {
                        Face2 face = item as Face2;
                        if (face == null) continue;
                        bool bodyMatch = false;
                        foreach (object bodyItem in bodyFaces)
                        {
                            if (CdSameFace(face, bodyItem as Face2)) { bodyMatch = true; break; }
                        }
                        if (!bodyMatch) continue;
                        double z = CdFaceViewZ(face, math, xform);
                        if (Math.Abs(z) < 0.98) continue; // don't classify thickness edges
                        double area = face.GetArea();
                        if (area <= 0) continue;
                        if (z > 0) visiblePositive += area;
                        else visibleNegative += area;
                    }
                    if (visiblePositive <= 1e-12 ||
                        visiblePositive < (visiblePositive + visibleNegative) * 0.98)
                    {
                        // Mirrors CheckFlatDrawingView's z>0 viewer-facing convention.
                        // If the API's visible-face normal does not support it, do NOT guess.
                        reason = "visible faces fail viewer-side normal check";
                        return result;
                    }
                    bodySource = "VISIBLE_ENTITIES2";
                    probe.BodyResolutionMethod = bodySource;
                    LogDebug("[FLAT DIRECT BODY] view=" + result.ViewName +
                        " bodySource=" + bodySource +
                        " visible=" + visible.Length + " matched=" + matchedVisibleFaces +
                        " bodyFaces=" + bodyFaces.Length +
                        " viewConfig=" + result.Configuration + " displayState=" + result.DisplayState +
                        " activeConfigSame=" + activeConfigSame);
                }
                else
                {
                    if (!CdIsDrawingHiddenForView(view, ownerDrawing))
                    {
                        reason = "GetVisibleEntities2 returned no visible faces";
                        return result;
                    }
                    string hiddenFail;
                    body = CdResolveHiddenFlatBody(view, part, activeConfigSame, dsFaceEntries, math, xform, out hiddenFail);
                    if (body == null)
                    {
                        reason = hiddenFail;
                        return result;
                    }
                    bodyFaces = body.GetFaces() as Array;
                    if (bodyFaces == null || bodyFaces.Length == 0)
                    {
                        reason = "hidden-view flat-pattern body faces unavailable";
                        return result;
                    }
                    probe.BodyFaceCount = bodyFaces.Length;
                    try { probe.BodyIsSheetMetal = body.IsSheetMetal(); } catch { }
                    bodySource = "HIDDEN_DS_FACE_BODY";
                    probe.BodyResolutionMethod = bodySource;
                    LogDebug("[FLAT DIRECT BODY] view=" + result.ViewName +
                        " bodySource=" + bodySource +
                        " visible=0 bodyFaces=" + bodyFaces.Length +
                        " viewConfig=" + result.Configuration + " displayState=" + result.DisplayState +
                        " activeConfigSame=" + activeConfigSame);
                }

                CdVerifyView2DGeometryMatchesBody(view, body, math, xform, probe,
                    strictHiddenBatch && !allowIsolatedCopyActivation);

                var dsModelEntries = new List<CdAppearanceEntry>();
                double[] dsModelRaw = cfg.GetDisplayStateProperties(result.DisplayState) as double[];
                if (CdKnownRgb(dsModelRaw))
                {
                    dsModelEntries.Add(new CdAppearanceEntry
                    {
                        Entity = model,
                        Rgb = new[] { dsModelRaw[0], dsModelRaw[1], dsModelRaw[2] }
                    });
                }

                // RenderMaterials via swSpecifyDisplayState query the active configuration's display state.
                // Guard with activeConfigSame (either naturally or after isolated copy activation) so an
                // active config's state name cannot cross-contaminate a different ReferencedConfiguration.
                var rmFaceEntries = new List<CdAppearanceEntry>();
                var rmFeatureEntries = new List<CdAppearanceEntry>();
                var rmBodyEntries = new List<CdAppearanceEntry>();
                var rmModelEntries = new List<CdAppearanceEntry>();
                if (activeConfigSame)
                {
                    int option = (int)swDisplayStateOpts_e.swSpecifyDisplayState;
                    object stateArg = new[] { result.DisplayState };
                    int renderCount = model.Extension.GetRenderMaterialsCount2(option, stateArg);
                    Array render = model.Extension.GetRenderMaterials2(option, stateArg) as Array;
                    if (renderCount < 0 || (renderCount > 0 &&
                        (render == null || render.Length != renderCount)))
                    { reason = "render-material list ambiguous"; return result; }
                    if (render != null)
                    {
                        foreach (object renderObject in render)
                        {
                            RenderMaterial mat = renderObject as RenderMaterial;
                            if (mat == null) { reason = "render material unavailable"; return result; }
                            Array entities = mat.GetEntities() as Array;
                            if (mat.GetEntitiesCount() > 0 && entities == null)
                            { reason = "render entities unavailable"; return result; }
                            if (entities == null || entities.Length == 0) continue;
                            int color = mat.PrimaryColor;
                            if (color < 0 || mat.SecondaryColor != color)
                            { reason = "complex render color"; return result; }
                            double[] rgb = { (color & 255) / 255.0,
                                ((color >> 8) & 255) / 255.0,
                                ((color >> 16) & 255) / 255.0 };
                            foreach (object entity in entities)
                            {
                                if (entity is Face2)
                                    rmFaceEntries.Add(new CdAppearanceEntry { Entity = entity, Rgb = rgb });
                                else if (entity is Feature)
                                    rmFeatureEntries.Add(new CdAppearanceEntry { Entity = entity, Rgb = rgb });
                                else if (entity is Body2)
                                    rmBodyEntries.Add(new CdAppearanceEntry { Entity = entity, Rgb = rgb });
                                else if (entity is ModelDoc2)
                                    rmModelEntries.Add(new CdAppearanceEntry { Entity = entity, Rgb = rgb });
                                else
                                { reason = "unsupported render entity; cannot prove effective color"; return result; }
                            }
                        }
                    }
                }

                // Config/display-state scoped direct material property fallback (Face2.GetMaterialPropertyValues2,
                // Body2.MaterialPropertyValues2, ModelDoc2.MaterialPropertyValues): only query when the exact
                // configuration + display state is guaranteed active (isolated copy activation or matching single-DS).
                bool allowConfigDirectMaterial =
                    activeConfigSame &&
                    (allowIsolatedCopyActivation || (states != null && states.Length == 1));
                double[] directBodyMp = null;
                double[] directModelMp = null;
                if (allowConfigDirectMaterial)
                {
                    try
                    {
                        double[] rawBodyMp = body.MaterialPropertyValues2 as double[];
                        if (CdKnownRgb(rawBodyMp))
                            directBodyMp = new[] { rawBodyMp[0], rawBodyMp[1], rawBodyMp[2] };
                    }
                    catch { directBodyMp = null; }
                    try
                    {
                        double[] rawModelMp = model.MaterialPropertyValues as double[];
                        if (CdKnownRgb(rawModelMp))
                            directModelMp = new[] { rawModelMp[0], rawModelMp[1], rawModelMp[2] };
                    }
                    catch { directModelMp = null; }
                }

                double positiveArea = 0, negativeArea = 0, otherArea = 0;
                double positivePink = 0, negativePink = 0;
                var sources = new HashSet<string>(StringComparer.Ordinal);
                var frontSources = new HashSet<string>(StringComparer.Ordinal);
                var backSources = new HashSet<string>(StringComparer.Ordinal);
                foreach (object item in bodyFaces)
                {
                    Face2 face = item as Face2;
                    if (face == null) continue;
                    double area = face.GetArea();
                    if (area <= 0) continue;
                    double z = CdFaceViewZ(face, math, xform);
                    if (Math.Abs(z) < 0.98)
                    {
                        otherArea += area;
                        continue;
                    }
                    if (z > 0)
                    {
                        positiveArea += area;
                        probe.FrontPlanarFaceCount++;
                    }
                    else
                    {
                        negativeArea += area;
                        probe.BackPlanarFaceCount++;
                    }

                    double[] rgb;
                    string conflict;
                    string source = null;

                    if (!CdResolveAppearanceLevel(face, face, dsFaceEntries, rmFaceEntries, true, "face", out rgb, out conflict))
                    { reason = conflict; return result; }
                    if (rgb != null) source = "FACE";
                    else if (allowConfigDirectMaterial)
                    {
                        try
                        {
                            double[] faceMp = face.GetMaterialPropertyValues2(
                                (int)swInConfigurationOpts_e.swThisConfiguration, null) as double[];
                            if (CdKnownRgb(faceMp))
                            {
                                rgb = new[] { faceMp[0], faceMp[1], faceMp[2] };
                                source = "FACE_MAT";
                            }
                        }
                        catch { }
                    }

                    if (rgb == null)
                    {
                        Feature faceFeature = face.GetFeature() as Feature;
                        if (!CdResolveAppearanceLevel(faceFeature, face, dsFeatureEntries, rmFeatureEntries, false, "feature", out rgb, out conflict))
                        { reason = conflict; return result; }
                        if (rgb != null) source = "FEATURE";
                    }

                    if (rgb == null)
                    {
                        if (!CdResolveAppearanceLevel(body, face, dsBodyEntries, rmBodyEntries, false, "body", out rgb, out conflict))
                        { reason = conflict; return result; }
                        if (rgb != null) source = "BODY";
                        else if (directBodyMp != null)
                        {
                            rgb = directBodyMp;
                            source = "BODY_MAT";
                        }
                    }

                    if (rgb == null)
                    {
                        if (!CdResolveAppearanceLevel(model, face, dsModelEntries, rmModelEntries, false, "model", out rgb, out conflict))
                        { reason = conflict; return result; }
                        if (rgb != null) source = "MODEL";
                        else if (directModelMp != null)
                        {
                            rgb = directModelMp;
                            source = "MODEL_MAT";
                        }
                    }

                    // null / -1 / invalid RGB means UNKNOWN, *not* confirmed non-pink.
                    if (!CdKnownRgb(rgb))
                    {
                        reason = "effective color unresolved for a planar flat face";
                        return result;
                    }
                    if (source != null)
                    {
                        sources.Add(source);
                        if (z > 0) frontSources.Add(source);
                        else backSources.Add(source);
                    }
                    bool isPink = CdPink(rgb);
                    if (isPink)
                    {
                        if (z > 0) positivePink += area;
                        else negativePink += area;
                    }
                    if (probe.FaceAuditSummary.Count < 16)
                    {
                        probe.FaceAuditSummary.Add(string.Format(CultureInfo.InvariantCulture,
                            "z={0:F2} area={1:F1}mm2 src={2} rgb={3:F2},{4:F2},{5:F2} pink={6}",
                            z, area * 1000000.0, source ?? "NONE", rgb[0], rgb[1], rgb[2], isPink));
                    }
                }
                probe.TotalPositiveAreaMm2 = positiveArea * 1000000.0;
                probe.TotalNegativeAreaMm2 = negativeArea * 1000000.0;
                probe.TotalOtherAreaMm2 = otherArea * 1000000.0;
                result.FrontPinkAreaMm2 = positivePink * 1000000;
                result.BackPinkAreaMm2 = negativePink * 1000000;
                probe.FrontPinkAreaMm2 = result.FrontPinkAreaMm2;
                probe.BackPinkAreaMm2 = result.BackPinkAreaMm2;
                probe.FrontAppearanceSources = string.Join("+", frontSources);
                probe.BackAppearanceSources = string.Join("+", backSources);
                probe.CombinedAppearanceSources = string.Join("+", sources);
                probe.AllPlanarFacesResolvedUnambiguously = true;
                if (positiveArea <= 1e-12 || negativeArea <= 1e-12)
                { reason = "sheet metal pair of planar sides not found"; return result; }

                // Explicit pink must belong to exactly one side, with a clear margin.
                // Never infer front side solely from a lack of visible pink.
                bool frontPink = positivePink > positiveArea * 0.01;
                bool backPink = negativePink > negativeArea * 0.01;
                bool frontAbsent = positivePink < positiveArea * 0.001;
                bool backAbsent = negativePink < negativeArea * 0.001;
                if (frontPink && backAbsent) result.PinkFacingViewer = true;
                else if (backPink && frontAbsent) result.PinkFacingViewer = false;
                else { reason = "no unambiguous one-sided pink paint"; return result; }

                probe.HasExplicitPinkOnOneSideOnly = true;
                probe.VerdictPinkFacingViewer = result.PinkFacingViewer;

                string sourceList = probe.CombinedAppearanceSources;
                result.Message = "[Direct Drawing View / verified config+state] " +
                    (result.PinkFacingViewer.Value
                        ? "Mặt đang nhìn có màu hồng (ウラ)."
                        : "Mặt đang nhìn là mặt màu (表), mặt đối diện có màu hồng.");
                LogDebug("[FLAT DIRECT OK] view=" + result.ViewName +
                    " cfg=" + result.Configuration + " state=" + result.DisplayState +
                    " bodySource=" + bodySource +
                    " sources=" + sourceList +
                    " frontPinkMm2=" + result.FrontPinkAreaMm2 +
                    " backPinkMm2=" + result.BackPinkAreaMm2 +
                    " isUra=" + result.PinkFacingViewer.Value);
                return result;
            }
            catch (Exception ex)
            {
                reason = "direct read COM/API error: " + ex.Message;
                return result;
            }
            finally
            {
                if (!result.PinkFacingViewer.HasValue)
                {
                    probe.FailureReason = reason;
                    result.Message = "[Direct Drawing View chưa xác minh] " + reason;
                    LogDebug("[FLAT DIRECT UNKNOWN] view=" + result.ViewName + " reason=" + reason);
                }
            }
        }

        // ----- OPTIONAL DIAGNOSTICS (CHECK DRAWING ONLY; READ-ONLY) -----
        // Helps test Anti's hypothesis that this command or SOLIDWORKS implicitly
        // opens an assembly and marks it Dirty during the component-drawing batch.
        private Dictionary<string, string> CdSnapshotOpenAssemblies(string stage)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Array documents = swApp?.GetDocuments() as Array;
                if (documents == null) return result;
                foreach (object value in documents)
                {
                    ModelDoc2 doc = value as ModelDoc2;
                    if (doc == null || !IsAssemblyDocument(doc)) continue;
                    string path = doc.GetPathName() ?? "";
                    if (path.Length == 0) continue;
                    bool dirty = doc.GetSaveFlag();
                    bool readOnly = doc.IsOpenedReadOnly();
                    bool configDirty = false;
                    try { configDirty = doc.ConfigurationManager.ActiveConfiguration.IsDirty(); }
                    catch { }
                    string data = "dirty=" + dirty + " cfgDirty=" + configDirty +
                        " readOnly=" + readOnly;
                    result[path] = data;
                    LogDebug("[CD ASM SNAPSHOT] stage=" + stage +
                        " path=\"" + path + "\" " + data);
                }
            }
            catch (Exception ex) { LogDebug("[CD ASM SNAPSHOT ERROR] " + ex.Message); }
            return result;
        }

        #endregion

        private static void SaveDrawingValueLocation(
            DrawingDisplayedData data,
            string fieldName,
            NoteDiagnosticInfo note)
        {
            if (data == null || note == null ||
                string.IsNullOrWhiteSpace(fieldName))
            {
                return;
            }

            data.ValueLocations[fieldName] =
                new DrawingValueLocation
                {
                    X = note.X,
                    Y = note.Y,
                    ViewName =
                        !string.IsNullOrWhiteSpace(note.ViewName)
                            ? note.ViewName
                            : (note.SheetName ?? ""),
                    SheetName = note.SheetName ?? "",
                    Text = note.DisplayedText ?? ""
                };
        }

        private DrawingDisplayedData ExtractAllTitleBlockValues(
            List<NoteDiagnosticInfo> notes,
            List<TableDiagnosticInfo> tables,
            ModelDoc2 drawingDoc)
        {
            DrawingDisplayedData data = new DrawingDisplayedData();

            // Assembly drawings can keep title-block notes in the sheet-format
            // annotation collection instead of the normal View.GetFirstNote chain.
            // Never return early here, otherwise property/table fallback and
            // diagnostics are skipped completely.
            if (notes == null)
                notes = new List<NoteDiagnosticInfo>();
            notes = notes.Where(n => n != null && !n.IsHidden).ToList();

            if (tables == null)
                tables = new List<TableDiagnosticInfo>();

            // =========================================================================
            // CỤM 1: GÓC DƯỚI BÊN PHẢI (Bottom-Right Title Block: 部品番号, W, L, 数量)
            // =========================================================================
            NoteDiagnosticInfo partNoHeader = null;
            NoteDiagnosticInfo qtyHeader = null;

            foreach (var note in notes)
            {
                string norm = NormalizeText(note.DisplayedText);
                if (string.Equals(norm, "部品番号", StringComparison.OrdinalIgnoreCase))
                    partNoHeader = note;
                else if (string.Equals(norm, "数量", StringComparison.OrdinalIgnoreCase))
                    qtyHeader = note;
            }

            if (partNoHeader != null && qtyHeader != null &&
                Math.Abs(partNoHeader.Y - qtyHeader.Y) <= HeaderYBandTolerance &&
                partNoHeader.X < qtyHeader.X)
            {
                double headerY = (partNoHeader.Y + qtyHeader.Y) / 2.0;
                data.HeaderFound = true;
                data.HeaderY = headerY;

                NoteDiagnosticInfo wHeader = null;
                NoteDiagnosticInfo lHeader = null;

                foreach (var note in notes)
                {
                    if (note == partNoHeader || note == qtyHeader)
                        continue;

                    if (Math.Abs(note.Y - headerY) <= HeaderYBandTolerance &&
                        note.X > partNoHeader.X && note.X < qtyHeader.X)
                    {
                        string norm = NormalizeText(note.DisplayedText);
                        if (string.Equals(norm, "W", StringComparison.OrdinalIgnoreCase))
                            wHeader = note;
                        else if (string.Equals(norm, "L", StringComparison.OrdinalIgnoreCase))
                            lHeader = note;
                    }
                }

                List<HeaderColumnDef> headers = new List<HeaderColumnDef>();
                headers.Add(new HeaderColumnDef { Key = "PartNumber", HeaderNote = partNoHeader, X = partNoHeader.X });

                if (wHeader != null)
                    headers.Add(new HeaderColumnDef { Key = "Width", HeaderNote = wHeader, X = wHeader.X });
                if (lHeader != null)
                    headers.Add(new HeaderColumnDef { Key = "Length", HeaderNote = lHeader, X = lHeader.X });

                headers.Add(new HeaderColumnDef { Key = "Quantity", HeaderNote = qtyHeader, X = qtyHeader.X });
                headers.Sort((a, b) => a.X.CompareTo(b.X));

                for (int i = 0; i < headers.Count; i++)
                {
                    double minX;
                    double maxX;

                    if (i == 0)
                    {
                        double nextMid = (headers[i].X + headers[i + 1].X) / 2.0;
                        double widthSpan = nextMid - headers[i].X;
                        minX = headers[i].X - widthSpan;
                        maxX = nextMid;
                    }
                    else if (i == headers.Count - 1)
                    {
                        double prevMid = (headers[i - 1].X + headers[i].X) / 2.0;
                        double widthSpan = headers[i].X - prevMid;
                        minX = prevMid;
                        maxX = headers[i].X + widthSpan;
                    }
                    else
                    {
                        minX = (headers[i - 1].X + headers[i].X) / 2.0;
                        maxX = (headers[i].X + headers[i + 1].X) / 2.0;
                    }

                    headers[i].MinX = minX;
                    headers[i].MaxX = maxX;
                }

                foreach (var col in headers)
                {
                    NoteDiagnosticInfo bestValueNote = null;
                    double minVertDistance = double.MaxValue;

                    foreach (var note in notes)
                    {
                        if (note == partNoHeader || note == qtyHeader || note == wHeader || note == lHeader)
                            continue;

                        if (note.Y < headerY)
                        {
                            double vertDist = headerY - note.Y;
                            if (vertDist >= 0.0005 && vertDist <= ValueMaxYDistance)
                            {
                                if (note.X >= col.MinX && note.X <= col.MaxX)
                                {
                                    if (vertDist < minVertDistance)
                                    {
                                        minVertDistance = vertDist;
                                        bestValueNote = note;
                                    }
                                }
                            }
                        }
                    }

                    if (bestValueNote != null)
                    {
                        string disp = (bestValueNote.DisplayedText ?? "").Trim();
                        string raw = (bestValueNote.RawText ?? "").Trim();
                        string src = bestValueNote.Source;

                        switch (col.Key)
                        {
                            case "PartNumber":
                                data.PartNumber = disp;
                                data.PartNumberRaw = raw;
                                data.PartNumberSource = src;
                                SaveDrawingValueLocation(data, "部品番号", bestValueNote);
                                break;
                            case "Width":
                                data.Width = disp;
                                data.WidthRaw = raw;
                                data.WidthSource = src;
                                SaveDrawingValueLocation(data, "W", bestValueNote);
                                break;
                            case "Length":
                                data.Length = disp;
                                data.LengthRaw = raw;
                                data.LengthSource = src;
                                SaveDrawingValueLocation(data, "L", bestValueNote);
                                break;
                            case "Quantity":
                                data.Quantity = disp;
                                data.QuantityRaw = raw;
                                data.QuantitySource = src;
                                SaveDrawingValueLocation(data, "数量", bestValueNote);
                                break;
                        }
                    }
                }
            }

            // =========================================================================
            // CỤM 2: BẢNG 合番 CỦA DRAWING CHI TIẾT
            // =========================================================================
            // QUAN TRỌNG: parser này CHỈ dùng để đọc 合番.
            // Không được ghi đè data.Quantity từ bảng 合番, kể cả khi trong bảng
            // có số như G-5B:1, M-5B:1 hoặc BR-02:35枚.
            // 数量 của COMPONENT phải lấy đúng ô 数量 trong title block ở CỤM 1,
            // sau đó so với 数量 của đúng dòng Component trong SolidWorks BOM.
            ApplyPartGobanQuantityTableData(data, tables);
            if (string.IsNullOrWhiteSpace(data.Goban))
                MarkUnavailableGobanDisplay(data, tables);

            // =========================================================================
            // CỤM 3: GÓC DƯỚI BÊN TRÁI (Bottom-Left Block: DXFファイル名 & Part-ファイル名)
            // =========================================================================
            string dxfJobNo = "";
            string dxfPartNo = "";
            ApplyDisplayedPartFileName(data, notes);

            foreach (var note in notes)
            {
                string raw = note.RawText ?? "";
                string disp = (note.DisplayedText ?? "").Trim();

                // DXF Header & Value parts (Y <= 0.020, X <= 0.070)
                if (note.Y <= 0.020)
                {
                    if (raw.Contains("\"手配番号\"") || (note.X >= 0.030 && note.X <= 0.050 && !disp.Contains("/")))
                    {
                        if (string.IsNullOrWhiteSpace(dxfJobNo) && !string.IsNullOrWhiteSpace(disp))
                            dxfJobNo = disp;
                    }

                    if (disp.StartsWith("/") || raw.Contains("/ $PRP:\"部品番号\"") || raw.Contains("/$PRP:\"部品番号\""))
                    {
                        dxfPartNo = disp;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(dxfJobNo) && !string.IsNullOrWhiteSpace(dxfPartNo))
            {
                data.DxfFileName = CombineDxfFragments(dxfJobNo, dxfPartNo);
            }
            else if (!string.IsNullOrWhiteSpace(dxfJobNo) && !string.IsNullOrWhiteSpace(data.PartNumber))
            {
                data.DxfFileName = CombineDxfFragments(
                    dxfJobNo, "/" + data.PartNumber.Trim());
            }

            // =========================================================================
            // CỤM 4: GÓC TRÊN BÊN TRÁI (Top-Left Block: 工事No., 現場名, 品名, 材質, 板厚, No.)
            // =========================================================================
            foreach (var note in notes)
            {
                string raw = note.RawText ?? "";
                string disp = (note.DisplayedText ?? "").Trim();

                // 1. 工事番号 / 工事No. (X ≈ 0.062, Y ≈ 0.198)
                if (raw.Contains("\"工事番号\"") || raw.Contains("'工事番号'") ||
                    (note.Y >= 0.190 && note.X >= 0.050 && note.X <= 0.085 && Regex.IsMatch(disp, @"^\d+$")))
                {
                    if (string.IsNullOrWhiteSpace(data.JobNo))
                    {
                        data.JobNo = disp;
                        SaveDrawingValueLocation(data, "工事番号", note);
                    }
                }

                // 2. 現場名 (X ≈ 0.062, Y ≈ 0.192)
                if (raw.Contains("\"現場名\"") || raw.Contains("'現場名'") ||
                    (note.Y >= 0.188 && note.Y <= 0.195 && note.X >= 0.050 && note.X <= 0.100 && (disp.Contains("工事") || disp.Contains("AOYAMA"))))
                {
                    if (string.IsNullOrWhiteSpace(data.SiteName))
                    {
                        data.SiteName = disp;
                        SaveDrawingValueLocation(data, "現場名", note);
                    }
                }

                // A property link identifies the note; the value still comes
                // only from the displayed Drawing text, including manual edits.
                if (raw.Contains("\"品名\"") || raw.Contains("'品名'"))
                {
                    if (string.IsNullOrWhiteSpace(data.ProductName))
                    {
                        data.ProductName = disp;
                        SaveDrawingValueLocation(data, "品名", note);
                    }
                }

                // 4. 材質 (X ≈ 0.110, Y ≈ 0.196)
                if (raw.Contains("\"材質\"") || raw.Contains("'材質'") ||
                    (note.Y >= 0.190 && note.X >= 0.095 && note.X <= 0.125 && (disp.StartsWith("SUS") || disp.StartsWith("SECC") || disp.StartsWith("SPCC") || disp.StartsWith("NSD"))))
                {
                    if (string.IsNullOrWhiteSpace(data.Material))
                    {
                        data.Material = disp;
                        SaveDrawingValueLocation(data, "材質", note);
                    }
                }

                // 5. 板厚 (X ≈ 0.140, Y ≈ 0.196, ví dụ: "2t" hoặc "1.6t")
                if (raw.Contains("\"板厚\"") || raw.Contains("'板厚'") ||
                    (note.Y >= 0.190 && note.X >= 0.130 && note.X <= 0.155 && Regex.IsMatch(disp, @"^\d+(\.\d+)?t?$", RegexOptions.IgnoreCase)))
                {
                    if (string.IsNullOrWhiteSpace(data.Thickness))
                    {
                        data.Thickness = disp;
                        SaveDrawingValueLocation(data, "板厚", note);
                    }
                }

                // 6. 手配番号 / No. (X ≈ 0.277, Y ≈ 0.197, ví dụ: "8198")
                if (raw.Contains("\"手配番号\"") || (note.Y >= 0.190 && note.X >= 0.260 && note.X <= 0.290 && Regex.IsMatch(disp, @"^\d+$")))
                {
                    if (string.IsNullOrWhiteSpace(data.TehaiNo))
                    {
                        data.TehaiNo = disp;
                        SaveDrawingValueLocation(data, "手配番号", note);
                    }
                }

                // 7. 仕上げ (X ≈ 0.110, Y ≈ 0.187, ví dụ: "粉体塗装")
                if (raw.Contains("\"仕上げ\"") || (note.Y >= 0.180 && note.Y <= 0.190 && note.X >= 0.095 && note.X <= 0.125))
                {
                    if (string.IsNullOrWhiteSpace(data.Finish))
                    {
                        data.Finish = disp;
                        SaveDrawingValueLocation(data, "仕上げ", note);
                    }
                }
            }

            // Printed labels identify manually edited values after their
            // property links have been removed. An empty/ambiguous labeled cell
            // must remain empty, even if another linked note/model has a value.
            ApplyDisplayedTitleRow(data, notes, "品名");
            ApplyDisplayedTitleRow(data, notes, "現場名");
            ApplyDisplayedTitleRow(data, notes, "工事番号", "工事No.");
            ApplyDisplayedTitleRow(data, notes, "材質");
            ApplyDisplayedTitleRow(data, notes, "板厚");
            ApplyDisplayedTitleRow(data, notes, "仕上げ", "仕上");
            ApplyDisplayedTitleRow(data, notes, "手配番号", "No.");

            // Không fallback từ 3D để lấp Drawing Value còn thiếu.
            // Drawing Value phải thật sự đến từ Note/Table nằm trong khung bản vẽ.
            // Nếu không tìm thấy trong khung, field giữ trống để checker báo Warning/NG đúng bản chất.

            return data;
        }

        private static bool TryReadPartFileNameCaption(string text, out string value)
        {
            text = text ?? "";
            int separator = text.IndexOfAny(new[] { ':', '：', '\r', '\n' });
            string label = NormalizeTitleLabel(separator < 0 ? text : text.Substring(0, separator));
            value = separator < 0 ? "" : text.Substring(separator + 1).Trim();
            return label == "PART-ファイル名" || label == "PARTファイル名" || label == "部品ファイル名";
        }

        private static bool IsLinkedPartFileName(NoteDiagnosticInfo note)
        {
            Match property = Regex.Match(note.RawText ?? "",
                @"^\s*\$PRP(?:SHEET|MODEL|VIEW)?\s*:\s*""([^""]+)""\s*$", RegexOptions.IgnoreCase);
            if (!property.Success) return false;

            string name = NormalizeTitleLabel(property.Groups[1].Value);
            int qualifier = name.IndexOf('(');
            if (qualifier >= 0) name = name.Substring(0, qualifier);
            return name == "SW-FILENAME" || name == "SW-ファイル名";
        }

        private static void ApplyDisplayedPartFileName(DrawingDisplayedData data, List<NoteDiagnosticInfo> notes)
        {
            var footer = notes.Where(note => !note.IsHidden && note.HasPosition && note.Y <= 0.020).ToList();
            var captions = footer.Where(note => TryReadPartFileNameCaption(note.DisplayedText, out _) ||
                TryReadPartFileNameCaption(note.RawText, out _)).ToList();

            NoteDiagnosticInfo source = null;
            string displayed = "";
            if (captions.Count == 1)
            {
                NoteDiagnosticInfo caption = captions[0];
                source = caption;
                if (!TryReadPartFileNameCaption(caption.DisplayedText, out displayed))
                    displayed = (caption.DisplayedText ?? "").Trim();

                if (displayed.Length == 0 && !ContainsTablePropertyExpression(caption.RawText))
                {
                    // Some sheet formats keep the caption and the value in separate notes on one row.
                    var neighbors = footer.Where(note => note.X > caption.X + 0.003 &&
                        Math.Abs(note.Y - caption.Y) <= 0.0025 &&
                        string.Equals(note.ViewName, caption.ViewName, StringComparison.OrdinalIgnoreCase)).ToList();
                    var linked = neighbors.Where(IsLinkedPartFileName).ToList();
                    var values = linked.Count > 0 ? linked : neighbors.Where(note =>
                        !string.IsNullOrWhiteSpace(note.DisplayedText) &&
                        !note.DisplayedText.TrimStart().StartsWith("※", StringComparison.Ordinal) &&
                        !note.DisplayedText.Contains("/") &&
                        !IsPrintedTitleLabel(note.DisplayedText) &&
                        !ContainsTablePropertyExpression(note.RawText) &&
                        !ContainsTablePropertyExpression(note.DisplayedText)).ToList();
                    if (values.Count == 1)
                    {
                        source = values[0];
                        displayed = (source.DisplayedText ?? "").Trim();
                    }
                }
            }
            else if (captions.Count == 0)
            {
                var linked = footer.Where(IsLinkedPartFileName).ToList();
                if (linked.Count == 1)
                {
                    source = linked[0];
                    displayed = (source.DisplayedText ?? "").Trim();
                }
            }

            data.PartFileName = ContainsTablePropertyExpression(displayed) ? "" : PartFileNameStem(displayed);
            if (source != null) SaveDrawingValueLocation(data, "部品ファイル名", source);
            LogDebug($"[DRAWING TITLE ROW] field=Part-ファイル名 displayed=\"{data.PartFileName}\" labels={captions.Count} source={(source?.Source ?? "DRAWING_DISPLAY_UNAVAILABLE")}");
        }

        private static string PartFileNameStem(string text)
        {
            string value = (text ?? "").Trim();
            const string extension = ".SLDPRT";
            return value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? value.Substring(0, value.Length - extension.Length)
                : value;
        }

        private static string NormalizeTitleLabel(string text)
        {
            return Regex.Replace(NormalizeText(text).Normalize(NormalizationForm.FormKC), @"[\s:：.．]", "")
                .ToUpperInvariant();
        }

        private static bool IsPrintedTitleLabel(string text)
        {
            switch (NormalizeTitleLabel(text))
            {
                case "品名": case "現場名": case "工事番号": case "工事NO":
                case "材質": case "板厚": case "仕上げ": case "仕上":
                case "手配番号": case "NO": case "発行": case "図番": case "印部":
                    return true;
                default: return false;
            }
        }

        private static void ApplyDisplayedTitleRow(DrawingDisplayedData data, List<NoteDiagnosticInfo> notes,
            string fieldName, params string[] aliases)
        {
            var names = new HashSet<string>(new[] { fieldName }.Concat(aliases).Select(NormalizeTitleLabel));
            var visible = notes.Where(n => n != null && !n.IsHidden && n.HasPosition).ToList();
            var labels = visible.Where(n => names.Contains(NormalizeTitleLabel(n.DisplayedText))).ToList();
            if (labels.Count == 0) return;
            NoteDiagnosticInfo value = null;
            NoteDiagnosticInfo anchor = labels.Count == 1 ? labels[0] : null;
            var linked = visible.Where(n => (anchor == null ||
                n.X > anchor.X && Math.Abs(n.Y - anchor.Y) <= 0.012) && Regex.Matches(n.RawText ?? "",
                @"\$PRP(?:SHEET|MODEL|VIEW)?\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase)
                .Cast<Match>().Any(m => names.Contains(NormalizeTitleLabel(m.Groups[1].Value)))).ToList();
            if (linked.Count == 1)
            {
                // Read the note's displayed text, never resolve the expression
                // through a model property. Existing title layouts can have
                // different text anchors or more than one material-row note.
                if (!ContainsTablePropertyExpression(linked[0].DisplayedText)) value = linked[0];
            }
            else if (linked.Count == 0 && labels.Count == 1)
            {
                NoteDiagnosticInfo label = labels[0];
                var sameView = visible.Where(n => string.Equals(n.ViewName, label.ViewName, StringComparison.OrdinalIgnoreCase)).ToList();
                double rowBand = 0.0025;
                foreach (NoteDiagnosticInfo other in sameView.Where(n => n != label && IsPrintedTitleLabel(n.DisplayedText)
                    && Math.Abs(n.X - label.X) < 0.003 && Math.Abs(n.Y - label.Y) > 0.001))
                    rowBand = Math.Min(rowBand, Math.Abs(other.Y - label.Y) * 0.45);
                double right = sameView.Where(n => IsPrintedTitleLabel(n.DisplayedText)
                    && n.X > label.X + 0.003 && Math.Abs(n.Y - label.Y) <= rowBand)
                    .Select(n => n.X).DefaultIfEmpty(double.MaxValue).Min();
                var candidates = sameView.Where(n => n.X > label.X + 0.003 && n.X < right - DrawingFrameEpsilon
                    && Math.Abs(n.Y - label.Y) <= rowBand && !string.IsNullOrWhiteSpace(n.DisplayedText)
                    && !IsPrintedTitleLabel(n.DisplayedText) && !ContainsTablePropertyExpression(n.DisplayedText)).ToList();
                if (fieldName == "材質" && candidates.Count == 2)
                {
                    // This title format prints material then thickness in the
                    // same labeled row. Preserve both displayed notes by column.
                    value = candidates.OrderBy(n => n.X).First();
                    NoteDiagnosticInfo thickness = candidates.OrderBy(n => n.X).Last();
                    data.Thickness = (thickness.DisplayedText ?? "").Trim();
                    SaveDrawingValueLocation(data, "板厚", thickness);
                }
                else if (candidates.Count == 1)
                {
                    if (fieldName == "材質" && Regex.IsMatch(candidates[0].DisplayedText,
                        @"\d+(?:[.,]\d+)?\s*t\s*$", RegexOptions.IgnoreCase))
                    {
                        data.Thickness = candidates[0].DisplayedText.Trim();
                        SaveDrawingValueLocation(data, "板厚", candidates[0]);
                    }
                    else value = candidates[0];
                }
            }
            string displayed = value == null ? "" : (value.DisplayedText ?? "").Trim();
            switch (fieldName)
            {
                case "品名": data.ProductName = displayed; break;
                case "現場名": data.SiteName = displayed; break;
                case "工事番号": data.JobNo = displayed; break;
                case "材質": data.Material = displayed; break;
                case "板厚": data.Thickness = displayed; break;
                case "仕上げ": data.Finish = displayed; break;
                case "手配番号": data.TehaiNo = displayed; break;
            }
            data.ValueLocations.Remove(fieldName);
            if (value != null) SaveDrawingValueLocation(data, fieldName, value);
            LogDebug($"[DRAWING TITLE ROW] field={fieldName} displayed=\"{displayed}\" labels={labels.Count} source={(value?.Source ?? "DRAWING_DISPLAY_UNAVAILABLE")}");
        }

        private sealed class PartGobanQuantityEntry
        {
            public string Goban { get; set; } = "";
            public string Quantity { get; set; } = "";
            // Text đúng như Drawing hiển thị. Với TYPE B, ví dụ "P2 : 100"
            // phải được giữ nguyên thay vì chỉ xuất phần mã "P2".
            public string DisplayText { get; set; } = "";
            public TableDiagnosticInfo Table { get; set; }
            public TableCellDiagnosticInfo GobanCell { get; set; }
            public TableCellDiagnosticInfo QuantityCell { get; set; }
        }

        private void ApplyPartGobanQuantityTableData(
            DrawingDisplayedData data,
            List<TableDiagnosticInfo> tables)
        {
            if (data == null || tables == null || tables.Count == 0)
                return;

            List<PartGobanQuantityEntry> entries =
                ReadPartGobanQuantityEntries(tables);

            if (entries.Count == 0)
            {
                // Log the actual source-side evidence, never substitute BOM's
                // expected value for a Drawing value.
                foreach (TableDiagnosticInfo tab in tables)
                {
                    if (tab == null) continue;
                    foreach (TableCellDiagnosticInfo cell in tab.Cells)
                    {
                        if (cell == null) continue;
                        string displayed = CleanTableCellText(cell.DisplayedText);
                        string raw = CleanTableCellText(cell.RawText);
                        if (displayed.Contains("合番") || displayed.Contains("単品搬入") ||
                            raw.Contains("合番") || raw.Contains("単品搬入"))
                            LogDebug("[GOBAN SOURCE DIAG] table=" + tab.Index +
                                " r=" + cell.Row + " c=" + cell.Column +
                                " source=" + cell.ValueSource +
                                " shown=\"" + displayed + "\" raw=\"" + raw + "\"");
                    }
                }
                LogDebug("[GOBAN SOURCE MISSING] all candidate tables scanned; " +
                    "no verified 合番 value from Drawing. Keep Warning.");
                return;
            }

            // Hợp nhất 合番 theo đúng thứ tự xuất hiện, KHÔNG làm mất 数量 đi kèm.
            // Ví dụ:
            //   TYPE A: G-5B | 1 ; M-5B | 1  ->  "G-5B : 1 / M-5B : 1"
            //   TYPE B: 合番 | P2 : 100         ->  "P2 : 100"
            // 数量 ở đây chỉ là phần của chuỗi 合番; 数量 chính của COMPONENT vẫn
            // được so sánh riêng Drawing ↔ 3D Custom Property.
            List<string> gobanDisplays = new List<string>();
            HashSet<string> seenGobanPairs =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            double quantityTotal = 0.0;
            bool hasNumericQuantity = false;
            bool allQuantitiesNumeric = true;

            foreach (PartGobanQuantityEntry entry in entries)
            {
                if (entry == null)
                    continue;

                string goban = CleanTableCellText(entry.Goban);
                string qtyText = CleanTableCellText(entry.Quantity);

                if (!string.IsNullOrWhiteSpace(goban))
                {
                    string pairKey =
                        NormalizeGobanToken(goban) + "|" + NormalizeQuantityToken(qtyText);

                    if (seenGobanPairs.Add(pairKey))
                    {
                        string display = CleanTableCellText(entry.DisplayText);
                        if (string.IsNullOrWhiteSpace(display))
                        {
                            display = string.IsNullOrWhiteSpace(qtyText)
                                ? goban
                                : goban + " : " + qtyText.Replace("枚", "").Trim();
                        }

                        gobanDisplays.Add(display);
                    }
                }

                double qty;
                if (TryParseQuantityNumber(qtyText, out qty))
                {
                    quantityTotal += qty;
                    hasNumericQuantity = true;
                }
                else if (!string.IsNullOrWhiteSpace(qtyText))
                {
                    allQuantitiesNumeric = false;
                }

                LogDebug(
                    $"[PART GOBAN TABLE] table={entry.Table?.Index ?? -1} " +
                    $"display=\"{entry.DisplayText}\" goban=\"{entry.Goban}\" qty=\"{entry.Quantity}\" " +
                    $"gobanRow={entry.GobanCell?.Row ?? -1} gobanCol={entry.GobanCell?.Column ?? -1} " +
                    $"qtyRow={entry.QuantityCell?.Row ?? -1} qtyCol={entry.QuantityCell?.Column ?? -1}");
            }

            if (gobanDisplays.Count > 0)
            {
                data.Goban = string.Join(" / ", gobanDisplays);
                LogDebug($"[PART GOBAN DISPLAY] drawing=\"{data.Goban}\"");

                PartGobanQuantityEntry firstGobanEntry =
                    entries.Find(e =>
                        e != null &&
                        e.GobanCell != null &&
                        !string.IsNullOrWhiteSpace(e.Goban));

                if (firstGobanEntry != null)
                {
                    SaveDrawingTableValueLocation(
                        data,
                        "合番",
                        firstGobanEntry.Table,
                        firstGobanEntry.GobanCell);
                }
            }

            // 数量 ở bảng 合番 chỉ là thông tin phụ của 合番, KHÔNG phải nguồn
            // so sánh 数量 của COMPONENT. Giữ lại debug để chẩn đoán nhưng không
            // ghi đè data.Quantity/data.QuantitySource/data.ValueLocations["数量"].
            if (hasNumericQuantity && allQuantitiesNumeric)
            {
                LogDebug(
                    $"[PART GOBAN TABLE INFO] goban=\"{data.Goban}\" " +
                    $"parsedQtyTotal=\"{FormatQuantityNumber(quantityTotal)}\" " +
                    $"drawingTitleQty=\"{data.Quantity}\" entries={entries.Count}");
            }
        }

        // Display-only contract:
        // The Drawing column must be sourced from displayed text returned by
        // the Drawing table API. A raw $PRPSHEET expression is NOT displayed
        // text and must NEVER be expanded from a model or BOM as a substitute.
        private static void MarkUnavailableGobanDisplay(
            DrawingDisplayedData data, List<TableDiagnosticInfo> tables)
        {
            if (data == null || tables == null) return;
            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.Cells == null) continue;
                foreach (TableCellDiagnosticInfo label in table.Cells)
                {
                    if (label == null ||
                        !string.Equals(CleanTableCellText(label.DisplayedText),
                            "合番", StringComparison.Ordinal))
                        continue;

                    TableCellDiagnosticInfo cell =
                        FindTableCell(table, label.Row, label.Column + 1);
                    if (cell == null) continue;

                    // DisplayedText was already computed from DisplayedText2,
                    // DisplayedText2(includeHidden), and legacy DisplayedText.
                    // Never read RawText as an actual displayed value.
                    if (!string.IsNullOrWhiteSpace(cell.DisplayedText) &&
                        !ContainsTablePropertyExpression(cell.DisplayedText))
                        continue;

                    string raw = cell.RawText ?? "";
                    if (!Regex.IsMatch(raw,
                        @"^\s*\$PRPSHEET\s*:\s*[""“”]?合番[""“”]?\s*$",
                        RegexOptions.IgnoreCase))
                        continue;
                    data.GobanDisplayUnavailable = true;
                    LogDebug("[GOBAN DISPLAY UNAVAILABLE] table=" + table.Index +
                        " row=" + cell.Row + " col=" + cell.Column +
                        " source=" + cell.ValueSource +
                        " displayedText2=\"" + (cell.ApiDisplayedText ?? "") +
                        "\" displayedText2Hidden=\"" +
                        (cell.ApiDisplayedTextWithHidden ?? "") +
                        "\" rawExpressionPresent=True modelFallback=DISABLED");
                    return;
                }
            }
        }

        // Protect the compact, linked title-block template: exactly
        // one row and two cells [合番 | $PRPSHEET:"合番"].
        // Do NOT impose this rule on multi-row 合番/数量 layouts.
        private static void AuditCompactGobanTemplateLink(
            DrawingDisplayedData data, List<TableDiagnosticInfo> tables)
        {
            if (data == null || tables == null) return;
            List<TableDiagnosticInfo> matches = new List<TableDiagnosticInfo>();
            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.RowCount != 1 || table.ColumnCount != 2)
                    continue;
                TableCellDiagnosticInfo label = FindTableCell(table, 0, 0);
                if (label != null &&
                    string.Equals(CleanTableCellText(label.DisplayedText),
                        "合番", StringComparison.Ordinal))
                    matches.Add(table);
            }

            if (matches.Count == 0)
            {
                LogDebug("[GOBAN LINK AUDIT] status=NOT_APPLICABLE " +
                    "reason=NO_COMPACT_1X2_GOBAN_TEMPLATE");
                return;
            }
            if (matches.Count != 1)
            {
                data.GobanLinkAuditState = DrawingGobanLinkAuditState.Ambiguous;
                LogDebug("[GOBAN LINK AUDIT] status=AMBIGUOUS " +
                    "reason=MULTIPLE_COMPACT_GOBAN_TABLES count=" + matches.Count);
                return;
            }

            TableDiagnosticInfo target = matches[0];
            data.GobanLinkTableIndex = target.Index;
            TableCellDiagnosticInfo value = FindTableCell(target, 0, 1);
            if (value == null || !value.RawTextReadSucceeded)
            {
                data.GobanLinkAuditState = DrawingGobanLinkAuditState.Unavailable;
                LogDebug("[GOBAN LINK AUDIT] status=UNAVAILABLE table=" +
                    target.Index + " reason=RAW_CELL_API_UNAVAILABLE");
                return;
            }

            data.GobanLinkRawExpression = value.RawText ?? "";
            const string expected = "$PRPSHEET:\"合番\"";
            data.GobanLinkAuditState = EvaluateGobanLink(
                data.GobanLinkRawExpression, value.RawTextReadSucceeded);

            LogDebug("[GOBAN LINK AUDIT] status=" +
                data.GobanLinkAuditState + " table=" + target.Index +
                " raw=\"" + data.GobanLinkRawExpression + "\" expected=\"" +
                expected + "\" displayed=\"" + (value.DisplayedText ?? "") + "\"");
        }

        private static void ApplyGobanTemplateLinkAudit(
            DrawingBomFieldResult result, DrawingDisplayedData data,
            bool emitDiagnosticLog = true)
        {
            if (result == null || data == null) return;
            if (data.GobanLinkAuditState == DrawingGobanLinkAuditState.Invalid)
            {
                // A lost/wrong formula is NG even if the displayed text equals BOM.
                result.Status = DrawingBomCheckStatus.NG;
                result.Source = "DRAWING_GOBAN_LINK_INVALID";
                result.Message =
                    "Ô 合番 mất/sai liên kết bắt buộc $PRPSHEET:\"合番\". Raw=\"" +
                    data.GobanLinkRawExpression + "\". " +
                    "Giá trị hiển thị trùng BOM cũng không được coi là OK.";
                if (emitDiagnosticLog)
                    LogDebug("[GOBAN LINK NG] table=" + data.GobanLinkTableIndex +
                        " raw=\"" + data.GobanLinkRawExpression + "\"");
            }
            else if (data.GobanLinkAuditState == DrawingGobanLinkAuditState.Unavailable ||
                     data.GobanLinkAuditState == DrawingGobanLinkAuditState.Ambiguous)
            {
                // Missing COM evidence cannot be equated with a broken link.
                if (result.Status == DrawingBomCheckStatus.OK)
                    result.Status = DrawingBomCheckStatus.Warning;
                result.Message = (result.Message ?? "") +
                    " | Chưa xác minh được link ô 合番 (" +
                    data.GobanLinkAuditState + ").";
                if (result.Status != DrawingBomCheckStatus.NG)
                    result.Source = "DRAWING_GOBAN_LINK_UNVERIFIED";
            }
        }

        private static void AddGobanPropertyLinkReportRow(
            DrawingCheckItemResult item,
            DrawingDisplayedData drawingData,
            DrawingBomFieldResult comparison,
            DataGridViewRow bomRow,
            ModelDoc2 referencedModel,
            string referencedConfiguration,
            string sheetName,
            DrawingDoc drawing,
            Sheet sheet)
        {
            if (item == null || drawingData == null ||
                drawingData.GobanLinkAuditState == DrawingGobanLinkAuditState.NotApplicable)
                return;

            // 1. Đọc giá trị Property từ Model/Config đã xác minh
            string propValue;
            string propSource;
            bool gotProperty = TryGetVerifiedSheetGobanProperty(
                drawing, sheet, sheetName, referencedModel, referencedConfiguration,
                item.PartPath, out propValue, out propSource);

            // 2. Đọc giá trị BOM nếu có
            string bomDirect;
            bool hasBomValue = TryReadBomGobanColumn(bomRow, out bomDirect);

            // 3. Tổng hợp kết quả mà KHÔNG gọi lại retry DisplayedText
            PopulateGobanPropertyLinkReportRow(
                item, drawingData, comparison,
                gotProperty, propValue, propSource,
                hasBomValue, bomDirect);
        }

        internal static void PopulateGobanPropertyLinkReportRow(
            DrawingCheckItemResult item,
            DrawingDisplayedData drawingData,
            DrawingBomFieldResult comparison,
            bool gotProperty,
            string propValue,
            string propSource,
            bool hasBomValue,
            string bomDirect)
        {
            if (item == null || drawingData == null ||
                drawingData.GobanLinkAuditState == DrawingGobanLinkAuditState.NotApplicable)
                return;

            var row = new DrawingPropertyLinkReportRow
            {
                FieldName = "合番",
                DrawingRaw = drawingData.GobanLinkAuditState == DrawingGobanLinkAuditState.Unavailable
                    ? "(Không đọc được công thức ô Drawing)" : (drawingData.GobanLinkRawExpression ?? "")
            };

            row.PropertyValue = gotProperty ? propValue : "(Chưa xác minh được Property)";
            row.BomValue = hasBomValue ? bomDirect : "(BOM không có cột 合番 riêng)";

            // Chỉ sử dụng chữ đọc trực tiếp đã có từ lần quét bảng, không retry Hidden/Visible/Activate/Redraw.
            bool directDisplayRead = !drawingData.GobanDisplayUnavailable && !string.IsNullOrWhiteSpace(drawingData.Goban);
            bool priorConfirmedDisplayNg = directDisplayRead &&
                comparison != null &&
                comparison.Status == DrawingBomCheckStatus.NG &&
                !string.Equals(comparison.Source, "DRAWING_GOBAN_LINK_INVALID", StringComparison.OrdinalIgnoreCase);

            // 4. Đánh giá trạng thái Link Integrity (Công thức + Model/Config tham chiếu)
            if (drawingData.GobanLinkAuditState == DrawingGobanLinkAuditState.Invalid)
            {
                row.LinkStatus = DrawingBomCheckStatus.NG;
            }
            else if (drawingData.GobanLinkAuditState == DrawingGobanLinkAuditState.Valid)
            {
                row.LinkStatus = gotProperty ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.Warning;
            }
            else
            {
                row.LinkStatus = DrawingBomCheckStatus.Warning;
            }

            // 5. Đánh giá trạng thái Display Verification
            if (directDisplayRead)
            {
                string actualDisplayed = drawingData.Goban ?? "";
                row.DisplayOrReferenceValue = actualDisplayed;
                row.DisplayOrReferenceSource = "DRAWING_DISPLAY_VERIFIED";
                if (gotProperty)
                {
                    bool displayMatch = string.Equals(
                        NormalizeText(actualDisplayed), NormalizeText(propValue),
                        StringComparison.OrdinalIgnoreCase);
                    row.DisplayStatus = (displayMatch && !priorConfirmedDisplayNg)
                        ? DrawingBomCheckStatus.OK
                        : DrawingBomCheckStatus.NG;
                }
                else
                {
                    row.DisplayStatus = priorConfirmedDisplayNg
                        ? DrawingBomCheckStatus.NG
                        : DrawingBomCheckStatus.Warning;
                }
            }
            else
            {
                // Chưa xác minh trực tiếp chữ hiển thị trên Drawing trong chế độ Silent
                row.DisplayStatus = DrawingBomCheckStatus.Warning;
                if (row.LinkStatus == DrawingBomCheckStatus.OK && gotProperty)
                {
                    row.DisplayOrReferenceValue = propValue;
                    row.DisplayOrReferenceSource = "PROPERTY_RESOLVED_REFERENCE_ONLY";
                }
                else if (row.LinkStatus == DrawingBomCheckStatus.NG)
                {
                    row.DisplayOrReferenceValue = !string.IsNullOrWhiteSpace(drawingData.GobanLinkRawExpression)
                        ? drawingData.GobanLinkRawExpression : "(Chữ nhập tay)";
                    row.DisplayOrReferenceSource = "DRAWING_RAW_LINK";
                }
                else
                {
                    row.DisplayOrReferenceValue = "(Chưa xác minh)";
                    row.DisplayOrReferenceSource = "DRAWING_DISPLAY_UNAVAILABLE";
                }
            }

            // 6. Đánh giá Property ↔ BOM
            if (hasBomValue && !string.IsNullOrWhiteSpace(bomDirect))
            {
                if (gotProperty)
                {
                    row.PropertyStatus = string.Equals(
                        NormalizeText(propValue), NormalizeText(bomDirect),
                        StringComparison.OrdinalIgnoreCase)
                        ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.NG;
                }
                else
                {
                    row.PropertyStatus = DrawingBomCheckStatus.Warning;
                }
            }
            else
            {
                row.PropertyStatus = DrawingBomCheckStatus.NotApplicable;
            }

            // 7. Đồng bộ kết quả vào field so sánh chính theo đúng thứ tự ưu tiên:
            // Confirmed NG > Unverified required check (Warning) > Verified OK
            if (comparison != null)
            {
                if (row.LinkStatus == DrawingBomCheckStatus.NG)
                {
                    comparison.Status = DrawingBomCheckStatus.NG;
                    comparison.DrawingValue = row.DisplayOrReferenceValue;
                    comparison.Source = "DRAWING_RAW_LINK";
                    comparison.Message = "Phát hiện ô 合番 đã bị sửa hoặc nhập tay chữ cố định (" +
                        (drawingData.GobanLinkRawExpression ?? "") +
                        "), làm mất công thức liên kết bắt buộc $PRPSHEET:\"合番\". " +
                        "Dù giá trị chữ trùng với Property hoặc BOM vẫn được tính là NG.";
                    LogDebug("[GOBAN LINK NG] component=" + (item.Component ?? "") + " raw=\"" + drawingData.GobanLinkRawExpression + "\"");
                }
                else if (row.DisplayStatus == DrawingBomCheckStatus.NG)
                {
                    comparison.Status = DrawingBomCheckStatus.NG;
                    comparison.DrawingValue = row.DisplayOrReferenceValue;
                    comparison.Source = "DRAWING_DISPLAY_VERIFIED";
                    comparison.Message = "Chữ hiển thị đọc trực tiếp trên Drawing (" + row.DisplayOrReferenceValue +
                        ") không khớp với giá trị Property của Part tham chiếu (" + propValue + ").";
                    LogDebug("[GOBAN DISPLAY NG] component=" + (item.Component ?? "") + " display=\"" + row.DisplayOrReferenceValue + "\" prop=\"" + propValue + "\"");
                }
                else if (row.PropertyStatus == DrawingBomCheckStatus.NG)
                {
                    comparison.Status = DrawingBomCheckStatus.NG;
                    comparison.DrawingValue = propValue;
                    comparison.Source = "PROPERTY_BOM_MISMATCH";
                    comparison.Message = "Giá trị Property 合番 của Part tham chiếu (" + propValue + ") không khớp với dòng BOM (" + bomDirect + ").";
                }
                else if (row.LinkStatus == DrawingBomCheckStatus.OK && gotProperty)
                {
                    comparison.Status = DrawingBomCheckStatus.OK;
                    if (row.DisplayStatus == DrawingBomCheckStatus.OK)
                    {
                        comparison.DrawingValue = row.DisplayOrReferenceValue;
                        comparison.Source = "DRAWING_DISPLAY_VERIFIED";
                        comparison.Message = "Liên kết 合番 hợp lệ. Đã xác minh trực tiếp chữ hiển thị trên Drawing (" +
                            row.DisplayOrReferenceValue + ") trùng khớp với Property của Part tham chiếu.";
                        LogDebug("[GOBAN FULL OK] component=" + (item.Component ?? "") + " display=\"" + row.DisplayOrReferenceValue + "\" prop=\"" + propValue + "\"");
                    }
                    else
                    {
                        comparison.DrawingValue = propValue;
                        comparison.Source = "PROPERTY_RESOLVED_REFERENCE_ONLY";
                        comparison.Message = "Liên kết 合番 hợp lệ. Đã đọc giá trị " + propValue +
                            " từ Property của Part tham chiếu. Chưa xác minh trực tiếp chữ hiển thị trên Drawing do giới hạn đọc dữ liệu trong chế độ Silent.";
                        LogDebug("[GOBAN LINK INTEGRITY OK] component=" + (item.Component ?? "") + " property=\"" + propValue + "\" source=" + propSource + " status=OK");
                    }
                }
                else
                {
                    comparison.Status = DrawingBomCheckStatus.Warning;
                    comparison.DrawingValue = "(Chưa xác minh)";
                    comparison.Source = "DRAWING_GOBAN_LINK_UNVERIFIED";
                    comparison.Message = DescribeUnverifiedGobanReason(drawingData.GobanLinkAuditState, propSource);
                }
            }

            // 8. Tạo ghi chú chi tiết bằng ngôn ngữ dễ hiểu cho người dùng
            var readable = new List<string>();
            if (row.LinkStatus == DrawingBomCheckStatus.OK)
                readable.Add("Liên kết 合番 hợp lệ ($PRPSHEET:\"合番\"), đã đọc giá trị " + propValue + " từ Property của Part tham chiếu.");
            else if (row.LinkStatus == DrawingBomCheckStatus.NG)
                readable.Add("Liên kết 合番 bị lỗi hoặc đã nhập tay chữ cố định. Bắt buộc dùng công thức $PRPSHEET:\"合番\".");
            else
                readable.Add(DescribeUnverifiedGobanReason(drawingData.GobanLinkAuditState, propSource));

            if (!hasBomValue)
                readable.Add("BOM không có cột 合番 riêng nên không áp dụng đối chiếu trực tiếp với BOM.");
            else if (row.PropertyStatus == DrawingBomCheckStatus.NG)
                readable.Add("Giá trị Property của Part không khớp với cột 合番 trong BOM.");
            else if (row.PropertyStatus == DrawingBomCheckStatus.OK)
                readable.Add("Giá trị Property của Part trùng khớp với cột 合番 trong BOM.");

            if (row.DisplayStatus == DrawingBomCheckStatus.NG)
                readable.Add("Chữ hiển thị đọc trực tiếp trên Drawing không khớp với Property.");
            else if (row.DisplayStatus == DrawingBomCheckStatus.OK)
                readable.Add("Đã xác minh trực tiếp chữ hiển thị trên Drawing trùng khớp với Property.");
            else if (row.DisplayOrReferenceSource == "PROPERTY_RESOLVED_REFERENCE_ONLY")
                readable.Add("Chưa xác minh trực tiếp chữ hiển thị trên Drawing do giới hạn đọc dữ liệu trong chế độ Silent.");
            else
                readable.Add("Chưa xác minh được chữ hiển thị trên Drawing.");

            row.Note = string.Join(" ", readable);

            item.PropertyLinkRows.Add(row);
            LogDebug("[GOBAN REPORT ROW] link=" + row.LinkStatus +
                " property=" + row.PropertyStatus + " display=" + row.DisplayStatus +
                " source=" + propSource + " raw=\"" + row.DrawingRaw + "\"");
        }

        private static string DescribeUnverifiedGobanReason(
            DrawingGobanLinkAuditState linkState,
            string propSource)
        {
            if (linkState == DrawingGobanLinkAuditState.Unavailable)
                return "Chưa đọc được công thức gốc trong ô 合番 từ bảng trên Drawing.";
            if (linkState == DrawingGobanLinkAuditState.Ambiguous)
                return "Có nhiều hơn một bảng 合番 trên cùng Sheet nên chưa thể xác định duy nhất ô cần kiểm tra.";

            switch ((propSource ?? "").Trim().ToUpperInvariant())
            {
                case "CUSTOM_PROPERTY_VIEW_UNSPECIFIED":
                case "CUSTOM_PROPERTY_VIEW_API_ERROR":
                    return "Chưa xác định được thiết lập Custom Property View trên Sheet Drawing.";
                case "DEFAULT_VIEW_NOT_FOUND":
                case "EXPLICIT_VIEW_NOT_FOUND":
                case "SHEET_VIEW_NOT_FOUND":
                case "VIEW_SHEET_UNVERIFIED":
                case "SHEET_CONTEXT_MISMATCH":
                    return "Không tìm thấy Drawing View nguồn hợp lệ trên Sheet để đọc Property 合番.";
                case "REFERENCED_MODEL_NOT_LOADED":
                case "REFERENCED_MODEL_API_ERROR":
                    return "Drawing View nguồn chưa tải được Model 3D tham chiếu để đọc Property 合番.";
                case "PROPERTY_SOURCE_MODEL_MISMATCH":
                    return "Model 3D gắn với Drawing View nguồn không khớp với chi tiết đang kiểm tra trong BOM.";
                case "VIEW_CONFIGURATION_UNKNOWN":
                case "VIEW_CONFIGURATION_API_ERROR":
                    return "Chưa xác định được Configuration tham chiếu của Drawing View nguồn.";
                case "PROPERTY_NOT_RESOLVED":
                case "PROPERTY_GET6_API_ERROR":
                    return "Không tìm thấy hoặc chưa đọc được giá trị Custom Property '合番' trong Part tham chiếu.";
                default:
                    return "Chưa xác minh được đầy đủ Model hoặc Configuration tham chiếu của ô 合番 trên Sheet.";
            }
        }

        private static bool TryReadBomGobanColumn(DataGridViewRow row, out string value)
        {
            value = "";
            if (row == null || row.DataGridView == null) return false;
            var columnHeaders = new List<string>();
            for (int c = 0; c < row.DataGridView.Columns.Count; c++)
            {
                string header = row.DataGridView.Columns[c].HeaderText ?? "";
                columnHeaders.Add($"[{c}]=\"{header}\"");
                if (!string.Equals(NormalizeText(header),
                    "合番", StringComparison.Ordinal)) continue;
                value = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                return true;
            }
            LogDebug("[GOBAN BOM DIAG] row=" + row.Index + " columnsCount=" +
                row.DataGridView.Columns.Count + " headers: " + string.Join(", ", columnHeaders) +
                " -> No column matched '合番'");
            return false;
        }

        // SOLIDWORKS may localize the Sheet Properties "Default" choice.
        // FormKC converts half-width Japanese Katakana (ﾃﾞﾌｫﾙﾄ) to デフォルト.
        // Do not treat unrelated Drawing View names as default.
        private static bool IsDefaultPropertyViewName(string propertyView)
        {
            if (string.IsNullOrWhiteSpace(propertyView))
                return false;

            string normalized = propertyView.Trim()
                .Normalize(System.Text.NormalizationForm.FormKC);
            return string.Equals(normalized, "Default",
                       StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "デフォルト",
                       StringComparison.Ordinal);
        }

        private static bool TryLocateGobanPropertyView(
            DrawingDoc drawing,
            Sheet intendedSheet,
            string intendedSheetName,
            string propertyView,
            out SolidWorks.Interop.sldworks.View selected,
            out string reason)
        {
            selected = null;
            reason = "VIEW_SOURCE_UNVERIFIED";
            if (drawing == null || intendedSheet == null)
            {
                reason = "DRAWING_OR_SHEET_NULL";
                return false;
            }

            string intendedName, currentName;
            try
            {
                intendedName = (intendedSheet.GetName() ?? "").Trim();
                Sheet activeSheet = drawing.GetCurrentSheet() as Sheet;
                currentName = activeSheet == null ? "" : (activeSheet.GetName() ?? "").Trim();
            }
            catch
            {
                reason = "SHEET_NAME_API_ERROR";
                return false;
            }
            if (intendedName.Length == 0 || currentName.Length == 0 ||
                !string.Equals(intendedName, currentName,
                    StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(intendedSheetName) &&
                 !string.Equals(intendedName, intendedSheetName.Trim(),
                     StringComparison.OrdinalIgnoreCase)))
            {
                reason = "SHEET_CONTEXT_MISMATCH";
                return false;
            }

            bool isDefault = IsDefaultPropertyViewName(propertyView);
            string normalizedPropertyView = (propertyView ?? "").Trim()
                .Normalize(System.Text.NormalizationForm.FormKC);
            LogDebug("[GOBAN DEFAULT VIEW] raw=\"" + (propertyView ?? "") +
                "\" normalized=\"" + normalizedPropertyView +
                "\" isDefault=" + isDefault);


            try
            {
                SolidWorks.Interop.sldworks.View sheetView =
                    drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
                if (sheetView == null ||
                    sheetView.Type != (int)swDrawingViewTypes_e.swDrawingSheet)
                {
                    reason = "SHEET_VIEW_NOT_FOUND";
                    return false;
                }

                // The first view is the sheet container. Scan only views on current sheet.
                SolidWorks.Interop.sldworks.View view =
                    sheetView.GetNextView() as SolidWorks.Interop.sldworks.View;
                while (view != null)
                {
                    if (view.Type != (int)swDrawingViewTypes_e.swDrawingSheet)
                    {
                        // Strict verification; IsViewOnSheet is permissive and must
                        // not be used as sole source verification.
                        Sheet ownerSheet = view.Sheet as Sheet;
                        if (ownerSheet == null ||
                            !string.Equals((ownerSheet.GetName() ?? "").Trim(),
                                intendedName, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = "VIEW_SHEET_UNVERIFIED";
                            return false;
                        }

                        if (isDefault)
                        {
                            // First model DRAWING VIEW is the default candidate.
                            // Never skip this view when ReferencedDocument is null.
                            selected = view;
                            reason = "DEFAULT_FIRST_VIEW";
                            return true;
                        }

                        if (string.Equals((view.GetName2() ?? "").Trim(),
                                (propertyView ?? "").Trim(),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            selected = view;
                            reason = "EXPLICIT_VIEW";
                            return true;
                        }
                    }
                    view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
                }
            }
            catch (Exception ex)
            {
                reason = "VIEW_LOOKUP_API_ERROR";
                LogDebug("[GOBAN PROPERTY VIEW ERROR] " + ex.Message);
                return false;
            }

            reason = isDefault
                ? "DEFAULT_VIEW_NOT_FOUND"
                : "EXPLICIT_VIEW_NOT_FOUND";
            return false;
        }

        private static bool TryGetVerifiedSheetGobanProperty(
            DrawingDoc drawing,
            Sheet sheet,
            string sheetName,
            ModelDoc2 fallbackModel,
            string fallbackConfiguration,
            string expectedPartPath,
            out string value,
            out string source)
        {
            value = "";
            source = "SHEET_SOURCE_UNVERIFIED";
            if (drawing == null || sheet == null) return false;

            // Sheet.CustomPropertyView must point to the actual property-source view.
            // Do not guess the source by taking the first Drawing View or BOM model.
            string propertyView = "";
            try { propertyView = sheet.CustomPropertyView ?? ""; }
            catch (Exception ex)
            {
                source = "CUSTOM_PROPERTY_VIEW_API_ERROR";
                LogDebug("[GOBAN PROP DIAG] sheet=\"" + sheetName + "\" CustomPropertyView API error: " + ex.Message);
                return false;
            }

            string actualSheetName = "";
            try { actualSheetName = sheet.GetName() ?? ""; } catch { }

            LogDebug("[GOBAN PROP DIAG] sheet=\"" + sheetName + "\" (actual=\"" + actualSheetName +
                "\") CustomPropertyView=\"" + propertyView + "\" expectedPart=\"" + expectedPartPath + "\"");

            if (string.IsNullOrWhiteSpace(propertyView))
            {
                source = "CUSTOM_PROPERTY_VIEW_UNSPECIFIED";
                LogDebug("[GOBAN PROP DIAG] CustomPropertyView is empty or whitespace.");
                return false; // conservative: no false Property OK
            }

            SolidWorks.Interop.sldworks.View targetView;
            string viewChoice;
            if (!TryLocateGobanPropertyView(
                    drawing, sheet, sheetName, propertyView,
                    out targetView, out viewChoice))
            {
                source = viewChoice;
                LogDebug("[GOBAN PROPERTY SOURCE] status=UNVERIFIED reason=" +
                    viewChoice + " sheet=\"" + sheetName +
                    "\" propertyView=\"" + propertyView + "\"");
                return false;
            }
            LogDebug("[GOBAN PROPERTY SOURCE] status=SELECTED method=" +
                viewChoice + " sheet=\"" + sheetName +
                "\" propertyView=\"" + propertyView +
                "\" selected=\"" + (targetView.GetName2() ?? "") + "\"");

            string verifiedSourceViewName = (targetView.GetName2() ?? "").Trim();

            ModelDoc2 model = null;
            try { model = targetView.ReferencedDocument as ModelDoc2; }
            catch { source = "REFERENCED_MODEL_API_ERROR"; return false; }
            if (model == null)
            {
                source = "REFERENCED_MODEL_NOT_LOADED";
                LogDebug("[GOBAN PROP DIAG] targetView=\"" + propertyView + "\" has null ReferencedDocument");
                return false;
            }
            string modelPath = "";
            try { modelPath = model.GetPathName() ?? ""; }
            catch { source = "MODEL_PATH_API_ERROR"; return false; }
            if (!string.IsNullOrWhiteSpace(expectedPartPath) &&
                !PathsEqualSafe(modelPath, expectedPartPath))
            {
                source = "PROPERTY_SOURCE_MODEL_MISMATCH";
                LogDebug("[GOBAN PROP DIAG MISMATCH] targetView modelPath=\"" + modelPath + "\" != expectedPart=\"" + expectedPartPath + "\"");
                return false;
            }

            string configuration = "";
            try { configuration = targetView.ReferencedConfiguration ?? ""; }
            catch { source = "VIEW_CONFIGURATION_API_ERROR"; return false; }
            if (string.IsNullOrWhiteSpace(configuration))
            {
                source = "VIEW_CONFIGURATION_UNKNOWN";
                LogDebug("[GOBAN PROP DIAG] targetView=\"" + propertyView + "\" ReferencedConfiguration is empty");
                return false;
            }

            string[] scopes = new[] { configuration, "" };
            foreach (string scope in scopes)
            {
                try
                {
                    CustomPropertyManager mgr = model.Extension.get_CustomPropertyManager(scope);
                    if (mgr == null) continue;
                    string raw, resolved;
                    bool wasResolved, linkedToParent;
                    mgr.Get6("合番", true, out raw, out resolved,
                        out wasResolved, out linkedToParent); // cached, no activation
                    if (!wasResolved || string.IsNullOrWhiteSpace(resolved))
                    {
                        LogDebug("[GOBAN PROP DIAG GET6] scope=\"" + scope + "\" wasResolved=" + wasResolved + " raw=\"" + raw + "\" resolved=\"" + resolved + "\"");
                        continue;
                    }
                    value = resolved;
                    source = "SHEET_VIEW:" + verifiedSourceViewName + "|CONFIG:" +
                        (string.IsNullOrWhiteSpace(scope) ? "(DOCUMENT)" : scope);
                    LogDebug("[GOBAN PROP DIAG SUCCESS] " + source + " value=\"" + value + "\"");
                    return true;
                }
                catch (Exception ex)
                {
                    source = "PROPERTY_GET6_API_ERROR";
                    LogDebug("[GOBAN PROP DIAG GET6 ERROR] scope=\"" + scope + "\": " + ex.Message);
                }
            }
            if (source == "SHEET_SOURCE_UNVERIFIED")
                source = "PROPERTY_NOT_RESOLVED";
            LogDebug("[GOBAN PROP DIAG UNRESOLVED] source=" + source);
            return false;
        }

        // Pure link validation: the fixed Drawing value and the linked Drawing
        // value may look identical, but only the expression retains template
        // integrity. An API failure must not be reported as a broken link.
        private static DrawingGobanLinkAuditState EvaluateGobanLink(
            string raw, bool rawApiSucceeded)
        {
            if (!rawApiSucceeded) return DrawingGobanLinkAuditState.Unavailable;
            return Regex.IsMatch(raw ?? "",
                    @"^\s*\$PRPSHEET\s*:\s*[""“”]合番[""“”]\s*$",
                    RegexOptions.IgnoreCase)
                ? DrawingGobanLinkAuditState.Valid
                : DrawingGobanLinkAuditState.Invalid;
        }

#if DEBUG
        // No SOLIDWORKS document, user file, BOM grid, or COM object is touched.
        // Complete 29-case regression suite covering Goban Link/Display, Goban Total,
        // Overall Item Finalize, On-Demand Excel & Preview Sync, and Ura/Omote.
        private static void RunGobanLinkSelfTests()
        {
            // --- I. 合番 (Cases 1..7) ---
            // Case 1: Liên kết đúng, Property hợp lệ, Display đọc được và khớp
            VerifyGobanFullCase(
                "01_LINK_OK_PROP_VALID_DISPLAY_OK",
                raw: "$PRPSHEET:\"合番\"", rawReadSucceeded: true,
                drawingValue: "※単品搬入", displayUnavailable: false,
                gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                hasBomValue: true, bomValue: "※単品搬入",
                expectedLinkAudit: DrawingGobanLinkAuditState.Valid,
                expectedLinkStatus: DrawingBomCheckStatus.OK,
                expectedDisplayStatus: DrawingBomCheckStatus.OK,
                expectedFieldStatus: DrawingBomCheckStatus.OK,
                expectedFieldSource: "DRAWING_DISPLAY_VERIFIED");

            // Case 2: Liên kết đúng nhưng Display unavailable (chế độ Silent)
            VerifyGobanFullCase(
                "02_LINK_OK_DISPLAY_UNAVAILABLE_SILENT",
                raw: "$PRPSHEET:\"合番\"", rawReadSucceeded: true,
                drawingValue: "", displayUnavailable: true,
                gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                hasBomValue: false, bomValue: "",
                expectedLinkAudit: DrawingGobanLinkAuditState.Valid,
                expectedLinkStatus: DrawingBomCheckStatus.OK,
                expectedDisplayStatus: DrawingBomCheckStatus.Warning,
                expectedFieldStatus: DrawingBomCheckStatus.OK,
                expectedFieldSource: "PROPERTY_RESOLVED_REFERENCE_ONLY");

            // Case 3: Chữ nhập tay bằng Property
            VerifyGobanFullCase(
                "03_MANUAL_TEXT_EQUALS_PROPERTY",
                raw: "※単品搬入", rawReadSucceeded: true,
                drawingValue: "※単品搬入", displayUnavailable: false,
                gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                hasBomValue: true, bomValue: "※単品搬入",
                expectedLinkAudit: DrawingGobanLinkAuditState.Invalid,
                expectedLinkStatus: DrawingBomCheckStatus.NG,
                expectedDisplayStatus: DrawingBomCheckStatus.OK,
                expectedFieldStatus: DrawingBomCheckStatus.NG,
                expectedFieldSource: "DRAWING_RAW_LINK");

            // Case 4: Chữ nhập tay khác Property
            VerifyGobanFullCase(
                "04_MANUAL_TEXT_DIFFERS_PROPERTY",
                raw: "aa", rawReadSucceeded: true,
                drawingValue: "aa", displayUnavailable: false,
                gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                hasBomValue: true, bomValue: "※単品搬入",
                expectedLinkAudit: DrawingGobanLinkAuditState.Invalid,
                expectedLinkStatus: DrawingBomCheckStatus.NG,
                expectedDisplayStatus: DrawingBomCheckStatus.NG,
                expectedFieldStatus: DrawingBomCheckStatus.NG,
                expectedFieldSource: "DRAWING_RAW_LINK");

            // Case 5: Sai tên Property ($PRPSHEET:"材質")
            VerifyGobanFullCase(
                "05_WRONG_PROPERTY_LINK",
                raw: "$PRPSHEET:\"材質\"", rawReadSucceeded: true,
                drawingValue: "※単品搬入", displayUnavailable: false,
                gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                hasBomValue: true, bomValue: "※単品搬入",
                expectedLinkAudit: DrawingGobanLinkAuditState.Invalid,
                expectedLinkStatus: DrawingBomCheckStatus.NG,
                expectedDisplayStatus: DrawingBomCheckStatus.OK,
                expectedFieldStatus: DrawingBomCheckStatus.NG,
                expectedFieldSource: "DRAWING_RAW_LINK");

            // Case 6: Không xác minh được Model tham chiếu
            VerifyGobanFullCase(
                "06_UNVERIFIED_REFERENCED_MODEL",
                raw: "$PRPSHEET:\"合番\"", rawReadSucceeded: true,
                drawingValue: "", displayUnavailable: true,
                gotProperty: false, propValue: "", propSource: "REFERENCED_MODEL_NOT_LOADED",
                hasBomValue: false, bomValue: "",
                expectedLinkAudit: DrawingGobanLinkAuditState.Valid,
                expectedLinkStatus: DrawingBomCheckStatus.Warning,
                expectedDisplayStatus: DrawingBomCheckStatus.Warning,
                expectedFieldStatus: DrawingBomCheckStatus.Warning,
                expectedFieldSource: "DRAWING_GOBAN_LINK_UNVERIFIED");

            // Case 7: Display đọc được thực tế nhưng khác Property -> Bắt buộc NG (không bị Link OK ghi đè)
            VerifyGobanFullCase(
                "07_DISPLAY_READ_MISMATCHES_PROPERTY",
                raw: "$PRPSHEET:\"合番\"", rawReadSucceeded: true,
                drawingValue: "BR-99", displayUnavailable: false,
                gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                hasBomValue: false, bomValue: "",
                expectedLinkAudit: DrawingGobanLinkAuditState.Valid,
                expectedLinkStatus: DrawingBomCheckStatus.OK,
                expectedDisplayStatus: DrawingBomCheckStatus.NG,
                expectedFieldStatus: DrawingBomCheckStatus.NG,
                expectedFieldSource: "DRAWING_DISPLAY_VERIFIED");

            // --- II. 合番合計 (Cases 8..14) ---
            RunGobanTotalSelfTests();

            // --- III. Overall Result (Cases 15..19) ---
            RunItemFinalizeSelfTests();

            // --- IV. Excel On-Demand & Preview Consistency (Cases 20..25) ---
            RunExcelAndPreviewSyncSelfTests();

            // --- V. 裏表 (Cases 26..29) ---
            RunUraOmoteSelfTests();

            // --- VI. W/L Value Validation (Cases 30..41 - 12 Required Cases) ---
            RunWidthLengthSelfTests();

            // --- VII. UNIT Summary Table & Multi-Goban Shared Drawing (Cases 42..50) ---
            RunUnitSummaryTableSelfTests();

            LogDebug("[CHECK DRAWING SELFTEST] ALL_PASS count=50 source=SYNTHETIC_ONLY");
        }

        private static void VerifyGobanFullCase(
            string name,
            string raw, bool rawReadSucceeded,
            string drawingValue, bool displayUnavailable,
            bool gotProperty, string propValue, string propSource,
            bool hasBomValue, string bomValue,
            DrawingGobanLinkAuditState expectedLinkAudit,
            DrawingBomCheckStatus expectedLinkStatus,
            DrawingBomCheckStatus expectedDisplayStatus,
            DrawingBomCheckStatus expectedFieldStatus,
            string expectedFieldSource)
        {
            var item = new DrawingCheckItemResult { Component = "TEST_" + name };
            var data = new DrawingDisplayedData
            {
                Goban = drawingValue,
                GobanDisplayUnavailable = displayUnavailable,
                GobanLinkAuditState = EvaluateGobanLink(raw, rawReadSucceeded),
                GobanLinkRawExpression = raw
            };
            DrawingBomFieldResult field = CompareGobanField(drawingValue, hasBomValue ? bomValue : propValue);
            if (displayUnavailable)
            {
                field.DrawingValue = "(Chưa đọc được chữ hiển thị)";
                field.Source = "DRAWING_TABLE_DISPLAY_UNAVAILABLE";
                field.Status = DrawingBomCheckStatus.Warning;
            }
            ApplyGobanTemplateLinkAudit(field, data, false);
            PopulateGobanPropertyLinkReportRow(
                item, data, field,
                gotProperty, propValue, propSource,
                hasBomValue, bomValue);

            if (item.PropertyLinkRows.Count != 1)
                throw new InvalidOperationException("[SELFTEST FAIL] " + name + ": missing PropertyLinkRow");

            DrawingPropertyLinkReportRow row = item.PropertyLinkRows[0];
            if (data.GobanLinkAuditState != expectedLinkAudit ||
                row.LinkStatus != expectedLinkStatus ||
                row.DisplayStatus != expectedDisplayStatus ||
                field.Status != expectedFieldStatus ||
                !string.Equals(field.Source, expectedFieldSource, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "[SELFTEST FAIL] " + name +
                    " audit=" + data.GobanLinkAuditState +
                    " link=" + row.LinkStatus +
                    " display=" + row.DisplayStatus +
                    " field=" + field.Status +
                    " source=" + field.Source);
            }
            LogDebug("[SELFTEST PASS] case=" + name +
                " link=" + row.LinkStatus +
                " display=" + row.DisplayStatus +
                " field=" + field.Status +
                " source=" + field.Source);
        }

        private static void RunGobanTotalSelfTests()
        {
            // Case 8: Không có cột 合番 -> NotApplicable
            var res8 = CompareBomGobanTotal(new BomNumberValues { Goban = "", Quantity = "1" });
            if (res8.Status != DrawingBomCheckStatus.NotApplicable)
                throw new InvalidOperationException("Fail case 08: expected NotApplicable, got " + res8.Status);
            LogDebug("[SELFTEST PASS] case=08_TOTAL_NO_GOBAN_COLUMN status=" + res8.Status);

            // Case 9: Ghi chú đơn thuần (※単品搬入) -> NotApplicable
            var res9 = CompareBomGobanTotal(new BomNumberValues { Goban = "※単品搬入", Quantity = "1" });
            if (res9.Status != DrawingBomCheckStatus.NotApplicable)
                throw new InvalidOperationException("Fail case 09: expected NotApplicable, got " + res9.Status);
            LogDebug("[SELFTEST PASS] case=09_TOTAL_PLAIN_NOTE status=" + res9.Status);

            // Case 10: Phân bổ đúng tổng -> OK
            var res10 = CompareBomGobanTotal(new BomNumberValues { Goban = "A:2 / B:3", Quantity = "5" });
            if (res10.Status != DrawingBomCheckStatus.OK || res10.DrawingValue != "5")
                throw new InvalidOperationException("Fail case 10: expected OK(5), got " + res10.Status + "(" + res10.DrawingValue + ")");
            LogDebug("[SELFTEST PASS] case=10_TOTAL_VALID_MATCH status=" + res10.Status);

            // Case 11: Phân bổ sai tổng -> NG
            var res11 = CompareBomGobanTotal(new BomNumberValues { Goban = "A:2 / B:3", Quantity = "4" });
            if (res11.Status != DrawingBomCheckStatus.NG || res11.DrawingValue != "5")
                throw new InvalidOperationException("Fail case 11: expected NG(5), got " + res11.Status);
            LogDebug("[SELFTEST PASS] case=11_TOTAL_VALID_MISMATCH status=" + res11.Status);

            // Case 12: Phân bổ sai cú pháp (A:xx, A:2 / B:?, A:2 B:?) -> WARNING (không được thành N/A)
            string[] badSyntaxes = { "A:xx", "A:2 / B:?", "A:2 B:?" };
            foreach (string bad in badSyntaxes)
            {
                var res12 = CompareBomGobanTotal(new BomNumberValues { Goban = bad, Quantity = "5" });
                if (res12.Status != DrawingBomCheckStatus.Warning)
                    throw new InvalidOperationException("Fail case 12 ('" + bad + "'): expected Warning, got " + res12.Status);
            }
            LogDebug("[SELFTEST PASS] case=12_TOTAL_MALFORMED_SYNTAX status=Warning");

            // Case 13: Không đọc được Quantity -> WARNING
            var res13a = CompareBomGobanTotal(new BomNumberValues { Goban = "A:2 / B:3", Quantity = "" });
            var res13b = CompareBomGobanTotal(new BomNumberValues { Goban = "A:2 / B:3", Quantity = "abc" });
            if (res13a.Status != DrawingBomCheckStatus.Warning || res13b.Status != DrawingBomCheckStatus.Warning)
                throw new InvalidOperationException("Fail case 13: expected Warning for invalid Quantity");
            LogDebug("[SELFTEST PASS] case=13_TOTAL_INVALID_QUANTITY status=Warning");

            // Case 14: Phân bổ nhiều mã 合番 -> OK
            var res14 = CompareBomGobanTotal(new BomNumberValues { Goban = "BR-01: 2枚 / BR-02: 3枚\nBR-03: 5枚", Quantity = "10" });
            if (res14.Status != DrawingBomCheckStatus.OK || res14.DrawingValue != "10")
                throw new InvalidOperationException("Fail case 14: expected OK(10), got " + res14.Status);
            LogDebug("[SELFTEST PASS] case=14_TOTAL_MULTI_GOBAN status=" + res14.Status);
        }

        private static void RunItemFinalizeSelfTests()
        {
            // Case 15: Tất cả kiểm tra bắt buộc OK -> OK
            var item15 = new DrawingCheckItemResult();
            item15.Fields.Add(new DrawingBomFieldResult { FieldName = "部品番号", Status = DrawingBomCheckStatus.OK });
            item15.Fields.Add(new DrawingBomFieldResult { FieldName = "W", Status = DrawingBomCheckStatus.OK });
            item15.Fields.Add(new DrawingBomFieldResult { FieldName = "合番", Status = DrawingBomCheckStatus.OK });
            FinalizeItemResult(item15, "BOM");
            if (item15.Status != DrawingBomCheckStatus.OK)
                throw new InvalidOperationException("Fail case 15");
            LogDebug("[SELFTEST PASS] case=15_OVERALL_ALL_OK status=" + item15.Status);

            // Case 16: Có một WARNING (vd W lệch giữa Drawing và Part 3D) -> WARNING
            var item16 = new DrawingCheckItemResult();
            item16.Fields.Add(new DrawingBomFieldResult { FieldName = "部品番号", Status = DrawingBomCheckStatus.OK });
            item16.Fields.Add(CompareWidthLengthField("W", "68.3", true, "70.0", "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", false, false, ""));
            item16.Fields.Add(new DrawingBomFieldResult { FieldName = "合番", Status = DrawingBomCheckStatus.OK });
            FinalizeItemResult(item16, "BOM");
            if (item16.Status != DrawingBomCheckStatus.Warning)
                throw new InvalidOperationException("Fail case 16");
            LogDebug("[SELFTEST PASS] case=16_OVERALL_ONE_WARNING status=" + item16.Status);

            // Case 17: Có một NG -> NG
            var item17 = new DrawingCheckItemResult();
            item17.Fields.Add(new DrawingBomFieldResult { FieldName = "部品番号", Status = DrawingBomCheckStatus.OK });
            item17.Fields.Add(new DrawingBomFieldResult { FieldName = "合番", Status = DrawingBomCheckStatus.NG });
            FinalizeItemResult(item17, "BOM");
            if (item17.Status != DrawingBomCheckStatus.NG)
                throw new InvalidOperationException("Fail case 17");
            LogDebug("[SELFTEST PASS] case=17_OVERALL_ONE_NG status=" + item17.Status);

            // Case 18: Có NotApplicable -> Không làm thay đổi trạng thái OK
            var item18 = new DrawingCheckItemResult();
            item18.Fields.Add(new DrawingBomFieldResult { FieldName = "部品番号", Status = DrawingBomCheckStatus.OK });
            item18.Fields.Add(new DrawingBomFieldResult { FieldName = "合番合計 ↔ 数量 (BOM)", Status = DrawingBomCheckStatus.NotApplicable });
            FinalizeItemResult(item18, "BOM");
            if (item18.Status != DrawingBomCheckStatus.OK)
                throw new InvalidOperationException("Fail case 18");
            LogDebug("[SELFTEST PASS] case=18_OVERALL_WITH_NOT_APPLICABLE status=" + item18.Status);

            // Case 19: Có cả NG và WARNING -> NG
            var item19 = new DrawingCheckItemResult();
            item19.Fields.Add(new DrawingBomFieldResult { FieldName = "合番", Status = DrawingBomCheckStatus.NG });
            item19.Fields.Add(new DrawingBomFieldResult { FieldName = "W", Status = DrawingBomCheckStatus.Warning, Message = "Static" });
            item19.Fields.Add(new DrawingBomFieldResult { FieldName = "合番合計 ↔ 数量 (BOM)", Status = DrawingBomCheckStatus.NotApplicable });
            FinalizeItemResult(item19, "BOM");
            if (item19.Status != DrawingBomCheckStatus.NG)
                throw new InvalidOperationException("Fail case 19");
            LogDebug("[SELFTEST PASS] case=19_OVERALL_NG_AND_WARNING status=" + item19.Status);
        }

        private static void RunExcelAndPreviewSyncSelfTests()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "TAI_CHECK_DRAWING_SELFTEST_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var batch = new DrawingBatchCheckResult
                {
                    TotalSelected = 1,
                    ProcessedCount = 1,
                    ReportDirectory = tempDir,
                    ReportPath = ""
                };
                var item = new DrawingCheckItemResult
                {
                    BomRowIndex = 0,
                    BomItemNumber = "1",
                    PartNumber = "P-01",
                    Component = "4331-03-TJ-h1-1",
                    DrawingPath = @"C:\Test\4331-03-TJ-h1-1.SLDDRW"
                };
                var gobanData = new DrawingDisplayedData
                {
                    Goban = "",
                    GobanDisplayUnavailable = true,
                    GobanLinkAuditState = DrawingGobanLinkAuditState.Valid,
                    GobanLinkRawExpression = "$PRPSHEET:\"合番\""
                };
                var gobanField = new DrawingBomFieldResult
                {
                    FieldName = "合番",
                    BomValue = "※単品搬入"
                };
                PopulateGobanPropertyLinkReportRow(
                    item, gobanData, gobanField,
                    gotProperty: true, propValue: "※単品搬入", propSource: "SHEET_VIEW:Drawing View1|CONFIG:Default",
                    hasBomValue: false, bomDirect: "");
                item.Fields.Add(gobanField);
                item.Fields.Add(CompareBomGobanTotal(new BomNumberValues { Goban = "※単品搬入", Quantity = "1" }));
                item.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "表/ウラ ↔ 展開",
                    DrawingValue = "Drawing View1: 表 / mặt màu (表)",
                    BomValue = "表 → mặt màu; ウラ → mặt hồng",
                    Source = "DRAWING_FLAT_SIDE",
                    Status = CompareFlatSideMarker("表", false)
                });
                item.Fields.Add(CompareWidthLengthField(
                    "W", "68.3",
                    hasVerifiedPartValue: true, partRawValue: "68.3",
                    partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                    hasIndependentBomValue: false, bomRawValue: ""));
                FinalizeItemResult(item, "BOM");
                batch.Items.Add(item);

                using (var form = new ADDIN.UI.DrawingBomCheckReviewForm(batch, null))
                {
                    // Case 20: CHECK DRAWING hoàn thành nhưng chưa xuất Excel
                    if (!string.IsNullOrEmpty(batch.ReportPath) ||
                        Directory.Exists(tempDir) ||
                        form.ReportButtonText != "Xuất Excel" ||
                        !form.IsReportButtonEnabled)
                    {
                        throw new InvalidOperationException("Fail case 20: Excel must not be auto-created before user clicks Export");
                    }
                    LogDebug("[SELFTEST PASS] case=20_EXCEL_NOT_CREATED_BEFORE_CLICK button=\"" + form.ReportButtonText + "\"");

                    // Case 21 & 22: Người dùng nhấn Xuất Excel -> Xuất thành công
                    int exportCallCount = 0;
                    bool exported = form.TriggerReportAction((res, targetPath) =>
                    {
                        exportCallCount++;
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                        File.WriteAllBytes(targetPath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                    }, openAfterExport: false, showErrorDialog: false);

                    if (!exported || exportCallCount != 1 ||
                        string.IsNullOrWhiteSpace(batch.ReportPath) ||
                        !File.Exists(batch.ReportPath) ||
                        form.ReportButtonText != "Mở báo cáo")
                    {
                        throw new InvalidOperationException("Fail case 21/22: On-demand export failed");
                    }
                    string firstReportPath = batch.ReportPath;
                    LogDebug("[SELFTEST PASS] case=21_22_EXCEL_ON_DEMAND_EXPORT_SUCCESS button=\"" + form.ReportButtonText + "\"");

                    // Case 23: Nhấn lại nút sau khi đã xuất -> Không tạo thêm file trùng lặp
                    bool reopened = form.TriggerReportAction((res, targetPath) =>
                    {
                        exportCallCount++;
                    }, openAfterExport: false, showErrorDialog: false);

                    if (!reopened || exportCallCount != 1 || batch.ReportPath != firstReportPath)
                    {
                        throw new InvalidOperationException("Fail case 23: Clicking again must reuse existing report without re-exporting");
                    }
                    LogDebug("[SELFTEST PASS] case=23_EXCEL_REUSE_EXISTING_REPORT exportCalls=" + exportCallCount);

                    // Case 25: Kết quả Excel giống Preview & thông báo dễ hiểu
                    foreach (DrawingBomFieldResult f in item.Fields)
                    {
                        string previewStatus = ADDIN.UI.DrawingBomCheckReviewForm.StatusText(f.Status);
                        string excelStatus = ExcelDrawingCheckExporter.GetEffectiveFieldStatus(f.FieldName, f);
                        if (!string.Equals(previewStatus, excelStatus, StringComparison.Ordinal))
                            throw new InvalidOperationException("Fail case 25: Preview/Excel mismatch on " + f.FieldName);
                    }
                    DrawingPropertyLinkReportRow linkRow = item.PropertyLinkRows[0];
                    if (ExcelDrawingCheckExporter.GobanFriendlyStatus(linkRow.LinkStatus) != "OK" ||
                        ExcelDrawingCheckExporter.GobanFriendlyStatus(linkRow.DisplayStatus) != "Chưa xác minh" ||
                        ExcelDrawingCheckExporter.GobanFriendlyStatus(linkRow.PropertyStatus) != "N/A" ||
                        ExcelDrawingCheckExporter.FormatReadableSource(linkRow.DisplayOrReferenceSource).Contains("PROPERTY_RESOLVED_REFERENCE_ONLY") ||
                        gobanField.Message.Contains("PROPERTY_RESOLVED_REFERENCE_ONLY"))
                    {
                        throw new InvalidOperationException("Fail case 25: Goban link/display status or readable message mismatch");
                    }
                    LogDebug("[SELFTEST PASS] case=25_PREVIEW_EXCEL_SYNC_VERIFIED");
                }

                // Case 24: Excel bị khóa hoặc không thể ghi
                var lockedBatch = new DrawingBatchCheckResult
                {
                    TotalSelected = 1,
                    ProcessedCount = 1,
                    ReportDirectory = tempDir,
                    ReportPath = ""
                };
                lockedBatch.Items.Add(item);
                using (var lockedForm = new ADDIN.UI.DrawingBomCheckReviewForm(lockedBatch, null))
                {
                    bool failedResult = lockedForm.TriggerReportAction((res, targetPath) =>
                    {
                        throw new IOException("File đang được mở hoặc không có quyền ghi.");
                    }, openAfterExport: false, showErrorDialog: false);

                    if (failedResult ||
                        !string.IsNullOrEmpty(lockedBatch.ReportPath) ||
                        lockedForm.ReportButtonText != "Xuất Excel" ||
                        !lockedForm.IsReportButtonEnabled ||
                        !lockedForm.StatusMessage.Contains("Không thể xuất Excel"))
                    {
                        throw new InvalidOperationException("Fail case 24: Locked/unwritable Excel error not handled properly");
                    }
                    LogDebug("[SELFTEST PASS] case=24_EXCEL_LOCKED_ERROR_HANDLED message=\"" + lockedForm.StatusMessage + "\"");
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, true);
                }
                catch { }
            }
        }

        private static void RunUraOmoteSelfTests()
        {
            // Case 26: 表 đúng (mặt màu -> pinkFacingViewer = false) -> OK
            if (CompareFlatSideMarker("表", false) != DrawingBomCheckStatus.OK)
                throw new InvalidOperationException("Fail case 26");
            LogDebug("[SELFTEST PASS] case=26_URAOMOTE_OMOTE_OK");

            // Case 27: ウラ đúng (mặt hồng -> pinkFacingViewer = true) -> OK
            if (CompareFlatSideMarker("ウラ", true) != DrawingBomCheckStatus.OK)
                throw new InvalidOperationException("Fail case 27");
            LogDebug("[SELFTEST PASS] case=27_URAOMOTE_URA_OK");

            // Case 28: 表/ウラ ngược -> NG
            if (CompareFlatSideMarker("表", true) != DrawingBomCheckStatus.NG ||
                CompareFlatSideMarker("ウラ", false) != DrawingBomCheckStatus.NG)
                throw new InvalidOperationException("Fail case 28");
            LogDebug("[SELFTEST PASS] case=28_URAOMOTE_REVERSED_NG");

            // Case 29: Không xác định được mặt (pinkFacingViewer = null) -> WARNING
            if (CompareFlatSideMarker("表", null) != DrawingBomCheckStatus.Warning ||
                CompareFlatSideMarker("ウラ", null) != DrawingBomCheckStatus.Warning)
                throw new InvalidOperationException("Fail case 29");
            LogDebug("[SELFTEST PASS] case=29_URAOMOTE_UNKNOWN_WARNING");

            // Case 30: Policy tests for PR #62 pilot/fail-closed logic (synthetic, not COM verification)
            int policyCount = CdFlatSidePilotPolicy.RunSelfTests();
            LogDebug("[SELFTEST PASS] case=30_PR62_PILOT_POLICY assertions=" + policyCount);

            // Case 31: Tight 2D bounding-box calculation for semicircular ARC (4365-04-TI-SA2-fr4 regression)
            DxfEdge upperSemi = DxfGeometry.Circle(new DxfPoint(231.0, -543.5), 10.0, 0.0, Math.PI);
            if (Math.Abs(upperSemi.Bounds.MinY - (-553.5)) > 1e-6)
                throw new InvalidOperationException("Unexpected DxfGeometry.Circle bounds baseline");
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            bool hasTight = false;
            CdAccumulateTightEdgeBounds(upperSemi, ref minX, ref maxX, ref minY, ref maxY, ref hasTight);
            if (!hasTight ||
                Math.Abs(minX - 221.0) > 1e-6 ||
                Math.Abs(maxX - 241.0) > 1e-6 ||
                Math.Abs(minY - (-543.5)) > 1e-6 ||
                Math.Abs(maxY - (-533.5)) > 1e-6)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "Fail case 31 upperSemi: got [{0:F3}..{1:F3}, {2:F3}..{3:F3}]", minX, maxX, minY, maxY));
            }
            DxfEdge rightSemiNeg = DxfGeometry.Circle(new DxfPoint(0.0, 0.0), 5.0, Math.PI / 2.0, -Math.PI);
            minX = double.PositiveInfinity; maxX = double.NegativeInfinity;
            minY = double.PositiveInfinity; maxY = double.NegativeInfinity;
            hasTight = false;
            CdAccumulateTightEdgeBounds(rightSemiNeg, ref minX, ref maxX, ref minY, ref maxY, ref hasTight);
            if (!hasTight ||
                Math.Abs(minX - 0.0) > 1e-6 ||
                Math.Abs(maxX - 5.0) > 1e-6 ||
                Math.Abs(minY - (-5.0)) > 1e-6 ||
                Math.Abs(maxY - 5.0) > 1e-6)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "Fail case 31 negSweep: got [{0:F3}..{1:F3}, {2:F3}..{3:F3}]", minX, maxX, minY, maxY));
            }
            LogDebug("[SELFTEST PASS] case=31_ARC_TIGHT_BBOX_SA2_FR4_REGRESSION");

            if (CdEnableDirectFlatSideVerdict || CdEnableReviewedFlatSidePilot || CdEnableIsolatedVisibleVerification)
                throw new InvalidOperationException("Fail case 32: All production flat-side const flags must be false.");

            var observed = new FlatDrawingViewSideResult { PinkFacingViewer = false };
            var savedPart = new FlatDrawingViewSideResult
            {
                Message = @"Model tham chieu co thay doi chua luu: C:\Test\4365-03-TI-SB2.SLDASM"
            };
            var blocked = new CdWorkingCopyBlockAssessment { BlockedSpecificallyByDirtyAssembly = true };
            blocked.MatchedDirtyAssemblyPaths.Add(@"C:\Test\4365-01-TI.SLDASM");
            blocked.MatchedDirtyAssemblyPaths.Add(@"C:\Test\4365-03-TI-SB2.SLDASM");
            var decision = CdFlatSidePolicyDecision.Of(CdFlatSideChoice.UseWorkingCopy, null, "SHADOW_LEGACY", "");
            var resolution = CdResolveViewSideOutcome(observed, savedPart, new CdDirectFlatSideProbe(), blocked, decision);
            string preview = CdFormatFlatSideValue("表", resolution.PinkFacingViewer, observed.PinkFacingViewer);
            string note = CdFormatFlatSideWarning("表", observed.PinkFacingViewer, resolution.Message);
            if (CompareFlatSideMarker("表", resolution.PinkFacingViewer) != DrawingBomCheckStatus.Warning ||
                preview != "Nhãn 表 · Sơ bộ: mặt màu (表)" ||
                !note.Contains("khớp nhãn 表") ||
                !CdFormatFlatSideWarning("ウラ", observed.PinkFacingViewer, resolution.Message).Contains("lệch nhãn ウラ") ||
                !resolution.Message.Contains("kiểm tra Part, cấu hình và trạng thái hiển thị") ||
                resolution.Message.Contains("SHADOW_LEGACY") ||
                resolution.Message.Contains(@"C:\Test\"))
                throw new InvalidOperationException("Fail case 32: unexpected flat-side explanation: " + resolution.Message);
            LogDebug("[SELFTEST PASS] case=32_FLAT_SIDE_PLAIN_LANGUAGE_WARNING");

            var drawingProbe = new CdDirectFlatSideProbe
            {
                ExpectedPartPath = @"C:\Test\4404-04-TI-AS1-ks1.SLDPRT",
                ViewReferencedPartPath = @"C:\Test\4404-04-TI-AS1-ks1.SLDPRT",
                PartExists = true,
                ViewModelLoaded = true,
                BodyResolutionMethod = "HIDDEN_DS_FACE_BODY"
            };
            var observedUra = new FlatDrawingViewSideResult { PinkFacingViewer = true };
            if (!CdCanUseDrawingSide(observed, drawingProbe) ||
                CompareFlatSideMarker("表", observed.PinkFacingViewer) != DrawingBomCheckStatus.OK ||
                !CdCanUseDrawingSide(observedUra, drawingProbe) ||
                CompareFlatSideMarker("ウラ", observedUra.PinkFacingViewer) != DrawingBomCheckStatus.OK ||
                CompareFlatSideMarker("表", observedUra.PinkFacingViewer) != DrawingBomCheckStatus.NG ||
                CdCanUseDrawingSide(new FlatDrawingViewSideResult(), drawingProbe))
                throw new InvalidOperationException("Fail drawing-side verdict for readable and unknown colors.");

            drawingProbe.Geom2DAvailable = true;
            if (CdCanUseDrawingSide(observed, drawingProbe))
                throw new InvalidOperationException("Fail drawing-side geometry mismatch guard.");
            drawingProbe.Geom2DVerified = true;
            drawingProbe.ViewModelOutOfDate = true;
            if (CdCanUseDrawingSide(observed, drawingProbe))
                throw new InvalidOperationException("Fail drawing-side out-of-date view guard.");
            drawingProbe.ViewModelOutOfDate = false;
            drawingProbe.ViewReferencedPartPath = @"C:\Other\4404-04-TI-AS1-ks1.SLDPRT";
            if (CdCanUseDrawingSide(observed, drawingProbe))
                throw new InvalidOperationException("Fail drawing-side referenced Part path guard.");
            LogDebug("[SELFTEST PASS] case=DRAWING_VIEW_SIDE_VERDICT");

            RunIsolatedWorkerSafetySelfTests();
        }

        private static void RunIsolatedWorkerSafetySelfTests()
        {
            string tempDir = Path.Combine(
                Path.GetTempPath(),
                "ADDIN_CdIsoSelfTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tempDir);
            string dummyDrawing = Path.Combine(tempDir, "dummy_test.SLDDRW");
            File.WriteAllText(dummyDrawing, "dummy");

            try
            {
                // 33a-1: COM GetDocuments() failure during beforeOpen must fail closed and quarantine worker.
                var rtBeforeCom = new FakeCdWorkerRuntimeForSelfTest();
                rtBeforeCom.OnGetDocuments = (pass, pid, itemDir) =>
                    pass == 1
                        ? (false, -1, null, "GetDocuments_ERR: COM 0x80010105")
                        : (true, 0, new List<CdWorkerDocSnapshot>(), "");
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtBeforeCom, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res.Success || !res.SafetyViolation || !res.ErrorReason.StartsWith("ISOLATED_DOC_AUDIT_FAILED_BEFORE_OPEN") ||
                        !res.QuarantinedWorkerPid.HasValue || rtBeforeCom.QuitDocTargets.Count > 0 || rtBeforeCom.CloseDocTargets.Count > 0 ||
                        rtBeforeCom.CloseAllCallCount > 0 || !rtBeforeCom.TerminatedPids.Contains(res.QuarantinedWorkerPid.Value))
                    {
                        throw new InvalidOperationException("Fail case 33a-1 beforeOpen COM fail: " + res.ErrorReason);
                    }
                }

                // 33a-2: COM GetDocumentCount mismatch & per-doc ReadError during afterOpen must fail closed.
                var rtAfterOpenCom = new FakeCdWorkerRuntimeForSelfTest();
                rtAfterOpenCom.OnGetDocuments = (pass, pid, itemDir) =>
                {
                    if (pass == 1) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                    return (true, 1, new List<CdWorkerDocSnapshot>
                    {
                        new CdWorkerDocSnapshot
                        {
                            ReadSucceeded = false,
                            ReadError = "GetPathName COM 0x800706BA",
                            DocType = 3,
                            Title = "bad.SLDDRW"
                        }
                    }, "");
                };
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtAfterOpenCom, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res.Success || !res.SafetyViolation || !res.ErrorReason.StartsWith("ISOLATED_DOC_AUDIT_FAILED_AFTER_OPEN") ||
                        rtAfterOpenCom.QuitDocTargets.Count > 0 || rtAfterOpenCom.CloseDocTargets.Count > 0 ||
                        rtAfterOpenCom.TerminatedPids.Count != 1)
                    {
                        throw new InvalidOperationException("Fail case 33a-2 per-doc COM error: " + res.ErrorReason);
                    }
                }

                // 33a-3: COM GetDocuments() failure at afterDelegate must fail closed & NEVER return inspect success.
                var rtAfterDelegateCom = new FakeCdWorkerRuntimeForSelfTest();
                rtAfterDelegateCom.OnGetDocuments = (pass, pid, itemDir) =>
                {
                    if (pass == 1) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                    if (pass == 2)
                    {
                        return (true, 1, new List<CdWorkerDocSnapshot>
                        {
                            new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 3, Path = Path.Combine(itemDir, "dummy_test.SLDDRW"), Title = "dummy_test.SLDDRW" }
                        }, "");
                    }
                    return (false, -1, null, "DOC_COUNT_MISMATCH reported=2 enumerated=1");
                };
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtAfterDelegateCom, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res.Success || !res.SafetyViolation || !res.ErrorReason.StartsWith("ISOLATED_DOC_AUDIT_FAILED_AFTER_DELEGATE") ||
                        rtAfterDelegateCom.QuitDocTargets.Count > 0 || rtAfterDelegateCom.CloseDocTargets.Count > 0 ||
                        rtAfterDelegateCom.TerminatedPids.Count != 1)
                    {
                        throw new InvalidOperationException("Fail case 33a-3 afterDelegate COM fail: " + res.ErrorReason);
                    }
                }

                // 33b-1: Foreign doc outside temp or .SLDASM at afterOpen must NEVER be auto-closed.
                var rtForeignOpen = new FakeCdWorkerRuntimeForSelfTest();
                rtForeignOpen.OnGetDocuments = (pass, pid, itemDir) =>
                {
                    if (pass == 1) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                    return (true, 2, new List<CdWorkerDocSnapshot>
                    {
                        new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 3, Path = Path.Combine(itemDir, "dummy_test.SLDDRW"), Title = "dummy_test.SLDDRW" },
                        new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 2, Path = @"D:\Production\Originals\RealAsm.SLDASM", Title = "RealAsm.SLDASM" }
                    }, "");
                };
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtForeignOpen, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res.Success || !res.SafetyViolation || !res.ErrorReason.StartsWith("ISOLATED_UNEXPECTED_DOC_LOADED_AFTER_OPEN") ||
                        !res.ErrorReason.Contains("RealAsm.SLDASM") ||
                        rtForeignOpen.QuitDocTargets.Count > 0 || rtForeignOpen.CloseDocTargets.Count > 0 ||
                        rtForeignOpen.CloseAllCallCount > 0 || rtForeignOpen.ExitAppCallCount > 0 ||
                        rtForeignOpen.TerminatedPids.Count != 1)
                    {
                        throw new InvalidOperationException("Fail case 33b-1 foreign asm afterOpen: " + res.ErrorReason);
                    }
                    // Also prove unowned PID cannot be killed.
                    bool unownedKilled = rtForeignOpen.TerminateOwnedProcessOnly(999999, new HashSet<int>(v.OwnedWorkerPidsForTestsOnly), null);
                    if (unownedKilled)
                        throw new InvalidOperationException("Fail case 33b-1 allowed unowned PID kill!");
                }

                // 33b-2: Unexpected foreign doc encountered during CloseAllWorkerDocuments must NOT be closed.
                var rtForeignCleanup = new FakeCdWorkerRuntimeForSelfTest();
                rtForeignCleanup.OnGetDocuments = (pass, pid, itemDir) =>
                {
                    if (pass == 1) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                    if (pass == 2 || pass == 3)
                    {
                        return (true, 1, new List<CdWorkerDocSnapshot>
                        {
                            new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 3, Path = Path.Combine(itemDir, "dummy_test.SLDDRW"), Title = "dummy_test.SLDDRW" }
                        }, "");
                    }
                    // On cleanup pre-close check (pass == 4), foreign doc appeared.
                    return (true, 1, new List<CdWorkerDocSnapshot>
                    {
                        new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 1, Path = @"D:\Production\Originals\OriginalPart.SLDPRT", Title = "OriginalPart.SLDPRT" }
                    }, "");
                };
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtForeignCleanup, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res.Success || !res.SafetyViolation || !res.ErrorReason.Contains("UNOWNED_OR_UNEXPECTED_DOC_IN_CLEANUP") ||
                        !res.ErrorReason.Contains("OriginalPart.SLDPRT") ||
                        rtForeignCleanup.QuitDocTargets.Count > 0 || rtForeignCleanup.CloseDocTargets.Count > 0 ||
                        rtForeignCleanup.CloseAllCallCount > 0 || rtForeignCleanup.TerminatedPids.Count != 1)
                    {
                        throw new InvalidOperationException("Fail case 33b-2 foreign doc in cleanup: " + res.ErrorReason);
                    }
                }

                // 33c-1: Cleanup post-close COM error (remainingDocs == -1) overrides inspect success,
                // quarantines & kills worker PID, and prevents reusing that PID on next VerifyView.
                var rtCleanupMinusOne = new FakeCdWorkerRuntimeForSelfTest();
                rtCleanupMinusOne.OnGetDocuments = (pass, pid, itemDir) =>
                {
                    if (pid == 91001)
                    {
                        if (pass == 1) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                        if (pass >= 2 && pass <= 4)
                        {
                            return (true, 1, new List<CdWorkerDocSnapshot>
                            {
                                new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 3, Path = Path.Combine(itemDir, "dummy_test.SLDDRW"), Title = "dummy_test.SLDDRW" }
                            }, "");
                        }
                        if (pass == 5) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                        return (false, -1, null, "POST_CLOSE_GetDocuments_COM_ERROR");
                    }
                    // Second clean worker PID 91002 closes cleanly to remainingDocs == 0.
                    if (pass == 1 || pass >= 5) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                    return (true, 1, new List<CdWorkerDocSnapshot>
                    {
                        new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 3, Path = Path.Combine(itemDir, "dummy_test.SLDDRW"), Title = "dummy_test.SLDDRW" }
                    }, "");
                };
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtCleanupMinusOne, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res1 = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res1.Success || !res1.SafetyViolation || !res1.ErrorReason.StartsWith("ISOLATED_CLEANUP_FAILED") ||
                        res1.QuarantinedWorkerPid != 91001 || !rtCleanupMinusOne.TerminatedPids.Contains(91001))
                    {
                        throw new InvalidOperationException("Fail case 33c-1 remainingDocs=-1: " + res1.ErrorReason);
                    }

                    CdIsolatedVerifyResult res2 = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (!res2.Success || rtCleanupMinusOne.StartedPids.Count != 2 ||
                        rtCleanupMinusOne.LastInspectPid != 91002)
                    {
                        throw new InvalidOperationException("Fail case 33c-1 worker reuse check failed: starts=" +
                            rtCleanupMinusOne.StartedPids.Count + " lastPid=" + rtCleanupMinusOne.LastInspectPid);
                    }
                }

                // 33c-2: Cleanup non-zero remaining docs (> 0) must fail closed and quarantine worker.
                var rtCleanupRemaining = new FakeCdWorkerRuntimeForSelfTest();
                rtCleanupRemaining.OnGetDocuments = (pass, pid, itemDir) =>
                {
                    if (pass == 1) return (true, 0, new List<CdWorkerDocSnapshot>(), "");
                    return (true, 1, new List<CdWorkerDocSnapshot>
                    {
                        new CdWorkerDocSnapshot { ReadSucceeded = true, DocType = 3, Path = Path.Combine(itemDir, "dummy_test.SLDDRW"), Title = "dummy_test.SLDDRW" }
                    }, "");
                };
                using (var v = new CdIsolatedVisibleFlatSideVerifier(null, rtCleanupRemaining, "dummy_sw.exe"))
                {
                    CdIsolatedVerifyResult res = v.VerifyView(dummyDrawing, "Sheet1", "Drawing View1", "", null);
                    if (res.Success || !res.SafetyViolation || !res.ErrorReason.StartsWith("ISOLATED_CLEANUP_FAILED") ||
                        res.QuarantinedWorkerPid != 91001 || !rtCleanupRemaining.TerminatedPids.Contains(91001))
                    {
                        throw new InvalidOperationException("Fail case 33c-2 remainingDocs>0: " + res.ErrorReason);
                    }
                }

                // 33d: CheckDrawingBom view verdict NEVER becomes OK when isolated audit/cleanup fails,
                // even when Working Copy says OK, under both Pilot OFF and Pilot ON.
                var failedIsoProbe = new CdDirectFlatSideProbe
                {
                    WorkerMode = "LIVE_HIDDEN",
                    IsolatedWorkerAttempted = true,
                    IsolatedWorkerSucceeded = false,
                    IsolatedWorkerSafetyViolation = true,
                    IsolatedWorkerErrorReason = "ISOLATED_CLEANUP_FAILED: POST_CLOSE_ENUM_FAILED",
                    IsolatedWorkerQuarantinedPid = 91001
                };
                var wcCleanOk = new FlatDrawingViewSideResult
                {
                    ViewName = "Drawing View1",
                    Configuration = "Default",
                    DisplayState = "Default",
                    PinkFacingViewer = false,
                    Message = "WorkingCopy matched 表"
                };
                var directUnknown = new FlatDrawingViewSideResult
                {
                    ViewName = "Drawing View1",
                    Configuration = "Default",
                    DisplayState = "Default",
                    PinkFacingViewer = null,
                    Message = "Direct unknown"
                };
                var fakeDecisionPilotOn = CdFlatSidePolicyDecision.Of(
                    CdFlatSideChoice.UseDirectRead,
                    false,
                    "PILOT_DIRECT_VERIFIED",
                    "Synthetic decision");
                var fakeDecisionPilotOff = CdFlatSidePolicyDecision.Of(
                    CdFlatSideChoice.UseWorkingCopy,
                    false,
                    "SHADOW_LEGACY",
                    "Synthetic shadow fallback");
                var directHiddenColor = new FlatDrawingViewSideResult
                {
                    ViewName = "Drawing View1",
                    Configuration = "Default",
                    DisplayState = "Default",
                    PinkFacingViewer = false,
                    Message = "Direct hidden body matched 表"
                };
                foreach (CdFlatSidePolicyDecision dCase in new[] { fakeDecisionPilotOn, fakeDecisionPilotOff })
                {
                    FlatDrawingViewSideResult resolvedSide = CdResolveViewSideOutcome(
                        directUnknown, wcCleanOk, failedIsoProbe, new CdWorkingCopyBlockAssessment(), dCase);
                    bool? auditDirectPink = CdResolveAuditDirectPink(directHiddenColor, failedIsoProbe);
                    string value = CdFormatFlatSideValue("表", resolvedSide.PinkFacingViewer, auditDirectPink);
                    if (CompareFlatSideMarker("表", resolvedSide.PinkFacingViewer) != DrawingBomCheckStatus.Warning ||
                        auditDirectPink.HasValue ||
                        !resolvedSide.Message.Contains("Không xác minh được mặt trải trên bản sao bản vẽ.") ||
                        value != "Nhãn 表 · Chưa rõ mặt")
                    {
                        throw new InvalidOperationException("Fail case 33d verdict block: " + resolvedSide.Message);
                    }
                }

                LogDebug("[SELFTEST PASS] case=33_ISOLATED_WORKER_SAFETY_AUDIT_CLEANUP_GUARDS");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private sealed class FakeCdWorkerRuntimeForSelfTest : ICdWorkerRuntime
        {
            private int _nextPid = 91000;
            private int? _pid;
            private int _getDocsCallInAttempt;
            private string _currentItemDir = "";

            public Func<int, int, string, (bool ok, int reportedCount, List<CdWorkerDocSnapshot> docs, string err)> OnGetDocuments { get; set; }
            public List<int> StartedPids { get; } = new List<int>();
            public List<int> TerminatedPids { get; } = new List<int>();
            public List<string> QuitDocTargets { get; } = new List<string>();
            public List<string> CloseDocTargets { get; } = new List<string>();
            public int CloseAllCallCount { get; private set; }
            public int ExitAppCallCount { get; private set; }
            public int LastInspectPid { get; private set; }

            public bool HasWorker => _pid.HasValue;
            public int? WorkerPid => _pid;
            public ISldWorks LiveApp => null;

            public bool IsWorkerAlive() => _pid.HasValue;

            public void EnsureWorker(string swExePath, Action<string> log, HashSet<int> ownedPids, Action<string> quarantineCallback)
            {
                if (!_pid.HasValue)
                {
                    _pid = ++_nextPid;
                    ownedPids.Add(_pid.Value);
                    StartedPids.Add(_pid.Value);
                    _getDocsCallInAttempt = 0;
                }
            }

            public bool TryGetDocuments(out int reportedCount, out List<CdWorkerDocSnapshot> docs, out string error)
            {
                _getDocsCallInAttempt++;
                if (OnGetDocuments != null)
                {
                    var r = OnGetDocuments(_getDocsCallInAttempt, _pid ?? 0, _currentItemDir);
                    reportedCount = r.reportedCount;
                    docs = r.docs ?? new List<CdWorkerDocSnapshot>();
                    error = r.err ?? "";
                    return r.ok;
                }
                reportedCount = 0;
                docs = new List<CdWorkerDocSnapshot>();
                error = "";
                return true;
            }

            public void CopyAndRepointPartDependencies(string origDrawingPath, string drwCopyPath, string itemTempDir, string expectedPartPath, out string expectedTempPartPath)
            {
                _currentItemDir = itemTempDir;
                expectedTempPartPath = "";
            }

            public void SafeSetDocumentVisible(bool visible) { }
            public void KeepWorkerWindowHidden() { }
            public bool TrySetCurrentWorkingDirectory(string dirPath) => true;

            public bool TryOpenDrawing(string drwCopyPath, out int openErr, out int openWarn, out string openErrorDetail)
            {
                _currentItemDir = Path.GetDirectoryName(drwCopyPath) ?? "";
                openErr = 0;
                openWarn = 0;
                openErrorDetail = "";
                return true;
            }

            public bool TryResolveAndInspect(
                string sheetName, string viewName, string itemTempDir, string expectedTempPartPath,
                CdIsolatedInspectDelegate inspectDelegate, Stopwatch stepSw, string drawingPath, Action<string> log,
                out FlatDrawingViewSideResult sideResult, out CdDirectFlatSideProbe probe, out string errorReason, out bool isUnexpectedRefViolation)
            {
                LastInspectPid = _pid ?? 0;
                errorReason = "";
                isUnexpectedRefViolation = false;
                probe = new CdDirectFlatSideProbe
                {
                    WorkerMode = "ISOLATED_VISIBLE_COPY",
                    BodyResolutionMethod = "VISIBLE_ENTITIES2",
                    Geom2DAvailable = true,
                    Geom2DVerified = true
                };
                sideResult = new FlatDrawingViewSideResult
                {
                    ViewName = "Drawing View1",
                    Configuration = "Default",
                    DisplayState = "Default",
                    PinkFacingViewer = false,
                    Message = "Synthetic isolated inspect"
                };
                return true;
            }

            public bool TryQuitDoc(string title, out string error)
            {
                QuitDocTargets.Add(title ?? "");
                error = "";
                return true;
            }

            public bool TryCloseDoc(string title, out string error)
            {
                CloseDocTargets.Add(title ?? "");
                error = "";
                return true;
            }

            public bool TryCloseAllDocuments(bool includeUnsaved, out string error)
            {
                CloseAllCallCount++;
                error = "";
                return true;
            }

            public void GracefulExitIfClean()
            {
                ExitAppCallCount++;
                _pid = null;
            }

            public void DetachComReferenceOnly()
            {
                _pid = null;
            }

            public bool TerminateOwnedProcessOnly(int pid, HashSet<int> ownedPids, Action<string> log)
            {
                if (pid <= 0 || ownedPids == null || !ownedPids.Contains(pid))
                    return false;
                TerminatedPids.Add(pid);
                if (_pid == pid) _pid = null;
                return true;
            }
        }

        private static void RunWidthLengthSelfTests()
        {
            // WL Case 1: W nhập tay nhưng đúng giá trị -> OK
            var wl01 = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "68.3",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl01.Status != DrawingBomCheckStatus.OK ||
                wl01.DrawingValue != "68.3" ||
                wl01.BomValue != "68.3" ||
                wl01.Message != "Drawing: 68.3 | Part 3D: 68.3 — Giá trị W trên Drawing và Part 3D khớp nhau.")
            {
                throw new InvalidOperationException("Fail WL Case 01: " + wl01.Status + " | " + wl01.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_01_W_MANUAL_MATCH_OK message=\"" + wl01.Message + "\"");

            // WL Case 2: L nhập tay nhưng đúng giá trị -> OK
            var wl02 = CompareWidthLengthField(
                "L", "1810.0",
                hasVerifiedPartValue: true, partRawValue: "1810.0",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl02.Status != DrawingBomCheckStatus.OK ||
                wl02.DrawingValue != "1810.0" ||
                wl02.BomValue != "1810.0" ||
                wl02.Message != "Drawing: 1810.0 | Part 3D: 1810.0 — Giá trị L trên Drawing và Part 3D khớp nhau.")
            {
                throw new InvalidOperationException("Fail WL Case 02: " + wl02.Status + " | " + wl02.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_02_L_MANUAL_MATCH_OK message=\"" + wl02.Message + "\"");

            // WL Case 3: W có link và đúng giá trị -> OK
            var wl03 = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "68.3",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl03.Status != DrawingBomCheckStatus.OK ||
                wl03.Message != "Drawing: 68.3 | Part 3D: 68.3 — Giá trị W trên Drawing và Part 3D khớp nhau.")
            {
                throw new InvalidOperationException("Fail WL Case 03: " + wl03.Status + " | " + wl03.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_03_W_LINKED_MATCH_OK message=\"" + wl03.Message + "\"");

            // WL Case 4: L có link và đúng giá trị -> OK
            var wl04 = CompareWidthLengthField(
                "L", "1810.0",
                hasVerifiedPartValue: true, partRawValue: "1810.0",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl04.Status != DrawingBomCheckStatus.OK ||
                wl04.Message != "Drawing: 1810.0 | Part 3D: 1810.0 — Giá trị L trên Drawing và Part 3D khớp nhau.")
            {
                throw new InvalidOperationException("Fail WL Case 04: " + wl04.Status + " | " + wl04.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_04_L_LINKED_MATCH_OK message=\"" + wl04.Message + "\"");

            // WL Case 5: W có link nhưng khác Drawing -> WARNING
            var wl05 = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "70.0",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl05.Status != DrawingBomCheckStatus.Warning ||
                wl05.Message != "Drawing: 68.3 | Part 3D: 70.0 — Giá trị W trên Drawing khác Custom Property của Part 3D.")
            {
                throw new InvalidOperationException("Fail WL Case 05: " + wl05.Status + " | " + wl05.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_05_W_LINKED_MISMATCH_WARNING message=\"" + wl05.Message + "\"");

            // WL Case 6: L có link nhưng khác Drawing -> WARNING
            var wl06 = CompareWidthLengthField(
                "L", "1810.0",
                hasVerifiedPartValue: true, partRawValue: "1825.0",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl06.Status != DrawingBomCheckStatus.Warning ||
                wl06.Message != "Drawing: 1810.0 | Part 3D: 1825.0 — Giá trị L trên Drawing khác Custom Property của Part 3D.")
            {
                throw new InvalidOperationException("Fail WL Case 06: " + wl06.Status + " | " + wl06.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_06_L_LINKED_MISMATCH_WARNING message=\"" + wl06.Message + "\"");

            // WL Case 7: Drawing đúng với BOM nhưng khác Part -> WARNING (không dùng BOM thay thế Part 3D)
            var wl07 = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "70.0",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                hasIndependentBomValue: true, bomRawValue: "68.3");
            if (wl07.Status != DrawingBomCheckStatus.Warning ||
                !wl07.Message.Contains("Giá trị W trên Drawing khác Custom Property của Part 3D"))
            {
                throw new InvalidOperationException("Fail WL Case 07: " + wl07.Status + " | " + wl07.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_07_DRAWING_MATCHES_BOM_DIFFERS_PART_WARNING message=\"" + wl07.Message + "\"");

            // WL Case 8: Drawing đúng với Part nhưng khác BOM (khi BOM có giá trị riêng) -> WARNING
            var wl08 = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "68.3",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                hasIndependentBomValue: true, bomRawValue: "70.0");
            if (wl08.Status != DrawingBomCheckStatus.Warning ||
                !wl08.Message.Contains("khác giá trị cột W trong BOM"))
            {
                throw new InvalidOperationException("Fail WL Case 08: " + wl08.Status + " | " + wl08.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_08_DRAWING_MATCHES_PART_DIFFERS_BOM_WARNING message=\"" + wl08.Message + "\"");

            // WL Case 9: Không đọc được Drawing W/L -> WARNING
            var wl09 = CompareWidthLengthField(
                "W", "",
                hasVerifiedPartValue: true, partRawValue: "68.3",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl09.Status != DrawingBomCheckStatus.Warning ||
                wl09.Message != "Drawing: Chưa đọc được | Part 3D: 68.3 — Chưa thể xác minh giá trị W trên Drawing.")
            {
                throw new InvalidOperationException("Fail WL Case 09: " + wl09.Status + " | " + wl09.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_09_DRAWING_UNREADABLE_WARNING message=\"" + wl09.Message + "\"");

            // WL Case 10: Không đọc được Part hoặc Configuration -> WARNING
            var wl10 = CompareWidthLengthField(
                "L", "1810.0",
                hasVerifiedPartValue: false, partRawValue: "",
                partSource: "REFERENCED_MODEL_NOT_LOADED", partIsLinked: false,
                hasIndependentBomValue: true, bomRawValue: "1810.0");
            if (wl10.Status != DrawingBomCheckStatus.Warning ||
                wl10.Message != "Drawing: 1810.0 | Part 3D: Chưa đọc được — Chưa thể xác minh giá trị L của Part 3D.")
            {
                throw new InvalidOperationException("Fail WL Case 10: " + wl10.Status + " | " + wl10.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_10_PART_OR_CONFIG_UNREADABLE_WARNING message=\"" + wl10.Message + "\"");

            // WL Case 11: Giá trị số tương đương 1810 và 1810.0 -> OK
            var wl11 = CompareWidthLengthField(
                "L", "1810.0",
                hasVerifiedPartValue: true, partRawValue: "1810",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|MANUAL", partIsLinked: false,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl11.Status != DrawingBomCheckStatus.OK ||
                wl11.DrawingValue != "1810.0" ||
                wl11.BomValue != "1810.0")
            {
                throw new InvalidOperationException("Fail WL Case 11: " + wl11.Status + " | " + wl11.Message);
            }
            LogDebug("[SELFTEST PASS] case=WL_11_EQUIVALENT_NUMERIC_1810_AND_1810_0_OK message=\"" + wl11.Message + "\"");

            // WL Case 12: Kiểm tra dung sai 0.01 mm và làm tròn biên (không bỏ sót sai lệch thật như 68.21 vs 68.29 hoặc 68.3 vs 68.32)
            var wl12WithinTol = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "68.305",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            var wl12CeilingTrap = CompareWidthLengthField(
                "W", "68.21",
                hasVerifiedPartValue: true, partRawValue: "68.29",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            var wl12OutsideTol = CompareWidthLengthField(
                "W", "68.3",
                hasVerifiedPartValue: true, partRawValue: "68.32",
                partSource: "SHEET_VIEW:Drawing View1|CONFIG:Default|LINKED", partIsLinked: true,
                hasIndependentBomValue: false, bomRawValue: "");
            if (wl12WithinTol.Status != DrawingBomCheckStatus.OK ||
                wl12CeilingTrap.Status != DrawingBomCheckStatus.Warning ||
                wl12OutsideTol.Status != DrawingBomCheckStatus.Warning)
            {
                throw new InvalidOperationException(
                    "Fail WL Case 12: withinTol=" + wl12WithinTol.Status +
                    " ceilingTrap=" + wl12CeilingTrap.Status +
                    " outsideTol=" + wl12OutsideTol.Status);
            }
            LogDebug("[SELFTEST PASS] case=WL_12_TOLERANCE_AND_BOUNDARY_ROUNDING withinTol=OK ceilingTrap=Warning outsideTol=Warning");
        }

        private static void RunUnitSummaryTableSelfTests()
        {
            var unitTable = new TableDiagnosticInfo
            {
                Index = 1,
                RowCount = 2,
                ColumnCount = 3
            };
            unitTable.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 0, DisplayedText = "合番", ApiDisplayedText = "合番", RawText = "合番" });
            unitTable.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 1, DisplayedText = "数量", ApiDisplayedText = "数量", RawText = "数量" });
            unitTable.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 2, DisplayedText = "重量", ApiDisplayedText = "重量", RawText = "重量" });
            unitTable.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 0, DisplayedText = "", ApiDisplayedText = "", RawText = "$PRPSHEET:\"合番\"" });
            unitTable.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 1, DisplayedText = "", ApiDisplayedText = "", RawText = "$PRPSHEET:\"数量\"" });
            unitTable.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 2, DisplayedText = "(kg)", ApiDisplayedText = "(kg)", RawText = "$PRPSHEET:\"重量\" (kg)" });

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "合番", "SB-1" },
                { "数量", "2" },
                { "重量", "61.65" }
            };

            ResolveAssemblyTableCellsCore(
                new List<TableDiagnosticInfo> { unitTable },
                (raw, propName) => props.ContainsKey(propName) ? props[propName] : "");

            int headerRow = FindAssemblySummaryHeaderRow(unitTable);
            int dataRow = FindAssemblySummaryDataRow(unitTable, headerRow, "SB-1");
            string gobanCellText = CleanTableCellText(GetTableCellText(unitTable, dataRow, 0));
            string qtyCellText = CleanTableCellText(GetTableCellText(unitTable, dataRow, 1));
            string weightCellText = CleanTableCellText(GetTableCellText(unitTable, dataRow, 2));

            if (headerRow != 0 || dataRow != 1 ||
                gobanCellText != "SB-1" ||
                qtyCellText != "2" ||
                weightCellText != "61.65" ||
                !AreAssemblyValuesEquivalent("合番", gobanCellText, "SB-1") ||
                !AreAssemblyValuesEquivalent("重量", weightCellText, "61.65"))
            {
                throw new InvalidOperationException("Fail case 42: UNIT summary table cell resolution failed");
            }
            LogDebug("[SELFTEST PASS] case=42_UNIT_SUMMARY_TABLE_LINK_RESOLVED goban=" + gobanCellText + " qty=" + qtyCellText + " weight=" + weightCellText);

            // --- Case 43: Multi-Goban Shared UNIT Drawing (K1 + K3, shared ComponentSignature) -> ALL OK ---
            string sigK1 = BuildCanonicalComponentSignature(new[]
            {
                Tuple.Create(@"D:\Test\4425-04-TI-K1-ks1.SLDPRT", "Default<ﾏｼﾝ加工>"),
                Tuple.Create(@"D:\Test\4425-04-TI-K1-sutaddo.SLDPRT", "Default<ﾏｼﾝ加工>")
            });
            string sigK3 = BuildCanonicalComponentSignature(new[]
            {
                Tuple.Create(@"D:\Test\4425-04-TI-K1-sutaddo.SLDPRT", "Default<ﾏｼﾝ加工>"),
                Tuple.Create(@"D:\Test\4425-04-TI-K1-ks1.SLDPRT", "Default<ﾏｼﾝ加工>")
            });
            string sigK2 = BuildCanonicalComponentSignature(new[]
            {
                Tuple.Create(@"D:\Test\4425-04-TI-K2-ks1.SLDPRT", "Default<ﾏｼﾝ加工>"),
                Tuple.Create(@"D:\Test\4425-04-TI-K2-sutaddo.SLDPRT", "Default<ﾏｼﾝ加工>")
            });
            if (string.IsNullOrWhiteSpace(sigK1) || sigK1 != sigK3 || sigK1 == sigK2)
                throw new InvalidOperationException("Fail case 43: canonical component signature mismatch");

            var idx43 = new UnitAssemblyIndex();
            var recK1 = new UnitAssemblyRecord
            {
                BomRowIndex = 40, ComponentName = "4425-02-TI-K1",
                AssemblyPath = @"D:\Test\4425-02-TI-K1.SLDASM", DrawingPath = @"D:\Test\4425-02-TI-K1.SLDDRW",
                Goban = "K1", Weight = "1.31", BomQuantity = "1",
                ComponentSignature = sigK1, HasComponentSignature = true
            };
            var recK2 = new UnitAssemblyRecord
            {
                BomRowIndex = 41, ComponentName = "4425-02-TI-K2",
                AssemblyPath = @"D:\Test\4425-02-TI-K2.SLDASM", DrawingPath = @"D:\Test\4425-02-TI-K2.SLDDRW",
                Goban = "K2", Weight = "1.30", BomQuantity = "1",
                ComponentSignature = sigK2, HasComponentSignature = true
            };
            var recK3 = new UnitAssemblyRecord
            {
                BomRowIndex = 42, ComponentName = "4425-02-TI-K3",
                AssemblyPath = @"D:\Test\4425-02-TI-K3.SLDASM", DrawingPath = "",
                Goban = "K3", Weight = "1.31", BomQuantity = "1",
                ComponentSignature = sigK3, HasComponentSignature = true
            };
            idx43.Add(recK1);
            idx43.Add(recK2);
            idx43.Add(recK3);

            var sharedTable43 = new TableDiagnosticInfo { Index = 1, RowCount = 3, ColumnCount = 3, X = 0.219, Y = 0.031 };
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 0, DisplayedText = "合番", ApiDisplayedText = "合番", RawText = "合番", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 1, DisplayedText = "重量/1ﾕﾆｯﾄ", ApiDisplayedText = "重量/1ﾕﾆｯﾄ", RawText = "重量/1ﾕﾆｯﾄ", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 2, DisplayedText = "数量", ApiDisplayedText = "数量", RawText = "数量", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 0, DisplayedText = "", ApiDisplayedText = "", RawText = "$PRPSHEET:\"合番\"", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 1, DisplayedText = "(kg)", ApiDisplayedText = "(kg)", RawText = "$PRPSHEET:\"重量\"(kg)", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 2, DisplayedText = "", ApiDisplayedText = "", RawText = "$PRPSHEET:\"Qty\"", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 0, DisplayedText = "K3", ApiDisplayedText = "K3", RawText = "K3", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 1, DisplayedText = "(kg)", ApiDisplayedText = "(kg)", RawText = "$PRPSHEET:\"重量\"(kg)", X = 0.219, Y = 0.031 });
            sharedTable43.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 2, DisplayedText = "", ApiDisplayedText = "", RawText = "$PRPSHEET:\"Qty\"", X = 0.219, Y = 0.031 });

            var k1Props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "合番", "K1" }, { "重量", "1.31" }, { "Qty", "1" }
            };
            ResolveAssemblyTableCellsCore(
                new List<TableDiagnosticInfo> { sharedTable43 },
                (raw, propName) => k1Props.ContainsKey(propName) ? k1Props[propName] : "");

            var item43 = new DrawingCheckItemResult { BomRowIndex = 40, Component = "4425-02-TI-K1", PartPath = recK1.AssemblyPath, DrawingPath = recK1.DrawingPath };
            var data43 = new DrawingDisplayedData();
            var cov43 = new Dictionary<string, List<UnitDrawingCoverageEntry>>(StringComparer.OrdinalIgnoreCase);
            var reg43 = new List<UnitDrawingCoverageEntry>();
            EvaluateAssemblySummaryTableCore(item43, data43, sharedTable43, recK1, idx43, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cov43, reg43);
            AttachAssemblyDrawingLocations(item43, data43);
            SyncUnitCoverageFieldLocations(item43, reg43);
            FinalizeItemResult(item43, "Assembly");

            if (item43.Status != DrawingBomCheckStatus.OK ||
                item43.Fields.Count != 7 ||
                !item43.Fields.Any(f => f.FieldName == "ASM:合番一覧" && f.DrawingValue == "K1 / K3" && f.Status == DrawingBomCheckStatus.OK) ||
                !item43.Fields.Any(f => f.FieldName == "ASM:合番 [K3]" && f.Status == DrawingBomCheckStatus.OK && f.HasDrawingLocation) ||
                !item43.Fields.Any(f => f.FieldName == "ASM:重量 [K3]" && f.Status == DrawingBomCheckStatus.OK) ||
                !item43.Fields.Any(f => f.FieldName == "ASM:数量 [K3]" && f.Status == DrawingBomCheckStatus.OK) ||
                !cov43.ContainsKey("K1") || !cov43.ContainsKey("K3") || cov43["K3"][0].RowFields.Count != 3)
            {
                throw new InvalidOperationException("Fail case 43: multi-Goban K1+K3 OK verification failed: status=" + item43.Status + " fields=" + item43.Fields.Count);
            }
            LogDebug("[SELFTEST PASS] case=43_UNIT_MULTI_GOBAN_K1_K3_OK fields=" + item43.Fields.Count);

            // --- Case 44: Secondary row K3 has $PRPSHEET:"Qty" (=1 from K1) while BOM(K3)=2 -> NG ---
            recK3.BomQuantity = "2";
            var item44 = new DrawingCheckItemResult { BomRowIndex = 40, Component = "4425-02-TI-K1", PartPath = recK1.AssemblyPath, DrawingPath = recK1.DrawingPath };
            EvaluateAssemblySummaryTableCore(item44, new DrawingDisplayedData(), sharedTable43, recK1, idx43, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null);
            FinalizeItemResult(item44, "Assembly");
            DrawingBomFieldResult qtyK3Field44 = item44.Fields.FirstOrDefault(f => f.FieldName == "ASM:数量 [K3]");
            if (item44.Status != DrawingBomCheckStatus.NG ||
                qtyK3Field44 == null || qtyK3Field44.Status != DrawingBomCheckStatus.NG ||
                !qtyK3Field44.Message.Contains("$PRPSHEET"))
            {
                throw new InvalidOperationException("Fail case 44: secondary linked qty mismatch did not produce NG");
            }
            recK3.BomQuantity = "1";
            LogDebug("[SELFTEST PASS] case=44_UNIT_MULTI_GOBAN_SECONDARY_QTY_MISMATCH_NG");

            // --- Case 45: Rounded mass display equivalence ---
            if (!AreDisplayedMassValuesEquivalent("1.3(kg)", "1.31") ||
                !AreDisplayedMassValuesEquivalent("1.0(kg)", "0.95") ||
                !AreDisplayedMassValuesEquivalent("5.9(kg)", "5.86") ||
                !AreDisplayedMassValuesEquivalent("4.2(kg)", "4.23") ||
                !AreAssemblyValuesEquivalent("重量 [K3]", "1.3(kg)", "1.31") ||
                AreDisplayedMassValuesEquivalent("1.4(kg)", "1.31") ||
                AreDisplayedMassValuesEquivalent("1.30(kg)", "1.31"))
            {
                throw new InvalidOperationException("Fail case 45: rounded mass display equivalence check failed");
            }
            LogDebug("[SELFTEST PASS] case=45_UNIT_MULTI_GOBAN_ROUNDED_MASS");

            // --- Case 46: Orphan Goban (K9) and Duplicate Goban (K1 twice) -> NG ---
            var badTable46 = new TableDiagnosticInfo { Index = 1, RowCount = 4, ColumnCount = 3 };
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 0, DisplayedText = "合番", RawText = "合番" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 1, DisplayedText = "重量", RawText = "重量" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 2, DisplayedText = "数量", RawText = "数量" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 0, DisplayedText = "K1", RawText = "$PRPSHEET:\"合番\"" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 1, DisplayedText = "1.31", RawText = "1.31" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 2, DisplayedText = "1", RawText = "1" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 0, DisplayedText = "K9", RawText = "K9" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 1, DisplayedText = "1.3(kg)", RawText = "1.3(kg)" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 2, DisplayedText = "1", RawText = "1" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 3, Column = 0, DisplayedText = "K1", RawText = "K1" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 3, Column = 1, DisplayedText = "1.31", RawText = "1.31" });
            badTable46.Cells.Add(new TableCellDiagnosticInfo { Row = 3, Column = 2, DisplayedText = "1", RawText = "1" });
            var item46 = new DrawingCheckItemResult { BomRowIndex = 40, Component = "4425-02-TI-K1", PartPath = recK1.AssemblyPath, DrawingPath = recK1.DrawingPath };
            EvaluateAssemblySummaryTableCore(item46, new DrawingDisplayedData(), badTable46, recK1, idx43, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null);
            FinalizeItemResult(item46, "Assembly");
            if (item46.Status != DrawingBomCheckStatus.NG ||
                !item46.Fields.Any(f => f.FieldName == "ASM:合番 [K9]" && f.Status == DrawingBomCheckStatus.NG) ||
                item46.Fields.Count(f => f.FieldName == "ASM:合番 [K1]" && f.Status == DrawingBomCheckStatus.NG) != 1)
            {
                throw new InvalidOperationException("Fail case 46: orphan/duplicate goban did not fail cleanly");
            }
            LogDebug("[SELFTEST PASS] case=46_UNIT_MULTI_GOBAN_ORPHAN_AND_DUPLICATE_NG");

            // --- Case 47: Wrong UNIT K2 (different ComponentSignature) listed on K1.SLDDRW -> NG ---
            var mismatchTable47 = new TableDiagnosticInfo { Index = 1, RowCount = 3, ColumnCount = 3 };
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 0, DisplayedText = "合番", RawText = "合番" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 1, DisplayedText = "重量", RawText = "重量" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 2, DisplayedText = "数量", RawText = "数量" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 0, DisplayedText = "K1", RawText = "$PRPSHEET:\"合番\"" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 1, DisplayedText = "1.31", RawText = "1.31" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 2, DisplayedText = "1", RawText = "1" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 0, DisplayedText = "K2", RawText = "K2" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 1, DisplayedText = "1.30", RawText = "1.30" });
            mismatchTable47.Cells.Add(new TableCellDiagnosticInfo { Row = 2, Column = 2, DisplayedText = "1", RawText = "1" });
            var item47 = new DrawingCheckItemResult { BomRowIndex = 40, Component = "4425-02-TI-K1", PartPath = recK1.AssemblyPath, DrawingPath = recK1.DrawingPath };
            EvaluateAssemblySummaryTableCore(item47, new DrawingDisplayedData(), mismatchTable47, recK1, idx43, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null);
            FinalizeItemResult(item47, "Assembly");
            if (item47.Status != DrawingBomCheckStatus.NG ||
                !item47.Fields.Any(f => f.FieldName == "ASM:合番 [K2]" && f.Status == DrawingBomCheckStatus.NG && f.Message.Contains("không dùng chung")))
            {
                throw new InvalidOperationException("Fail case 47: non-shared component secondary UNIT did not fail as NG");
            }
            LogDebug("[SELFTEST PASS] case=47_UNIT_MULTI_GOBAN_COMPONENT_MISMATCH_NG");

            // --- Case 48: Cross-audit warns on H4.SLDDRW when shared-component sibling H5 has no drawing & is missing from H4 table ---
            var singleH4Table = new TableDiagnosticInfo { Index = 1, RowCount = 2, ColumnCount = 3 };
            singleH4Table.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 0, DisplayedText = "合番", RawText = "合番" });
            singleH4Table.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 1, DisplayedText = "重量", RawText = "重量" });
            singleH4Table.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 2, DisplayedText = "数量", RawText = "数量" });
            singleH4Table.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 0, DisplayedText = "K1", RawText = "$PRPSHEET:\"合番\"" });
            singleH4Table.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 1, DisplayedText = "1.31", RawText = "1.31" });
            singleH4Table.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 2, DisplayedText = "1", RawText = "1" });
            var item48 = new DrawingCheckItemResult { BomRowIndex = 40, Component = "4425-02-TI-K1", PartPath = recK1.AssemblyPath, DrawingPath = recK1.DrawingPath };
            var cov48 = new Dictionary<string, List<UnitDrawingCoverageEntry>>(StringComparer.OrdinalIgnoreCase);
            EvaluateAssemblySummaryTableCore(item48, new DrawingDisplayedData(), singleH4Table, recK1, idx43, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cov48);
            FinalizeItemResult(item48, "Assembly");
            ApplyCrossDrawingUnitAudits(new List<DrawingCheckItemResult> { item48 }, idx43, cov48);
            if (item48.Status != DrawingBomCheckStatus.Warning ||
                !item48.Fields.Any(f => f.FieldName == "ASM:共通図・漏れ [K3]" && f.Status == DrawingBomCheckStatus.Warning))
            {
                throw new InvalidOperationException("Fail case 48: missing shared-component sibling warning not emitted");
            }
            LogDebug("[SELFTEST PASS] case=48_UNIT_CROSS_AUDIT_MISSING_SIBLING_WARNING");

            // --- Case 49: Cross-audit flags NG when K3 appears on 2 distinct Drawings ---
            var item49A = new DrawingCheckItemResult { BomRowIndex = 40, Component = "4425-02-TI-K1", PartPath = recK1.AssemblyPath, DrawingPath = recK1.DrawingPath, Status = DrawingBomCheckStatus.OK };
            var item49B = new DrawingCheckItemResult { BomRowIndex = 42, Component = "4425-02-TI-K3", PartPath = recK3.AssemblyPath, DrawingPath = @"D:\Test\4425-02-TI-K3.SLDDRW", Status = DrawingBomCheckStatus.OK };
            var cov49 = new Dictionary<string, List<UnitDrawingCoverageEntry>>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    "K3", new List<UnitDrawingCoverageEntry>
                    {
                        new UnitDrawingCoverageEntry { Goban = "K3", GobanNormalized = "K3", SourceDrawingPath = recK1.DrawingPath },
                        new UnitDrawingCoverageEntry { Goban = "K3", GobanNormalized = "K3", SourceDrawingPath = item49B.DrawingPath }
                    }
                }
            };
            ApplyCrossDrawingUnitAudits(new List<DrawingCheckItemResult> { item49A, item49B }, idx43, cov49);
            if (item49A.Status != DrawingBomCheckStatus.NG || item49B.Status != DrawingBomCheckStatus.NG ||
                !item49A.Fields.Any(f => f.FieldName == "ASM:共通図・重複 [K3]" && f.Status == DrawingBomCheckStatus.NG))
            {
                throw new InvalidOperationException("Fail case 49: duplicate coverage across 2 drawings did not trigger NG");
            }
            LogDebug("[SELFTEST PASS] case=49_UNIT_CROSS_AUDIT_DUPLICATE_COVERAGE_NG");

            // --- Case 50: Single-row UNIT (K2, no shared sibling) keeps exact legacy field names ---
            var singleK2Table = new TableDiagnosticInfo { Index = 1, RowCount = 2, ColumnCount = 3 };
            singleK2Table.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 0, DisplayedText = "合番", RawText = "合番" });
            singleK2Table.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 1, DisplayedText = "重量", RawText = "重量" });
            singleK2Table.Cells.Add(new TableCellDiagnosticInfo { Row = 0, Column = 2, DisplayedText = "数量", RawText = "数量" });
            singleK2Table.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 0, DisplayedText = "K2", RawText = "$PRPSHEET:\"合番\"" });
            singleK2Table.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 1, DisplayedText = "1.30", RawText = "$PRPSHEET:\"重量\"(kg)" });
            singleK2Table.Cells.Add(new TableCellDiagnosticInfo { Row = 1, Column = 2, DisplayedText = "1", RawText = "$PRPSHEET:\"Qty\"" });
            var item50 = new DrawingCheckItemResult { BomRowIndex = 41, Component = "4425-02-TI-K2", PartPath = recK2.AssemblyPath, DrawingPath = recK2.DrawingPath };
            var cov50 = new Dictionary<string, List<UnitDrawingCoverageEntry>>(StringComparer.OrdinalIgnoreCase);
            EvaluateAssemblySummaryTableCore(item50, new DrawingDisplayedData(), singleK2Table, recK2, idx43, new HashSet<string>(StringComparer.OrdinalIgnoreCase), cov50);
            FinalizeItemResult(item50, "Assembly");
            ApplyCrossDrawingUnitAudits(new List<DrawingCheckItemResult> { item50 }, idx43, cov50);
            if (item50.Status != DrawingBomCheckStatus.OK ||
                item50.Fields.Count != 3 ||
                !item50.Fields.Any(f => f.FieldName == "ASM:合番") ||
                !item50.Fields.Any(f => f.FieldName == "ASM:重量") ||
                !item50.Fields.Any(f => f.FieldName == "ASM:数量"))
            {
                throw new InvalidOperationException("Fail case 50: single-row legacy field names regressed");
            }
            LogDebug("[SELFTEST PASS] case=50_UNIT_SINGLE_GOBAN_BACKWARD_COMPAT");
        }
#endif

        private static bool PathsEqualSafe(string first, string second)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(first) &&
                    !string.IsNullOrWhiteSpace(second) &&
                    string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
                        StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private void LogGobanAbDisplayProbe(
            ModelDoc2 drawingModel, List<TableDiagnosticInfo> tables)
        {
            if (tables == null) return;
            string currentDrawingPath = "";
            try { currentDrawingPath = drawingModel.GetPathName() ?? ""; }
            catch { }
            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.RowCount != 1 || table.ColumnCount != 2)
                    continue;
                TableCellDiagnosticInfo label = FindTableCell(table, 0, 0);
                TableCellDiagnosticInfo value = FindTableCell(table, 0, 1);
                if (label == null || value == null ||
                    !string.Equals(CleanTableCellText(label.DisplayedText),
                        "合番", StringComparison.Ordinal))
                    continue;
                LogDebug("[GOBAN AB DISPLAY] mode=" +
                    (strictHiddenBatch ? "STRICT_HIDDEN_BATCH" : "NORMAL_BATCH") +
                    " process=" + Process.GetCurrentProcess().Id +
                    " drawing=\"" + currentDrawingPath + "\"" +
                    " table=" + table.Index +
                    " rawRead=" + value.RawTextReadSucceeded +
                    " raw=\"" + (value.RawText ?? "") + "\"" +
                    " display2=\"" + (value.ApiDisplayedText ?? "") + "\"" +
                    " display2Hidden=\"" + (value.ApiDisplayedTextWithHidden ?? "") + "\"" +
                    " selected=\"" + (value.DisplayedText ?? "") + "\"" +
                    " source=" + (value.ValueSource ?? ""));
            }
        }

        private static List<PartGobanQuantityEntry> ReadPartGobanQuantityEntries(
            List<TableDiagnosticInfo> tables)
        {
            List<PartGobanQuantityEntry> result =
                new List<PartGobanQuantityEntry>();

            if (tables == null)
                return result;

            HashSet<string> dedupe =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.Cells == null || table.Cells.Count == 0)
                    continue;

                int entryCountBeforeTable = result.Count;
                bool foundTypeAInTable = false;

                // -------------------------------------------------------------
                // TYPE A
                //   合番 | 数量
                //   G-5B | 1
                //   M-5B | 1
                // Header có thể nằm ở bất kỳ row/column nào.
                // -------------------------------------------------------------
                for (int headerRow = 0; headerRow < table.RowCount; headerRow++)
                {
                    int gobanCol = FindHeaderColumnInRow(table, headerRow, "合番");
                    int qtyCol = FindHeaderColumnInRow(table, headerRow, "数量");

                    if (gobanCol < 0 || qtyCol < 0 || gobanCol == qtyCol)
                        continue;

                    bool foundData = false;

                    for (int r = headerRow + 1; r < table.RowCount; r++)
                    {
                        TableCellDiagnosticInfo gobanCell =
                            FindTableCell(table, r, gobanCol);
                        TableCellDiagnosticInfo qtyCell =
                            FindTableCell(table, r, qtyCol);

                        string goban =
                            CleanTableCellText(gobanCell?.DisplayedText ?? "");
                        string qty =
                            CleanTableCellText(qtyCell?.DisplayedText ?? "");

                        // Nếu đã vào vùng data mà gặp một row trống hoàn toàn,
                        // coi như block 合番 đã kết thúc để không ăn sang block khác.
                        if (string.IsNullOrWhiteSpace(goban) &&
                            string.IsNullOrWhiteSpace(qty))
                        {
                            if (foundData)
                                break;

                            continue;
                        }

                        // Bỏ qua row header lặp lại hoặc row không có 合番.
                        if (string.IsNullOrWhiteSpace(goban) ||
                            HeaderMatchesLogicalName(goban, "合番"))
                        {
                            continue;
                        }

                        AddPartGobanQuantityEntry(
                            result,
                            dedupe,
                            new PartGobanQuantityEntry
                            {
                                Goban = goban,
                                Quantity = qty,
                                DisplayText = string.IsNullOrWhiteSpace(qty)
                                    ? goban
                                    : goban + " : " + qty.Replace("枚", "").Trim(),
                                Table = table,
                                GobanCell = gobanCell,
                                QuantityCell = qtyCell
                            });

                        foundData = true;
                        foundTypeAInTable = true;
                    }

                    if (foundTypeAInTable)
                        break;
                }

                if (foundTypeAInTable)
                    continue;

                // -------------------------------------------------------------
                // TYPE B/C
                //   合番 | BR-02:35枚      (ngang, template 4185)
                //   合番                  (dọc, template 4120)
                //   M-4A:1
                // Có template đặt cả nhãn và giá trị trong cùng một cell.
                // -------------------------------------------------------------
                foreach (TableCellDiagnosticInfo headerCell in table.Cells)
                {
                    if (headerCell == null ||
                        Regex.IsMatch(headerCell.DisplayedText ?? "", @"\$PRP(?:SHEET|VIEW)?\s*:", RegexOptions.IgnoreCase) ||
                        !HeaderMatchesLogicalName(
                            CleanTableCellText(headerCell.DisplayedText),
                            "合番"))
                    {
                        continue;
                    }

                    string headerText =
                        CleanTableCellText(headerCell.DisplayedText);
                    string inlineValue = Regex.Replace(
                        headerText,
                        @"^.*?合番\s*[:：]?\s*",
                        "");

                    if (TryAddDisplayedGobanEntries(
                            result, dedupe, table, headerCell, inlineValue))
                    {
                        continue;
                    }

                    bool foundValue = false;
                    for (int c = headerCell.Column + 1; c < table.ColumnCount; c++)
                    {
                        TableCellDiagnosticInfo valueCell =
                            FindTableCell(table, headerCell.Row, c);

                        string combined =
                            CleanTableCellText(valueCell?.DisplayedText ?? "");

                        if (IsPartGobanValueBoundary(combined))
                            break;

                        if (!TryAddDisplayedGobanEntries(
                                result, dedupe, table, valueCell, combined))
                        {
                            continue;
                        }

                        foundValue = true;
                        break;
                    }

                    if (foundValue)
                        continue;

                    // Bảng 合番 của template 4120 xếp nhãn và giá trị
                    // thành 2 hàng trong cùng một cột.
                    for (int r = headerCell.Row + 1; r < table.RowCount; r++)
                    {
                        TableCellDiagnosticInfo valueCell =
                            FindTableCell(table, r, headerCell.Column);
                        string combined =
                            CleanTableCellText(valueCell?.DisplayedText ?? "");

                        if (IsPartGobanValueBoundary(combined))
                            break;

                        if (!TryAddDisplayedGobanEntries(
                                result, dedupe, table, valueCell, combined))
                            continue;
                        break;
                    }
                }

                if (result.Count == entryCountBeforeTable &&
                    table.RowCount == 2 && table.ColumnCount == 1)
                {
                    TableCellDiagnosticInfo first = FindTableCell(table, 0, 0);
                    TableCellDiagnosticInfo second = FindTableCell(table, 1, 0);
                    LogDebug(
                        $"[PART GOBAN TABLE MISS] table={table.Index} " +
                        $"cell0=\"{first?.DisplayedText}\" " +
                        $"cell1=\"{second?.DisplayedText}\" " +
                        $"raw0=\"{first?.RawText}\" " +
                        $"raw1=\"{second?.RawText}\"");
                }
            }

            return result;
        }

        private static bool IsPartGobanValueBoundary(string text)
        {
            string value = NormalizeText(CleanTableCellText(text ?? ""))
                .Replace(" ", "").Replace("　", "").Trim();
            foreach (string header in new[] { "合番", "数量", "部品番号", "W", "L", "材質", "板厚", "仕上げ", "重量", "重量/1ユニット" })
                if (string.Equals(value, header, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static bool TryAddDisplayedGobanEntries(
            List<PartGobanQuantityEntry> result, HashSet<string> dedupe,
            TableDiagnosticInfo table, TableCellDiagnosticInfo cell, string text)
        {
            string value = CleanTableCellText(text);
            if (string.IsNullOrWhiteSpace(value) || IsPartGobanValueBoundary(value) ||
                Regex.IsMatch(value, @"\$PRP(?:SHEET|VIEW)?\s*:", RegexOptions.IgnoreCase))
                return false;
            if (TryAddCombinedGobanEntries(result, dedupe, table, cell, value))
                return true;

            // Some title blocks display a code or delivery instruction without
            // a quantity, for example ※単品搬入. Preserve that drawing cell;
            // do not require a colon or derive its value from model/BOM data.
            AddPartGobanQuantityEntry(result, dedupe, new PartGobanQuantityEntry {
                Goban = value, DisplayText = value, Table = table, GobanCell = cell });
            return true;
        }

        private static void AddPartGobanQuantityEntry(
            List<PartGobanQuantityEntry> result,
            HashSet<string> dedupe,
            PartGobanQuantityEntry entry)
        {
            if (result == null || dedupe == null || entry == null)
                return;

            string goban = CleanTableCellText(entry.Goban);
            string qty = CleanTableCellText(entry.Quantity);

            if (string.IsNullOrWhiteSpace(goban))
                return;

            string key =
                NormalizeGobanToken(goban) + "|" +
                NormalizeText(qty);

            if (!dedupe.Add(key))
                return;

            entry.Goban = goban;
            entry.Quantity = qty;
            entry.DisplayText = CleanTableCellText(entry.DisplayText);
            result.Add(entry);
        }

        private static bool TryAddCombinedGobanEntries(
            List<PartGobanQuantityEntry> result,
            HashSet<string> dedupe,
            TableDiagnosticInfo table,
            TableCellDiagnosticInfo cell,
            string text)
        {
            string value = CleanTableCellText(text);
            if (string.IsNullOrWhiteSpace(value))
                return false;

            // A single cell can contain several pairs separated by spaces,
            // line breaks or slashes. Validate the whole cell before adding any.
            MatchCollection matches = Regex.Matches(
                value,
                @"\G[\s/／,，、;；]*(?<pair>(?<goban>[^:：/／,，、;；]+?)\s*[:：]\s*(?<qty>\d+(?:[\.,]\d+)?)\s*枚?)(?=$|[\s/／,，、;；])",
                RegexOptions.IgnoreCase);

            if (matches.Count == 0)
                return false;

            Match last = matches[matches.Count - 1];
            if (!string.IsNullOrWhiteSpace(value.Substring(last.Index + last.Length)))
                return false;

            foreach (Match match in matches)
            {
                if (string.IsNullOrWhiteSpace(match.Groups["goban"].Value))
                    return false;
            }

            foreach (Match match in matches)
            {
                AddPartGobanQuantityEntry(result, dedupe,
                    new PartGobanQuantityEntry
                    {
                        Goban = match.Groups["goban"].Value.Trim(),
                        Quantity = match.Groups["qty"].Value.Trim(),
                        DisplayText = match.Groups["pair"].Value.Trim(),
                        Table = table,
                        GobanCell = cell,
                        QuantityCell = cell
                    });
            }
            return true;
        }

        private static bool TryParseQuantityNumber(
            string text,
            out double value)
        {
            value = 0.0;

            string cleaned =
                CleanTableCellText(text)
                .Replace("枚", "")
                .Replace(",", ".")
                .Trim();

            return double.TryParse(
                cleaned,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value);
        }

        private static string FormatQuantityNumber(double value)
        {
            double rounded = Math.Round(value);
            if (Math.Abs(value - rounded) <= 0.0000001)
            {
                return ((long)rounded).ToString(CultureInfo.InvariantCulture);
            }

            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string NormalizeGobanToken(string text)
        {
            return NormalizeText(text ?? "")
                .Replace(" ", "")
                .Replace("　", "")
                .Replace("：", ":")
                .Trim();
        }

        private static string NormalizeQuantityToken(string text)
        {
            string cleaned = CleanTableCellText(text ?? "")
                .Replace("枚", "")
                .Replace("，", ".")
                .Replace(",", ".")
                .Trim();

            double numeric;
            if (double.TryParse(
                    cleaned,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out numeric))
            {
                return FormatQuantityNumber(numeric);
            }

            return NormalizeText(cleaned);
        }

        private static string ResolvePropertyFromDrawingViews(DrawingDoc drawingDoc, string propName)
        {
            if (drawingDoc == null || string.IsNullOrWhiteSpace(propName))
                return "";

            try
            {
                SolidWorks.Interop.sldworks.View view = drawingDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                while (view != null)
                {
                    ModelDoc2 refModel = view.ReferencedDocument as ModelDoc2;
                    if (refModel != null)
                    {
                        string val = GetModelCustomProperty(refModel, view.ReferencedConfiguration ?? "", propName);
                        if (!string.IsNullOrWhiteSpace(val))
                            return val;
                    }
                    view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
                }
            }
            catch { }

            return "";
        }

        private sealed class HeaderColumnDef
        {
            public string Key { get; set; }
            public NoteDiagnosticInfo HeaderNote { get; set; }
            public double X { get; set; }
            public double MinX { get; set; }
            public double MaxX { get; set; }
        }

        #endregion

        #region Extended Comparison Methods

        private static BomNumberValues GetBomNumberValues(DataGridViewRow row)
        {
            return row != null && row.Cells.Count > 1
                ? row.Cells[1].Tag as BomNumberValues
                : null;
        }

        internal static DrawingBomFieldResult CompareBomNumbers(BomNumberValues values)
        {
            string itemNo = values?.ItemNumber ?? "";
            string partNo = values?.PartNumber ?? "";
            bool missing = string.IsNullOrWhiteSpace(itemNo) || string.IsNullOrWhiteSpace(partNo);
            bool equal = string.Equals(NormalizeText(itemNo), NormalizeText(partNo), StringComparison.OrdinalIgnoreCase);
            return new DrawingBomFieldResult
            {
                FieldName = "INo ↔ 部品番号 (BOM)",
                DrawingValue = itemNo,
                BomValue = partNo,
                Source = "BOM: INo / 部品番号 cùng dòng",
                Status = missing ? DrawingBomCheckStatus.Warning
                    : equal ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.NG,
                Message = missing ? "Không đọc được INo hoặc 部品番号 từ dòng BOM."
                    : equal ? "" : $"Khác biệt trên cùng dòng BOM: INo='{itemNo}' != 部品番号='{partNo}'"
            };
        }

        internal static DrawingBomFieldResult CompareBomGobanTotal(BomNumberValues values)
        {
            string goban = (values?.Goban ?? "").Normalize(System.Text.NormalizationForm.FormKC).Trim();
            string quantity = (values?.Quantity ?? "").Normalize(System.Text.NormalizationForm.FormKC).Replace("枚", "").Trim();
            var field = new DrawingBomFieldResult
            {
                FieldName = "合番合計 ↔ 数量 (BOM)",
                BomValue = values?.Quantity ?? "",
                DrawingValue = "-",
                Source = "BOM: tổng 合番 / 数量 cùng dòng",
                Status = DrawingBomCheckStatus.NotApplicable,
                Message = "Không áp dụng (BOM không có cột hoặc cấu trúc phân bổ số lượng 合番)."
            };

            // Nhóm A1: Không có giá trị 合番 trong dòng BOM
            if (string.IsNullOrWhiteSpace(goban) || goban == "-")
            {
                return field;
            }

            // Consume the complete cell, including multiline and slash-separated
            // entries. Repeated 合番 entries contribute separately to the total.
            MatchCollection entries = Regex.Matches(goban,
                @"\G[\s/,、;]*(?<goban>[^\s:/,、;]+)(?:\s*:\s*|\s+)(?<qty>[0-9]+(?:[.,][0-9]+)?)\s*枚?(?=$|[\s/,、;])");
            if (entries.Count == 0)
            {
                // Phân biệt Nhóm A (ghi chú đơn thuần như ※単品搬入) với Nhóm C (có dấu hiệu phân bổ nhưng sai cú pháp như A:xx, A:?)
                if (HasGobanAllocationIndicator(goban))
                {
                    field.Status = DrawingBomCheckStatus.Warning;
                    field.Message = "Phát hiện dấu hiệu phân bổ số lượng 合番 nhưng cú pháp không hợp lệ: '" + goban + "'.";
                    return field;
                }

                // Nhóm A2: Ô 合番 chỉ chứa ghi chú hoặc mã đơn không có cấu trúc phân bổ số lượng -> Không áp dụng
                return field;
            }

            Match last = entries[entries.Count - 1];
            if (!Regex.IsMatch(goban.Substring(last.Index + last.Length), @"^[\s/,、;]*$"))
            {
                // Nhóm C: Có cấu trúc phân bổ nhưng phần sau bị lỗi cú pháp (ví dụ: "A:2 / B:?" hoặc "A:2 B:?")
                field.Status = DrawingBomCheckStatus.Warning;
                field.Message = "Cú pháp phân bổ số lượng 合番 trong BOM không hợp lệ: '" + goban + "'.";
                return field;
            }

            decimal expected;
            if (!decimal.TryParse(quantity.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out expected))
            {
                field.Status = DrawingBomCheckStatus.Warning;
                field.Message = "BOM có phân bổ 合番 nhưng không đọc được số lượng 数量 hợp lệ: '" + quantity + "'.";
                return field;
            }

            decimal total = 0;
            var terms = new List<string>();
            foreach (Match entry in entries)
            {
                decimal amount;
                if (!decimal.TryParse(entry.Groups["qty"].Value.Replace(',', '.'),
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount))
                {
                    field.Status = DrawingBomCheckStatus.Warning;
                    field.Message = "Không đọc được số lượng của mã 合番: " + entry.Groups["goban"].Value;
                    return field;
                }
                try { total += amount; }
                catch (OverflowException)
                {
                    field.Status = DrawingBomCheckStatus.Warning;
                    field.Message = "Tràn số khi tính tổng số lượng 合番.";
                    return field;
                }
                terms.Add(entry.Groups["goban"].Value + ": " + amount.ToString(CultureInfo.InvariantCulture));
            }
            field.DrawingValue = total.ToString(CultureInfo.InvariantCulture);
            field.Status = total == expected ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.NG;
            field.Message = string.Join(" + ", terms) + " = " + field.DrawingValue
                + "; 数量 BOM = " + quantity
                + (total == expected ? " — khớp." : " — không khớp.");
            return field;
        }

        private static bool HasGobanAllocationIndicator(string normalizedGoban)
        {
            if (string.IsNullOrWhiteSpace(normalizedGoban))
                return false;

            if (normalizedGoban.IndexOf(':') >= 0 ||
                normalizedGoban.IndexOf('枚') >= 0 ||
                normalizedGoban.IndexOf('?') >= 0)
                return true;

            if (Regex.IsMatch(normalizedGoban, @"(?:^|[\s/,、;])[^\s:/,、;]+\s+[0-9]+"))
                return true;

            return false;
        }

        private static DrawingBomFieldResult ComparePartNumber(string drawVal, string bomVal, string source)
        {
            string normDraw = NormalizeText(drawVal);
            string normBom = NormalizeText(bomVal);

            DrawingBomCheckStatus status;
            string msg = "";

            if (string.Equals(normDraw, normBom, StringComparison.OrdinalIgnoreCase))
            {
                status = DrawingBomCheckStatus.OK;
            }
            else
            {
                status = DrawingBomCheckStatus.NG;
                msg = $"Khác biệt: Drawing='{drawVal}' != BOM='{bomVal}'";
            }

            return new DrawingBomFieldResult
            {
                FieldName = "部品番号",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Source = source,
                Status = status,
                Message = msg
            };
        }

        private static ModelPropertyLinkAudit GetPropertyLinkAudit(
            Dictionary<string, ModelPropertyLinkAudit> audits,
            string propertyName)
        {
            ModelPropertyLinkAudit audit;
            return audits != null &&
                   audits.TryGetValue(propertyName, out audit)
                ? audit
                : null;
        }

        private static DrawingBomFieldResult ApplyRequiredPropertyLinkAudit(
            DrawingBomFieldResult field,
            ModelPropertyLinkAudit audit)
        {
            if (field == null || audit == null || !audit.Exists || audit.IsLinked)
                return field;

            string linkMessage =
                "Custom Property '" + audit.PropertyName +
                "' đang là giá trị nhập tay, không có liên kết. Cần kiểm tra trong file chi tiết.";

            if (field.Status == DrawingBomCheckStatus.OK)
                field.Status = DrawingBomCheckStatus.Warning;

            field.Source = "MODEL_PROPERTY_MANUAL";
            field.Message = string.IsNullOrWhiteSpace(field.Message)
                ? linkMessage
                : field.Message + " | " + linkMessage;

            LogDebug(
                "[PROPERTY LINK WARNING] property=\"" + audit.PropertyName +
                "\" scope=\"" + audit.Scope +
                "\" raw=\"" + audit.RawExpression + "\"");

            return field;
        }

        private static DrawingBomFieldResult ApplyStrictPropertyLinkAudit(
            DrawingBomFieldResult field,
            ModelPropertyLinkAudit audit)
        {
            if (field == null || audit == null || !audit.Exists || audit.IsLinked)
                return field;

            string linkMessage =
                "Custom Property '" + audit.PropertyName +
                "' bắt buộc phải LINK nhưng hiện đang là giá trị nhập tay / đã mất link.";

            field.Status = DrawingBomCheckStatus.NG;
            field.Source = "MODEL_PROPERTY_LINK_REQUIRED";
            field.Message = string.IsNullOrWhiteSpace(field.Message)
                ? linkMessage
                : field.Message + " | " + linkMessage;

            LogDebug(
                "[PROPERTY LINK NG] property=\"" + audit.PropertyName +
                "\" scope=\"" + audit.Scope +
                "\" raw=\"" + audit.RawExpression + "\"");

            return field;
        }

        private static bool TryGetBomDimensionCellValue(
            DataGridViewRow row,
            string dimensionHeaderName,
            out string value)
        {
            value = "";
            if (row == null || row.DataGridView == null || string.IsNullOrWhiteSpace(dimensionHeaderName))
                return false;

            for (int c = 0; c < row.DataGridView.Columns.Count; c++)
            {
                string header = NormalizeText(row.DataGridView.Columns[c].HeaderText ?? "");
                if (!string.Equals(header, dimensionHeaderName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string cellText = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(cellText))
                {
                    value = cellText;
                    return true;
                }
            }
            return false;
        }

        private bool TryGetVerifiedPartDimensionProperty(
            DrawingDoc drawing,
            Sheet sheet,
            string sheetName,
            DataGridViewRow bomRow,
            ModelDoc2 fallbackReferencedModel,
            string fallbackReferencedConfiguration,
            string expectedPartPath,
            string propertyName,
            out string value,
            out string source,
            out bool isLinked)
        {
            value = "";
            source = "PART_SOURCE_UNVERIFIED";
            isLinked = false;

            if (string.IsNullOrWhiteSpace(propertyName))
                return false;

            // Priority 1: Verified Sheet CustomPropertyView on current Drawing
            if (drawing != null && sheet != null)
            {
                try
                {
                    string propertyView = sheet.CustomPropertyView ?? "";
                    if (!string.IsNullOrWhiteSpace(propertyView))
                    {
                        SolidWorks.Interop.sldworks.View targetView;
                        string viewReason;
                        if (TryLocateGobanPropertyView(
                                drawing, sheet, sheetName, propertyView,
                                out targetView, out viewReason) &&
                            targetView != null)
                        {
                            ModelDoc2 viewModel = targetView.ReferencedDocument as ModelDoc2;
                            string viewCfg = targetView.ReferencedConfiguration ?? "";
                            string viewName = (targetView.GetName2() ?? "").Trim();
                            if (TryReadVerifiedModelDimensionProperty(
                                    viewModel,
                                    viewCfg,
                                    expectedPartPath,
                                    propertyName,
                                    "SHEET_VIEW:" + viewName,
                                    out value,
                                    out source,
                                    out isLinked))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogDebug("[PART DIM VIEW ERROR] prop=\"" + propertyName + "\" err=" + ex.Message);
                }
            }

            // Priority 2: Primary Referenced Model of Drawing
            if (fallbackReferencedModel != null)
            {
                if (TryReadVerifiedModelDimensionProperty(
                        fallbackReferencedModel,
                        fallbackReferencedConfiguration,
                        expectedPartPath,
                        propertyName,
                        "DRAWING_VIEW_MODEL",
                        out value,
                        out source,
                        out isLinked))
                {
                    return true;
                }
            }

            // Priority 3: BOM Row Component / Snapshot Model
            if (bomRow != null)
            {
                try
                {
                    object tag = bomRow.Tag;
                    var snapshot = tag as BomDrawingReference;
                    if (snapshot != null && swApp != null)
                    {
                        ModelDoc2 compModel = swApp.GetOpenDocumentByName(snapshot.ModelPath ?? "") as ModelDoc2;
                        if (compModel != null &&
                            TryReadVerifiedModelDimensionProperty(
                                compModel,
                                snapshot.Configuration ?? "",
                                expectedPartPath,
                                propertyName,
                                "BOM_SNAPSHOT_MODEL",
                                out value,
                                out source,
                                out isLinked))
                        {
                            return true;
                        }
                    }

                    if (tag is object[] comps && comps.Length > 0)
                    {
                        foreach (object obj in comps)
                        {
                            Component2 comp = obj as Component2;
                            if (comp == null) continue;
                            ModelDoc2 compModel = comp.GetModelDoc2() as ModelDoc2;
                            if (compModel != null &&
                                TryReadVerifiedModelDimensionProperty(
                                    compModel,
                                    comp.ReferencedConfiguration ?? "",
                                    expectedPartPath,
                                    propertyName,
                                    "BOM_COMPONENT_MODEL",
                                    out value,
                                    out source,
                                    out isLinked))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogDebug("[PART DIM BOM MODEL ERROR] prop=\"" + propertyName + "\" err=" + ex.Message);
                }
            }

            return false;
        }

        private static bool TryReadVerifiedModelDimensionProperty(
            ModelDoc2 model,
            string configurationName,
            string expectedPartPath,
            string propertyName,
            string originPrefix,
            out string value,
            out string source,
            out bool isLinked)
        {
            value = "";
            source = originPrefix + "_UNVERIFIED";
            isLinked = false;

            if (model == null)
            {
                source = originPrefix + "_MODEL_NULL";
                return false;
            }

            string modelPath = "";
            try { modelPath = model.GetPathName() ?? ""; }
            catch
            {
                source = originPrefix + "_PATH_API_ERROR";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedPartPath) &&
                !string.IsNullOrWhiteSpace(modelPath) &&
                !PathsEqualSafe(modelPath, expectedPartPath))
            {
                source = "PROPERTY_SOURCE_MODEL_MISMATCH";
                return false;
            }

            string cfg = (configurationName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(cfg))
                cfg = GetSafeActiveConfigurationName(model);

            if (string.IsNullOrWhiteSpace(cfg))
            {
                source = originPrefix + "_CONFIGURATION_UNKNOWN";
                return false;
            }

            string[] scopes = new[] { cfg, "" };
            foreach (string scope in scopes)
            {
                try
                {
                    CustomPropertyManager mgr = model.Extension.get_CustomPropertyManager(scope ?? "");
                    if (mgr == null) continue;

                    string raw;
                    string resolved;
                    bool wasResolved;
                    bool linkedToParent;
                    int getResult = mgr.Get6(
                        propertyName,
                        false,
                        out raw,
                        out resolved,
                        out wasResolved,
                        out linkedToParent);

                    string effective = !string.IsNullOrWhiteSpace(resolved)
                        ? resolved.Trim()
                        : (raw ?? "").Trim();

                    bool exists =
                        getResult == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_ResolvedValue ||
                        !string.IsNullOrWhiteSpace(effective);

                    if (!exists || string.IsNullOrWhiteSpace(effective) || LooksLikeUnresolvedPropertyToken(effective))
                        continue;

                    value = effective;
                    isLinked = linkedToParent || LooksLikePropertyExpression(raw);
                    string scopeLabel = string.IsNullOrWhiteSpace(scope) ? "(DOCUMENT)" : scope;
                    source = originPrefix + "|CONFIG:" + scopeLabel + (isLinked ? "|LINKED" : "|MANUAL");
                    return true;
                }
                catch
                {
                    source = originPrefix + "_GET6_ERROR";
                }
            }

            source = originPrefix + "_PROPERTY_NOT_FOUND";
            return false;
        }

        private static bool LooksLikeUnresolvedPropertyToken(string text)
        {
            string trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0)
                return true;

            return trimmed.IndexOf("$PRP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   string.Equals(trimmed, "###", StringComparison.Ordinal);
        }

        private static bool TryParseDimensionValueMm(string rawText, out double value)
        {
            value = 0.0;
            if (string.IsNullOrWhiteSpace(rawText))
                return false;

            string cleaned = NormalizeText(rawText)
                .Replace(',', '.')
                .Trim();

            if (cleaned.EndsWith("mm", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned.Substring(0, cleaned.Length - 2).Trim();

            return double.TryParse(
                cleaned,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value);
        }

        private static string FormatDimensionDisplayValue(string rawText)
        {
            double parsed;
            if (TryParseDimensionValueMm(rawText, out parsed))
            {
                return Math.Round(parsed, 4)
                    .ToString("0.0###", CultureInfo.InvariantCulture);
            }

            return (rawText ?? "").Trim();
        }

        private static DrawingBomFieldResult CompareWidthLengthField(
            string fieldName,
            string drawingRawValue,
            bool hasVerifiedPartValue,
            string partRawValue,
            string partSource,
            bool partIsLinked,
            bool hasIndependentBomValue,
            string bomRawValue)
        {
            string drawTrimmed = (drawingRawValue ?? "").Trim();
            string partTrimmed = (partRawValue ?? "").Trim();
            string bomTrimmed = (bomRawValue ?? "").Trim();

            double dVal = 0.0;
            bool hasValidDrawing =
                !string.IsNullOrWhiteSpace(drawTrimmed) &&
                !LooksLikeUnresolvedPropertyToken(drawTrimmed) &&
                TryParseDimensionValueMm(drawTrimmed, out dVal);

            double pVal = 0.0;
            bool hasValidPart =
                hasVerifiedPartValue &&
                !string.IsNullOrWhiteSpace(partTrimmed) &&
                !LooksLikeUnresolvedPropertyToken(partTrimmed) &&
                TryParseDimensionValueMm(partTrimmed, out pVal);

            double bVal = 0.0;
            bool hasValidBom =
                hasIndependentBomValue &&
                !string.IsNullOrWhiteSpace(bomTrimmed) &&
                TryParseDimensionValueMm(bomTrimmed, out bVal);

            string drawDisplay = hasValidDrawing
                ? FormatDimensionDisplayValue(drawTrimmed)
                : "Chưa đọc được";

            string partDisplay = hasValidPart
                ? FormatDimensionDisplayValue(partTrimmed)
                : "Chưa đọc được";

            string bomDisplay = hasValidBom
                ? FormatDimensionDisplayValue(bomTrimmed)
                : (hasIndependentBomValue && !string.IsNullOrWhiteSpace(bomTrimmed) ? bomTrimmed : "");

            // Rule 5: Không đọc được một trong hai nguồn (Drawing 2D hoặc Part 3D) -> WARNING, ghi rõ chưa xác minh.
            // Tuyệt đối không dùng BOM để thay thế cho Part 3D khi xác minh Drawing <-> Part 3D.
            if (!hasValidDrawing && !hasValidPart)
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = "Chưa đọc được",
                    BomValue = !string.IsNullOrWhiteSpace(bomDisplay)
                        ? $"Part 3D: Chưa đọc được (BOM: {bomDisplay})"
                        : "Chưa đọc được",
                    Source = "DRAWING_AND_PART_DIMENSION_UNVERIFIED",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = $"Drawing: Chưa đọc được | Part 3D: Chưa đọc được — Chưa thể xác minh giá trị {fieldName} trên Drawing và Part 3D."
                };
            }

            if (!hasValidDrawing)
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = "Chưa đọc được",
                    BomValue = partDisplay,
                    Source = "DRAWING_DIMENSION_UNVERIFIED",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = $"Drawing: Chưa đọc được | Part 3D: {partDisplay} — Chưa thể xác minh giá trị {fieldName} trên Drawing."
                };
            }

            if (!hasValidPart)
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = drawDisplay,
                    BomValue = !string.IsNullOrWhiteSpace(bomDisplay)
                        ? $"Part 3D: Chưa đọc được (BOM: {bomDisplay})"
                        : "Chưa đọc được",
                    Source = "PART_DIMENSION_UNVERIFIED",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = $"Drawing: {drawDisplay} | Part 3D: Chưa đọc được — Chưa thể xác minh giá trị {fieldName} của Part 3D."
                };
            }

            // Cả Drawing 2D và Part 3D đều đã đọc và xác minh được số thực.
            // Quy tắc 1, 2, 6, 7: So sánh giá trị thực với dung sai NumericTolerance (0.01 mm).
            // Không bắt buộc Custom Property W/L trong Part phải có công thức liên kết.
            bool drawMatchesPart = Math.Abs(dVal - pVal) <= NumericTolerance;

            if (hasIndependentBomValue && !string.IsNullOrWhiteSpace(bomTrimmed))
            {
                bool drawMatchesBom = hasValidBom && Math.Abs(dVal - bVal) <= NumericTolerance;
                bool partMatchesBom = hasValidBom && Math.Abs(pVal - bVal) <= NumericTolerance;

                if (drawMatchesPart && drawMatchesBom && partMatchesBom)
                {
                    return new DrawingBomFieldResult
                    {
                        FieldName = fieldName,
                        DrawingValue = drawDisplay,
                        BomValue = partDisplay,
                        Source = "DRAWING_PART_BOM_DIMENSION_MATCH",
                        Status = DrawingBomCheckStatus.OK,
                        Message = $"Drawing: {drawDisplay} | Part 3D: {partDisplay} — Giá trị {fieldName} trên Drawing và Part 3D khớp nhau."
                    };
                }

                if (!drawMatchesPart)
                {
                    return new DrawingBomFieldResult
                    {
                        FieldName = fieldName,
                        DrawingValue = drawDisplay,
                        BomValue = $"{partDisplay} (BOM: {bomDisplay})",
                        Source = "DRAWING_PART_DIMENSION_MISMATCH",
                        Status = DrawingBomCheckStatus.Warning,
                        Message = $"Drawing: {drawDisplay} | Part 3D: {partDisplay} | BOM: {bomDisplay} — Giá trị {fieldName} trên Drawing khác Custom Property của Part 3D."
                    };
                }

                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = drawDisplay,
                    BomValue = $"{partDisplay} (BOM: {bomDisplay})",
                    Source = "DRAWING_PART_BOM_DIMENSION_MISMATCH",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = $"Drawing: {drawDisplay} | Part 3D: {partDisplay} | BOM: {bomDisplay} — Giá trị {fieldName} trên Drawing và Part 3D khớp nhau nhưng khác giá trị cột {fieldName} trong BOM."
                };
            }

            if (drawMatchesPart)
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = drawDisplay,
                    BomValue = partDisplay,
                    Source = "DRAWING_PART_DIMENSION_MATCH",
                    Status = DrawingBomCheckStatus.OK,
                    Message = $"Drawing: {drawDisplay} | Part 3D: {partDisplay} — Giá trị {fieldName} trên Drawing và Part 3D khớp nhau."
                };
            }

            return new DrawingBomFieldResult
            {
                FieldName = fieldName,
                DrawingValue = drawDisplay,
                BomValue = partDisplay,
                Source = "DRAWING_PART_DIMENSION_MISMATCH",
                Status = DrawingBomCheckStatus.Warning,
                Message = $"Drawing: {drawDisplay} | Part 3D: {partDisplay} — Giá trị {fieldName} trên Drawing khác Custom Property của Part 3D."
            };
        }

        private static DrawingBomFieldResult CompareNumericField(string fieldName, string drawVal, string bomVal, string source)
        {
            if (string.IsNullOrWhiteSpace(drawVal))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = "(Trống)",
                    BomValue = FormatOneDecimalRoundUp(bomVal),
                    Source = source,
                    Status = DrawingBomCheckStatus.Warning,
                    Message = $"Không đọc được {fieldName} trên Drawing."
                };
            }

            if (string.IsNullOrWhiteSpace(bomVal))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = FormatOneDecimalRoundUp(drawVal),
                    BomValue = "(Trống)",
                    Source = source,
                    Status = DrawingBomCheckStatus.Warning,
                    Message = $"Không có {fieldName} trong BOM."
                };
            }

            double dVal;
            double bVal;

            bool parsedDraw = double.TryParse(drawVal.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out dVal);
            bool parsedBom = double.TryParse(bomVal.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out bVal);

            if (parsedDraw && parsedBom)
            {
                double dValUp = RoundUpOneDecimal(dVal);
                double bValUp = RoundUpOneDecimal(bVal);

                string formattedDraw = dValUp.ToString("F1", CultureInfo.InvariantCulture);
                string formattedBom = bValUp.ToString("F1", CultureInfo.InvariantCulture);

                if (Math.Abs(dValUp - bValUp) <= 1e-4 || Math.Abs(dVal - bVal) <= NumericTolerance)
                {
                    return new DrawingBomFieldResult
                    {
                        FieldName = fieldName,
                        DrawingValue = formattedDraw,
                        BomValue = formattedBom,
                        Source = source,
                        Status = DrawingBomCheckStatus.OK,
                        Message = (fieldName == "W" || fieldName == "L")
                            ? "Giá trị 2D và 3D giống nhau."
                            : ""
                    };
                }
                else
                {
                    return new DrawingBomFieldResult
                    {
                        FieldName = fieldName,
                        DrawingValue = formattedDraw,
                        BomValue = formattedBom,
                        Source = source,
                        Status = DrawingBomCheckStatus.NG,
                        Message = $"Sai lệch số học ({formattedDraw} != {formattedBom})"
                    };
                }
            }

            string rawFormatDraw = FormatOneDecimalRoundUp(drawVal);
            string rawFormatBom = FormatOneDecimalRoundUp(bomVal);

            if (string.Equals(NormalizeText(rawFormatDraw), NormalizeText(rawFormatBom), StringComparison.OrdinalIgnoreCase))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = rawFormatDraw,
                    BomValue = rawFormatBom,
                    Source = source,
                    Status = DrawingBomCheckStatus.OK,
                    Message = (fieldName == "W" || fieldName == "L")
                        ? "Giá trị 2D và 3D giống nhau."
                        : ""
                };
            }

            return new DrawingBomFieldResult
            {
                FieldName = fieldName,
                DrawingValue = rawFormatDraw,
                BomValue = rawFormatBom,
                Source = source,
                Status = DrawingBomCheckStatus.Warning,
                Message = $"Không thể chuyển đổi số (Drawing: '{drawVal}', BOM: '{bomVal}')"
            };
        }

        private static double RoundUpOneDecimal(double val)
        {
            // Làm tròn LÊN 1 chữ số thập phân (Ceiling to 1 decimal place)
            // Ví dụ: 140.21 -> 140.3, 140.20 -> 140.2
            double rounded4 = Math.Round(val, 4);
            return Math.Ceiling(rounded4 * 10.0) / 10.0;
        }

        private static string FormatOneDecimalRoundUp(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";

            double d;
            if (double.TryParse(value.Replace(',', '.').Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            {
                double rUp = RoundUpOneDecimal(d);
                return rUp.ToString("F1", CultureInfo.InvariantCulture);
            }
            return value.Trim();
        }

        private static DrawingBomFieldResult CompareQuantityField(string drawVal, string bomVal, string source)
        {
            if (string.IsNullOrWhiteSpace(drawVal))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = "数量",
                    DrawingValue = "(Trống)",
                    BomValue = bomVal,
                    Source = source,
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Không đọc được 数量 trên Drawing."
                };
            }

            if (string.IsNullOrWhiteSpace(bomVal))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = "数量",
                    DrawingValue = drawVal,
                    BomValue = "(Trống)",
                    Source = source,
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Không có 数量 trong dòng tương ứng của SolidWorks BOM."
                };
            }

            double dValDouble;
            double bValDouble;

            bool parsedDraw = double.TryParse(drawVal.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out dValDouble);
            bool parsedBom = double.TryParse(bomVal.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out bValDouble);

            if (parsedDraw && parsedBom)
            {
                bool isDrawInt = Math.Abs(dValDouble - Math.Round(dValDouble)) < 1e-6;
                bool isBomInt = Math.Abs(bValDouble - Math.Round(bValDouble)) < 1e-6;

                if (isDrawInt && isBomInt)
                {
                    int dInt = (int)Math.Round(dValDouble);
                    int bInt = (int)Math.Round(bValDouble);

                    if (dInt == bInt)
                    {
                        return new DrawingBomFieldResult
                        {
                            FieldName = "数量",
                            DrawingValue = drawVal,
                            BomValue = bomVal,
                            Source = source,
                            Status = DrawingBomCheckStatus.OK
                        };
                    }
                    else
                    {
                        return new DrawingBomFieldResult
                        {
                            FieldName = "数量",
                            DrawingValue = drawVal,
                            BomValue = bomVal,
                            Source = source,
                            Status = DrawingBomCheckStatus.NG,
                            Message = $"Số lượng không khớp: Drawing={dInt} != BOM={bInt}"
                        };
                    }
                }
                else
                {
                    if (Math.Abs(dValDouble - bValDouble) <= NumericTolerance)
                    {
                        return new DrawingBomFieldResult
                        {
                            FieldName = "数量",
                            DrawingValue = drawVal,
                            BomValue = bomVal,
                            Source = source,
                            Status = DrawingBomCheckStatus.OK
                        };
                    }
                    else
                    {
                        return new DrawingBomFieldResult
                        {
                            FieldName = "数量",
                            DrawingValue = drawVal,
                            BomValue = bomVal,
                            Source = source,
                            Status = DrawingBomCheckStatus.NG,
                            Message = $"Số lượng lẻ không khớp: Drawing={dValDouble} != BOM={bValDouble}"
                        };
                    }
                }
            }

            if (string.Equals(NormalizeText(drawVal), NormalizeText(bomVal), StringComparison.OrdinalIgnoreCase))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = "数量",
                    DrawingValue = drawVal,
                    BomValue = bomVal,
                    Source = source,
                    Status = DrawingBomCheckStatus.OK
                };
            }

            return new DrawingBomFieldResult
            {
                FieldName = "数量",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Source = source,
                Status = DrawingBomCheckStatus.NG,
                Message = $"Số lượng không khớp: Drawing='{drawVal}' != BOM='{bomVal}'"
            };
        }

        private static DrawingBomFieldResult CompareMaterialField(string drawVal, string bomVal)
        {
            string nDraw = NormalizeText(drawVal).TrimEnd('-').Trim();
            string nBom = NormalizeText(bomVal).TrimEnd('-').Trim();

            if (string.IsNullOrWhiteSpace(nDraw) || string.IsNullOrWhiteSpace(nBom))
                return new DrawingBomFieldResult
                {
                    FieldName = "材質", DrawingValue = drawVal ?? "", BomValue = bomVal ?? "", Status = DrawingBomCheckStatus.Warning,
                    Message = string.IsNullOrWhiteSpace(nDraw) ? "Không đọc được 材質 trên Drawing." : "Thiếu 材質 trong BOM / Model để đối chiếu."
                };

            if (string.Equals(nDraw, nBom, StringComparison.OrdinalIgnoreCase))
                return new DrawingBomFieldResult { FieldName = "材質", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.OK };

            return new DrawingBomFieldResult
            {
                FieldName = "材質",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Status = DrawingBomCheckStatus.NG,
                Message = "Vật liệu không khớp"
            };
        }

        private static DrawingBomFieldResult CompareThicknessField(string drawVal, string bomVal)
        {
            if (string.IsNullOrWhiteSpace(drawVal) || string.IsNullOrWhiteSpace(bomVal))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = "板厚", DrawingValue = drawVal ?? "", BomValue = bomVal ?? "", Status = DrawingBomCheckStatus.Warning,
                    Message = string.IsNullOrWhiteSpace(drawVal) ? "Không đọc được 板厚 trên Drawing." : "Thiếu 板厚 trong BOM / Model để đối chiếu."
                };
            }

            double dVal, bVal;
            if (TryParseThicknessMm(drawVal, out dVal) &&
                TryParseThicknessMm(bomVal, out bVal))
            {
                if (Math.Abs(dVal - bVal) <= NumericTolerance)
                {
                    return new DrawingBomFieldResult { FieldName = "板厚", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.OK };
                }
                else
                {
                    return new DrawingBomFieldResult { FieldName = "板厚", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.NG, Message = $"Độ dày lệch: {dVal} != {bVal}" };
                }
            }

            if (string.Equals(NormalizeText(drawVal), NormalizeText(bomVal), StringComparison.OrdinalIgnoreCase))
            {
                return new DrawingBomFieldResult { FieldName = "板厚", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.OK };
            }

            return new DrawingBomFieldResult { FieldName = "板厚", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.NG, Message = "Độ dày không khớp" };
        }

        private static bool TryParseThicknessMm(string text, out double value)
        {
            value = 0.0;
            string compact = Regex.Replace(text ?? "", @"\s+", "");
            Match match = Regex.Match(
                compact,
                @"^(?<value>\d+(?:[.,]\d+)?)(?:t|mm)?$",
                RegexOptions.IgnoreCase);

            if (!match.Success)
            {
                // A material code may precede the final thickness token.
                // Reject text with more than one thickness token.
                match = Regex.Match(
                    compact,
                    @"^.+[-－−](?<value>\d+(?:[.,]\d+)?)t$",
                    RegexOptions.IgnoreCase);
                if (!match.Success ||
                    Regex.Matches(compact, @"\d+(?:[.,]\d+)?t", RegexOptions.IgnoreCase).Count != 1)
                    return false;
            }

            return double.TryParse(
                match.Groups["value"].Value.Replace(',', '.'),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value);
        }

        private static DrawingBomFieldResult CompareGobanField(string drawVal, string bomVal)
        {
            string nDraw = NormalizeText(drawVal);
            string nBom = NormalizeText(bomVal);

            if (string.IsNullOrWhiteSpace(nDraw) && string.IsNullOrWhiteSpace(nBom))
                return new DrawingBomFieldResult { FieldName = "合番", DrawingValue = "-", BomValue = "-", Status = DrawingBomCheckStatus.OK };

            if (string.IsNullOrWhiteSpace(nDraw))
                return new DrawingBomFieldResult { FieldName = "合番", DrawingValue = "(Trống)", BomValue = bomVal, Status = DrawingBomCheckStatus.Warning, Message = "Không đọc được 合番 trên Drawing" };

            if (string.IsNullOrWhiteSpace(nBom))
                return new DrawingBomFieldResult { FieldName = "合番", DrawingValue = drawVal, BomValue = "(Trống)", Status = DrawingBomCheckStatus.Warning, Message = "Không có 合番 trong BOM" };

            // 1. So khớp trực tiếp / normalized text.
            if (string.Equals(nDraw, nBom, StringComparison.OrdinalIgnoreCase))
                return CreateGobanOk(drawVal, bomVal);

            string sDraw = NormalizeGobanToken(nDraw);
            string sBom = NormalizeGobanToken(nBom);
            if (string.Equals(sDraw, sBom, StringComparison.OrdinalIgnoreCase))
                return CreateGobanOk(drawVal, bomVal);

            // 2. Nếu 合番 có kèm 数量 (P2:100, G-5B:1 / M-5B:1...),
            //    bắt buộc so sánh CẢ mã + số lượng. Không được bỏ suffix 数量.
            Dictionary<string, string> drawPairs = ParseGobanQuantityPairs(drawVal);
            Dictionary<string, string> bomPairs = ParseGobanQuantityPairs(bomVal);

            if (drawPairs.Count > 0 || bomPairs.Count > 0)
            {
                if (drawPairs.Count == 0 || bomPairs.Count == 0)
                {
                    return new DrawingBomFieldResult
                    {
                        FieldName = "合番",
                        DrawingValue = drawVal,
                        BomValue = bomVal,
                        Status = DrawingBomCheckStatus.NG,
                        Message = $"合番 không khớp đầy đủ mã + 数量: Drawing='{drawVal}' != BOM='{bomVal}'"
                    };
                }

                if (GobanQuantityPairsEqual(drawPairs, bomPairs))
                {
                    return new DrawingBomFieldResult
                    {
                        FieldName = "合番",
                        DrawingValue = drawVal,
                        BomValue = bomVal,
                        Status = DrawingBomCheckStatus.OK,
                        Message = "合番 và số lượng đi kèm giống nhau."
                    };
                }

                return new DrawingBomFieldResult
                {
                    FieldName = "合番",
                    DrawingValue = drawVal,
                    BomValue = bomVal,
                    Status = DrawingBomCheckStatus.NG,
                    Message = $"合番 hoặc số lượng đi kèm không khớp: Drawing='{drawVal}' != BOM='{bomVal}'"
                };
            }

            // 3. Trường hợp chỉ có mã 合番, có thể nhiều mã, so sánh theo tập mã.
            HashSet<string> drawSet = ParseGobanSet(drawVal);
            HashSet<string> bomSet = ParseGobanSet(bomVal);

            if (drawSet.Count > 0 && drawSet.SetEquals(bomSet))
                return CreateGobanOk(drawVal, bomVal);

            // 4. Compatibility cũ chỉ áp dụng khi CẢ HAI phía KHÔNG chứa dấu ':' quantity.
            //    Tránh lỗi P2 được coi bằng P2:100.
            if (!ContainsGobanQuantitySyntax(drawVal) &&
                !ContainsGobanQuantitySyntax(bomVal))
            {
                string unitDraw = ExtractGobanUnit(sDraw);
                string unitBom = ExtractGobanUnit(sBom);
                if (!string.IsNullOrEmpty(unitDraw) &&
                    !string.IsNullOrEmpty(unitBom) &&
                    string.Equals(unitDraw, unitBom, StringComparison.OrdinalIgnoreCase))
                {
                    return CreateGobanOk(drawVal, bomVal);
                }
            }

            return new DrawingBomFieldResult
            {
                FieldName = "合番",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Status = DrawingBomCheckStatus.NG,
                Message = $"合番 không khớp: Drawing='{drawVal}' != BOM='{bomVal}'"
            };
        }

        private static DrawingBomFieldResult CreateGobanOk(string drawVal, string bomVal)
        {
            return new DrawingBomFieldResult
            {
                FieldName = "合番",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Status = DrawingBomCheckStatus.OK,
                Message = "Giá trị 合番 giống nhau."
            };
        }

        private static Dictionary<string, string> ParseGobanQuantityPairs(string text)
        {
            Dictionary<string, string> result =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string value = NormalizeText(text ?? "");
            if (string.IsNullOrWhiteSpace(value))
                return result;

            MatchCollection matches = Regex.Matches(
                value,
                @"(?<goban>[^:：/／,，、;；\r\n]+?)\s*[:：]\s*(?<qty>\d+(?:[\.,]\d+)?)\s*枚?",
                RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                if (match == null || !match.Success)
                    continue;

                string goban = NormalizeGobanToken(match.Groups["goban"].Value);
                string qty = NormalizeQuantityToken(match.Groups["qty"].Value);

                // Khi các pair nối nhau chỉ bằng khoảng trắng (vd "I.J-5B:2 K-5B:1"),
                // regex có thể nhận phần đầu của match tiếp theo với leading spaces; Trim ở trên xử lý.
                if (string.IsNullOrWhiteSpace(goban) || string.IsNullOrWhiteSpace(qty))
                    continue;

                result[goban] = qty;
            }

            return result;
        }

        private static bool GobanQuantityPairsEqual(
            Dictionary<string, string> left,
            Dictionary<string, string> right)
        {
            if (left == null || right == null || left.Count != right.Count)
                return false;

            foreach (KeyValuePair<string, string> pair in left)
            {
                string rightQty;
                if (!right.TryGetValue(pair.Key, out rightQty))
                    return false;

                if (!string.Equals(
                        NormalizeQuantityToken(pair.Value),
                        NormalizeQuantityToken(rightQty),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ContainsGobanQuantitySyntax(string text)
        {
            return Regex.IsMatch(
                NormalizeText(text ?? ""),
                @"[:：]\s*\d+(?:[\.,]\d+)?\s*枚?",
                RegexOptions.IgnoreCase);
        }

        private static HashSet<string> ParseGobanSet(string text)
        {
            HashSet<string> result =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string value = NormalizeText(text ?? "");
            if (string.IsNullOrWhiteSpace(value))
                return result;

            string[] parts = Regex.Split(
                value,
                @"\s*(?:,|，|、|;|；|/|／|\r?\n)\s*");

            foreach (string part in parts)
            {
                string token = NormalizeGobanToken(part);
                if (!string.IsNullOrWhiteSpace(token))
                    result.Add(token);
            }

            return result;
        }

        private static string ExtractGobanUnit(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            int idx = text.IndexOfAny(new[] { '(', '（', ':', '：' });
            if (idx > 0) return text.Substring(0, idx).Trim();
            return text.Trim();
        }

        private static DrawingBomFieldResult CompareFileNameField(string drawVal, string bomVal)
        {
            string nDraw = PartFileNameStem(NormalizeText(drawVal));
            string nBom = PartFileNameStem(NormalizeText(bomVal));

            if (string.IsNullOrWhiteSpace(nDraw) && string.IsNullOrWhiteSpace(nBom))
                return new DrawingBomFieldResult { FieldName = "部品ファイル名", DrawingValue = "-", BomValue = "-", Status = DrawingBomCheckStatus.OK };

            if (string.IsNullOrWhiteSpace(nDraw))
                return new DrawingBomFieldResult
                {
                    FieldName = "部品ファイル名",
                    BomValue = bomVal,
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Chưa đọc được giá trị hiển thị trong ô Part-ファイル名. Kiểm tra ô tên file ở chân bản vẽ."
                };

            if (string.Equals(nDraw, nBom, StringComparison.OrdinalIgnoreCase))
                return new DrawingBomFieldResult { FieldName = "部品ファイル名", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.OK };

            return new DrawingBomFieldResult
            {
                FieldName = "部品ファイル名",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Status = DrawingBomCheckStatus.NG,
                Message = "Tên file chi tiết không khớp"
            };
        }

        private static DrawingBomFieldResult CompareDxfField(string drawVal, string bomVal)
        {
            string nDraw = NormalizeDxfName(drawVal);
            string nBom = NormalizeDxfName(bomVal);

            if (string.IsNullOrWhiteSpace(nDraw) && string.IsNullOrWhiteSpace(nBom))
                return new DrawingBomFieldResult { FieldName = "DXFファイル名", DrawingValue = "-", BomValue = "-", Status = DrawingBomCheckStatus.OK };

            if (string.IsNullOrWhiteSpace(nDraw))
                return new DrawingBomFieldResult { FieldName = "DXFファイル名", DrawingValue = "(Trống)", BomValue = bomVal, Status = DrawingBomCheckStatus.Warning, Message = "Không đọc được DXF trên Drawing" };

            if (string.IsNullOrWhiteSpace(nBom))
                return new DrawingBomFieldResult { FieldName = "DXFファイル名", DrawingValue = drawVal, BomValue = "(Trống)", Status = DrawingBomCheckStatus.Warning, Message = "Không có DXF trong BOM" };

            if (string.Equals(nDraw, nBom, StringComparison.OrdinalIgnoreCase))
                return new DrawingBomFieldResult { FieldName = "DXFファイル名", DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.OK };

            return new DrawingBomFieldResult
            {
                FieldName = "DXFファイル名",
                DrawingValue = drawVal,
                BomValue = bomVal,
                Status = DrawingBomCheckStatus.NG,
                Message = "Tên file DXF không khớp"
            };
        }

        private static string NormalizeDxfName(string text)
        {
            string compact = Regex.Replace(NormalizeText(text), @"\s+", "")
                .Replace('／', '/');
            return Regex.Replace(compact, @"(?<=\d)[-－−](?=\d)", "/");
        }

        private static string CombineDxfFragments(string jobNo, string partNo)
        {
            string normalizedJobNo = NormalizeDxfName(jobNo);
            string normalizedPartNo = NormalizeDxfName(partNo);
            return normalizedPartNo.StartsWith("/", StringComparison.Ordinal) &&
                normalizedJobNo.EndsWith(
                    normalizedPartNo, StringComparison.OrdinalIgnoreCase)
                ? (jobNo ?? "").Trim()
                : $"{jobNo} {partNo}".Trim();
        }

        private static DrawingBomFieldResult CompareOptionalStringField(string fieldName, string drawVal, string bomVal)
        {
            string nDraw = NormalizeText(drawVal);
            string nBom = NormalizeText(bomVal);

            if (string.IsNullOrWhiteSpace(nDraw) || string.IsNullOrWhiteSpace(nBom))
            {
                return new DrawingBomFieldResult
                {
                    FieldName = fieldName, DrawingValue = drawVal ?? "", BomValue = bomVal ?? "",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = string.IsNullOrWhiteSpace(nDraw)
                        ? $"Không đọc được {fieldName} đang hiển thị trên Drawing."
                        : $"Thiếu {fieldName} trong BOM / Model để đối chiếu."
                };
            }

            if (string.Equals(nDraw, nBom, StringComparison.OrdinalIgnoreCase))
                return new DrawingBomFieldResult { FieldName = fieldName, DrawingValue = drawVal, BomValue = bomVal, Status = DrawingBomCheckStatus.OK };

            return new DrawingBomFieldResult
            {
                FieldName = fieldName,
                DrawingValue = drawVal,
                BomValue = bomVal,
                Status = DrawingBomCheckStatus.NG,
                Message = $"{fieldName} không khớp"
            };
        }

        private DrawingCheckItemResult CheckAssemblyDrawing(
            DrawingCheckItemResult itemResult,
            DrawingDoc drawing,
            DrawingDisplayedData drawingData,
            List<NoteDiagnosticInfo> notes,
            List<TableDiagnosticInfo> tables,
            ModelDoc2 referencedModel,
            string referencedConfiguration,
            string resolvedModelPath,
            string fileNameBom,
            string bomQuantity,
            List<TableDiagnosticInfo> outsideSheetTables = null,
            SheetFrameBounds frameBounds = null,
            string sheetName = "",
            int sheetCount = 1)
        {
            bool openedAssemblyByCommand = false;
            ModelDoc2 assemblyModel = referencedModel;
            string configurationName = referencedConfiguration ?? "";

            try
            {
                if (!IsAssemblyDocument(assemblyModel))
                {
                    string candidatePath = resolvedModelPath;
                    if (string.IsNullOrWhiteSpace(candidatePath) &&
                        Path.IsPathRooted(fileNameBom) &&
                        File.Exists(fileNameBom))
                    {
                        candidatePath = fileNameBom;
                    }

                    assemblyModel = OpenAssemblyDocumentSilentReadOnly(
                        candidatePath,
                        out openedAssemblyByCommand);
                }

                if (!IsAssemblyDocument(assemblyModel))
                {
                    itemResult.Status = DrawingBomCheckStatus.Warning;
                    itemResult.Note = "Không lấy được Assembly model được Drawing tham chiếu.";
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:Model",
                        DrawingValue = Path.GetFileName(itemResult.DrawingPath ?? ""),
                        BomValue = string.IsNullOrWhiteSpace(resolvedModelPath)
                            ? "(Not Found)"
                            : resolvedModelPath,
                        Source = "ASSEMBLY_REFERENCE",
                        Status = DrawingBomCheckStatus.Warning,
                        Message = "Không mở/resolve được .SLDASM để kiểm tra Custom Property."
                    });
                    return itemResult;
                }

                if (string.IsNullOrWhiteSpace(itemResult.PartPath))
                {
                    try { itemResult.PartPath = assemblyModel.GetPathName() ?? ""; }
                    catch { }
                }

                if (string.IsNullOrWhiteSpace(configurationName))
                    configurationName = GetSafeActiveConfigurationName(assemblyModel);

                string actualAsmPath = "";
                try { actualAsmPath = assemblyModel.GetPathName() ?? ""; } catch { }
                string actualAsmName = Path.GetFileNameWithoutExtension(actualAsmPath);
                string expectedBomAsmName = !string.IsNullOrWhiteSpace(resolvedModelPath)
                    ? Path.GetFileNameWithoutExtension(resolvedModelPath)
                    : Path.GetFileNameWithoutExtension(fileNameBom ?? "");
                if (string.IsNullOrWhiteSpace(expectedBomAsmName) && !string.IsNullOrWhiteSpace(itemResult.Component))
                    expectedBomAsmName = itemResult.Component;

                if (!string.IsNullOrWhiteSpace(actualAsmName) &&
                    !string.IsNullOrWhiteSpace(expectedBomAsmName) &&
                    !string.Equals(actualAsmName, expectedBomAsmName, StringComparison.OrdinalIgnoreCase))
                {
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:参照モデル",
                        DrawingValue = actualAsmName + ".SLDASM",
                        BomValue = expectedBomAsmName + ".SLDASM",
                        Source = "ASSEMBLY_REFERENCE_MISMATCH",
                        Status = DrawingBomCheckStatus.NG,
                        Message =
                            $"Drawing đang tham chiếu model 3D '{actualAsmName}.SLDASM' nhưng dòng BOM là '{expectedBomAsmName}.SLDASM'. Kiểm tra lại View tham chiếu hoặc tên bản vẽ."
                    });
                }

                ResolveAssemblyTableCells(
                    tables,
                    drawing as ModelDoc2,
                    assemblyModel,
                    configurationName);

                if (outsideSheetTables != null && outsideSheetTables.Count > 0)
                {
                    ResolveAssemblyTableCells(
                        outsideSheetTables,
                        drawing as ModelDoc2,
                        assemblyModel,
                        configurationName);
                }

                UnitAssemblyIndex unitIndex =
                    activeUnitAssemblyIndex ?? BuildUnitAssemblyIndex(BuildSearchDirectories(assemblyModel));

                UnitAssemblyRecord primaryRecord =
                    ResolveOrCreatePrimaryUnitRecord(
                        unitIndex,
                        itemResult,
                        assemblyModel,
                        configurationName,
                        bomQuantity);

                if (primaryRecord != null && string.IsNullOrWhiteSpace(itemResult.Goban) && !string.IsNullOrWhiteSpace(primaryRecord.Goban))
                    itemResult.Goban = primaryRecord.Goban;

                bool summaryTableFound;
                int matchedPropertyCount = AddAssemblyPropertyChecks(
                    itemResult,
                    drawingData,
                    notes,
                    tables,
                    assemblyModel,
                    configurationName,
                    bomQuantity,
                    unitIndex,
                    primaryRecord,
                    activeUnitDrawingCoverage,
                    out summaryTableFound,
                    outsideSheetTables,
                    frameBounds,
                    expectedBomAsmName,
                    sheetName,
                    sheetCount);

                if (!summaryTableFound)
                {
                    ApplyAssemblyMassLinkAudit(
                        itemResult,
                        assemblyModel,
                        configurationName);
                }

                if (matchedPropertyCount == 0)
                {
                    itemResult.Status = DrawingBomCheckStatus.Warning;
                    itemResult.Note =
                        "Drawing không có $PRPSHEET phù hợp để đối chiếu với Assembly.";

                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:Properties",
                        DrawingValue = "-",
                        BomValue = "-",
                        Source = "ASSEMBLY_LINKED_PROPERTY",
                        Status = DrawingBomCheckStatus.Warning,
                        Message =
                            "Không tìm thấy linked note $PRPSHEET nào có thể map với Assembly."
                    });

                    return itemResult;
                }

                FinalizeItemResult(itemResult, "Assembly");

                LogDebug(
                    $"[ASM RESULT] model={Path.GetFileName(itemResult.PartPath ?? "")} " +
                    $"drawing={Path.GetFileName(itemResult.DrawingPath ?? "")} " +
                    $"config={configurationName} status={itemResult.Status} matched={matchedPropertyCount}");

                foreach (DrawingBomFieldResult field in itemResult.Fields)
                {
                    if (field == null ||
                        !field.FieldName.StartsWith("ASM:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    LogDebug(
                        $"[ASM FIELD] name=\"{field.FieldName}\" " +
                        $"drawing=\"{field.DrawingValue}\" " +
                        $"assembly=\"{field.BomValue}\" " +
                        $"status={field.Status} " +
                        $"hasLocation={field.HasDrawingLocation} " +
                        $"X={field.DrawingX:F6} Y={field.DrawingY:F6} " +
                        $"view=\"{field.DrawingViewName}\"");
                }

                return itemResult;
            }
            finally
            {
                if (openedAssemblyByCommand && assemblyModel != null && swApp != null)
                {
                    string closeTitle = "";
                    try { closeTitle = assemblyModel.GetTitle(); } catch { }
                    SafeCloseDocument(closeTitle);
                    assemblyModel = null;
                }
            }
        }

        private static void LogAssemblyCustomProperties(
            ModelDoc2 assemblyModel,
            string configurationName)
        {
            if (assemblyModel == null)
                return;

            LogCustomPropertyManager(
                assemblyModel,
                configurationName ?? "",
                "CONFIG");

            if (!string.IsNullOrWhiteSpace(configurationName))
            {
                LogCustomPropertyManager(
                    assemblyModel,
                    "",
                    "DOCUMENT");
            }
        }

        private static void LogCustomPropertyManager(
            ModelDoc2 model,
            string configurationName,
            string scopeName)
        {
            try
            {
                CustomPropertyManager mgr =
                    model.Extension.get_CustomPropertyManager(
                        configurationName ?? "");

                if (mgr == null)
                    return;

                object namesObj = mgr.GetNames();
                Array names = namesObj as Array;

                int count = names != null ? names.Length : 0;

                LogDebug(
                    $"[ASM PROP SCOPE] scope={scopeName} " +
                    $"config=\"{configurationName}\" count={count}");

                if (names == null)
                    return;

                foreach (object nameObj in names)
                {
                    string propName =
                        Convert.ToString(nameObj ?? "").Trim();

                    if (string.IsNullOrWhiteSpace(propName))
                        continue;

                    string value = "";

                    try
                    {
                        string valOut;
                        string resolvedValOut;
                        bool wasResolved;
                        bool linkToProperty;

                        mgr.Get6(
                            propName,
                            false,
                            out valOut,
                            out resolvedValOut,
                            out wasResolved,
                            out linkToProperty);

                        value =
                            !string.IsNullOrWhiteSpace(resolvedValOut)
                                ? resolvedValOut
                                : (valOut ?? "");
                    }
                    catch
                    {
                    }

                    LogDebug(
                        $"[ASM PROP] scope={scopeName} " +
                        $"name=\"{propName}\" value=\"{value}\"");
                }
            }
            catch (Exception ex)
            {
                LogDebug(
                    $"[ASM PROP ERROR] scope={scopeName} " +
                    $"config=\"{configurationName}\" " +
                    $"message=\"{ex.Message}\"");
            }
        }

        private static NoteDiagnosticInfo FindVisibleTehaiNoNote(
            List<NoteDiagnosticInfo> notes)
        {
            if (notes == null)
                return null;

            NoteDiagnosticInfo best = null;
            double bestScore = double.MaxValue;

            // Tọa độ thực tế đã xác nhận từ các Drawing hiện tại:
            // X ~ 0.276, Y ~ 0.197.
            // Dùng vùng đủ rộng để không phụ thuộc tuyệt đối một template.
            const double targetX = 0.276;
            const double targetY = 0.197;

            foreach (NoteDiagnosticInfo note in notes)
            {
                if (note == null)
                    continue;

                string fourDigits =
                    ExtractFourDigitTehaiNo(
                        note.DisplayedText);

                if (string.IsNullOrWhiteSpace(fourDigits))
                    continue;

                // Chỉ ưu tiên vùng No. phía trên bên phải.
                bool inNoArea =
                    note.X >= 0.235 &&
                    note.X <= 0.315 &&
                    note.Y >= 0.175 &&
                    note.Y <= 0.220;

                if (!inNoArea)
                    continue;

                double dx = note.X - targetX;
                double dy = note.Y - targetY;
                double score = (dx * dx) + (dy * dy);

                if (score < bestScore)
                {
                    bestScore = score;
                    best = note;
                }
            }

            // Fallback:
            // nếu template khác vị trí, tìm Note linked đúng "手配番号"
            // nhưng vẫn yêu cầu displayed value là đúng 4 chữ số.
            if (best == null)
            {
                foreach (NoteDiagnosticInfo note in notes)
                {
                    if (note == null)
                        continue;

                    string raw =
                        note.RawText ?? "";

                    if (raw.IndexOf(
                            "手配番号",
                            StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    string fourDigits =
                        ExtractFourDigitTehaiNo(
                            note.DisplayedText);

                    if (!string.IsNullOrWhiteSpace(fourDigits))
                    {
                        best = note;
                        break;
                    }
                }
            }

            return best;
        }

        private static string ExtractFourDigitTehaiNo(
            string displayedText)
        {
            string text =
                (displayedText ?? "").Trim();

            if (string.IsNullOrWhiteSpace(text))
                return "";

            // Trường hợp Note chỉ chứa "4993".
            Match exact =
                Regex.Match(
                    text,
                    @"^\s*(\d{4})\s*$");

            if (exact.Success)
                return exact.Groups[1].Value;

            // Trường hợp "No. 4993" nằm trong cùng một Note.
            Match withNo =
                Regex.Match(
                    text,
                    @"\bNo\.?\s*[:\-]?\s*(\d{4})\b",
                    RegexOptions.IgnoreCase);

            if (withNo.Success)
                return withNo.Groups[1].Value;

            return "";
        }

        private int AddAssemblyDrawingTypeCheck(
            DrawingCheckItemResult itemResult,
            DrawingDisplayedData drawingData,
            List<NoteDiagnosticInfo> notes,
            List<TableDiagnosticInfo> tables,
            ModelDoc2 assemblyModel)
        {
            if (itemResult == null ||
                drawingData == null ||
                assemblyModel == null)
            {
                return 0;
            }

            string assemblyName = "";

            try
            {
                assemblyName =
                    Path.GetFileNameWithoutExtension(
                        assemblyModel.GetPathName() ?? "");
            }
            catch
            {
            }

            string code =
                ExtractAssemblyDrawingTypeCode(
                    assemblyName);

            string expectedLabel =
                GetExpectedDrawingTypeLabel(
                    code);

            // Chỉ kiểm tra các mã đã xác nhận.
            if (string.IsNullOrWhiteSpace(expectedLabel))
                return 0;

            NoteDiagnosticInfo noteCandidate =
                FindDrawingTypeNote(
                    notes,
                    expectedLabel);

            if (noteCandidate != null)
            {
                string actualLabel =
                    ExtractDrawingTypeLabel(
                        noteCandidate.DisplayedText);

                if (string.IsNullOrWhiteSpace(actualLabel))
                {
                    actualLabel =
                        ExtractDrawingTypeLabel(
                            noteCandidate.RawText);
                }

                SaveDrawingValueLocation(
                    drawingData,
                    "図面区分",
                    noteCandidate);

                AddDrawingTypeResult(
                    itemResult,
                    code,
                    expectedLabel,
                    actualLabel,
                    "ASSEMBLY_DRAWING_TYPE_LABEL");

                LogDebug(
                    $"[DRAWING TYPE] code=\"{code}\" " +
                    $"expected=\"{expectedLabel}\" " +
                    $"drawing=\"{actualLabel}\" " +
                    $"source=NOTE " +
                    $"X={noteCandidate.X:F6} " +
                    $"Y={noteCandidate.Y:F6}");

                return 1;
            }

            TableDiagnosticInfo tableCandidate;
            TableCellDiagnosticInfo cellCandidate;

            if (FindDrawingTypeTableCell(
                    tables,
                    expectedLabel,
                    out tableCandidate,
                    out cellCandidate))
            {
                string actualLabel =
                    ExtractDrawingTypeLabel(
                        cellCandidate.DisplayedText);

                SaveDrawingTableValueLocation(
                    drawingData,
                    "図面区分",
                    tableCandidate,
                    cellCandidate);

                AddDrawingTypeResult(
                    itemResult,
                    code,
                    expectedLabel,
                    actualLabel,
                    "ASSEMBLY_DRAWING_TYPE_TABLE");

                LogDebug(
                    $"[DRAWING TYPE] code=\"{code}\" " +
                    $"expected=\"{expectedLabel}\" " +
                    $"drawing=\"{actualLabel}\" " +
                    $"source=TABLE " +
                    $"X={cellCandidate.X:F6} " +
                    $"Y={cellCandidate.Y:F6}");

                return 1;
            }

            // Không tìm thấy expected label.
            // Thử tìm label đối nghịch để có thể báo NG + có tọa độ.
            string oppositeLabel =
                string.Equals(
                    expectedLabel,
                    "出荷状態",
                    StringComparison.OrdinalIgnoreCase)
                    ? "サブユニット"
                    : "出荷状態";

            noteCandidate =
                FindDrawingTypeNote(
                    notes,
                    oppositeLabel);

            if (noteCandidate != null)
            {
                string actualLabel =
                    ExtractDrawingTypeLabel(
                        noteCandidate.DisplayedText);

                if (string.IsNullOrWhiteSpace(actualLabel))
                {
                    actualLabel =
                        ExtractDrawingTypeLabel(
                            noteCandidate.RawText);
                }

                SaveDrawingValueLocation(
                    drawingData,
                    "図面区分",
                    noteCandidate);

                AddDrawingTypeResult(
                    itemResult,
                    code,
                    expectedLabel,
                    actualLabel,
                    "ASSEMBLY_DRAWING_TYPE_LABEL");

                LogDebug(
                    $"[DRAWING TYPE] code=\"{code}\" " +
                    $"expected=\"{expectedLabel}\" " +
                    $"drawing=\"{actualLabel}\" " +
                    $"source=NOTE status=NG " +
                    $"X={noteCandidate.X:F6} " +
                    $"Y={noteCandidate.Y:F6}");

                return 1;
            }

            if (FindDrawingTypeTableCell(
                    tables,
                    oppositeLabel,
                    out tableCandidate,
                    out cellCandidate))
            {
                string actualLabel =
                    ExtractDrawingTypeLabel(
                        cellCandidate.DisplayedText);

                SaveDrawingTableValueLocation(
                    drawingData,
                    "図面区分",
                    tableCandidate,
                    cellCandidate);

                AddDrawingTypeResult(
                    itemResult,
                    code,
                    expectedLabel,
                    actualLabel,
                    "ASSEMBLY_DRAWING_TYPE_TABLE");

                LogDebug(
                    $"[DRAWING TYPE] code=\"{code}\" " +
                    $"expected=\"{expectedLabel}\" " +
                    $"drawing=\"{actualLabel}\" " +
                    $"source=TABLE status=NG " +
                    $"X={cellCandidate.X:F6} " +
                    $"Y={cellCandidate.Y:F6}");

                return 1;
            }

            // ---------------------------------------------------------
            // Fallback theo đúng SLOT của 図面区分.
            // Nếu người dùng đã sửa "出荷状態" thành text khác (ví dụ "a"),
            // ta vẫn phải bắt được giá trị thực tế + tọa độ để báo NG/zoom.
            // ---------------------------------------------------------
            NoteDiagnosticInfo slotNote =
                FindDrawingTypeSlotNote(notes);

            if (slotNote != null)
            {
                string actualSlotText =
                    CleanDrawingTypeSlotText(
                        slotNote.DisplayedText);

                if (string.IsNullOrWhiteSpace(actualSlotText))
                {
                    actualSlotText =
                        CleanDrawingTypeSlotText(
                            slotNote.RawText);
                }

                if (!string.IsNullOrWhiteSpace(actualSlotText))
                {
                    SaveDrawingValueLocation(
                        drawingData,
                        "図面区分",
                        slotNote);

                    AddDrawingTypeResult(
                        itemResult,
                        code,
                        expectedLabel,
                        actualSlotText,
                        "ASSEMBLY_DRAWING_TYPE_LABEL");

                    LogDebug(
                        $"[DRAWING TYPE] code=\"{code}\" " +
                        $"expected=\"{expectedLabel}\" " +
                        $"drawing=\"{actualSlotText}\" " +
                        $"source=SLOT_FALLBACK " +
                        $"X={slotNote.X:F6} " +
                        $"Y={slotNote.Y:F6}");

                    return 1;
                }
            }

            // Thật sự không tìm thấy slot.
            itemResult.Fields.Add(
                new DrawingBomFieldResult
                {
                    FieldName = "ASM:図面区分",
                    DrawingValue = "(Không tìm thấy)",
                    BomValue = expectedLabel,
                    Source = "ASSEMBLY_DRAWING_TYPE_LABEL",
                    Status = DrawingBomCheckStatus.NG,
                    Message =
                        $"Assembly code -{code}- yêu cầu Drawing label '{expectedLabel}' nhưng không tìm thấy."
                });

            LogDebug(
                $"[DRAWING TYPE] code=\"{code}\" " +
                $"expected=\"{expectedLabel}\" " +
                $"drawing=\"(NOT FOUND)\" status=NG");

            return 1;
        }

        private static void AddDrawingTypeResult(
            DrawingCheckItemResult itemResult,
            string code,
            string expectedLabel,
            string actualLabel,
            string source)
        {
            if (itemResult == null)
                return;

            // Compare bằng canonical label để các cách ghi tương đương
            // (ví dụ "Sub-ユニット図" và "サブユニット") đều được coi là OK.
            string expectedCanonical =
                ExtractDrawingTypeLabel(
                    expectedLabel);

            if (string.IsNullOrWhiteSpace(expectedCanonical))
            {
                expectedCanonical =
                    NormalizeText(
                        expectedLabel);
            }

            string actualCanonical =
                ExtractDrawingTypeLabel(
                    actualLabel);

            if (string.IsNullOrWhiteSpace(actualCanonical))
            {
                actualCanonical =
                    NormalizeText(
                        actualLabel);
            }

            bool ok =
                !string.IsNullOrWhiteSpace(actualCanonical) &&
                string.Equals(
                    actualCanonical,
                    expectedCanonical,
                    StringComparison.OrdinalIgnoreCase);

            itemResult.Fields.Add(
                new DrawingBomFieldResult
                {
                    FieldName = "ASM:図面区分",
                    DrawingValue =
                        string.IsNullOrWhiteSpace(actualLabel)
                            ? "(Trống)"
                            : actualLabel,
                    BomValue = expectedLabel,
                    Source = source,
                    Status =
                        ok
                            ? DrawingBomCheckStatus.OK
                            : DrawingBomCheckStatus.NG,
                    Message =
                        ok
                            ? ""
                            : $"Assembly code -{code}- phải là '{expectedLabel}' nhưng Drawing đang là '{actualLabel}'."
                });
        }

        private static string ExtractAssemblyDrawingTypeCode(
            string assemblyName)
        {
            string name =
                (assemblyName ?? "").Trim();

            if (string.IsNullOrWhiteSpace(name))
                return "";

            string[] parts =
                name.Split(
                    new[] { '-' },
                    StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2)
                return "";

            string code =
                (parts[1] ?? "").Trim();

            if (code == "02" ||
                code == "03")
            {
                return code;
            }

            return "";
        }

        private static string GetExpectedDrawingTypeLabel(
            string code)
        {
            if (code == "02")
                return "出荷状態";

            if (code == "03")
                return "サブユニット";

            return "";
        }

        private static string ExtractDrawingTypeLabel(
            string text)
        {
            string normalized =
                NormalizeText(
                    text ?? "");

            string compact =
                normalized
                .Replace(" ", "")
                .Replace("　", "");

            if (compact.IndexOf(
                    "出荷状態",
                    StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "出荷状態";
            }

            // ---------------------------------------------------------
            // Drawing type -03-:
            // "Sub-ユニット図", "Sub-ユニット" và "サブユニット"
            // được coi là CÙNG một loại Drawing.
            // Canonical value dùng để compare = "サブユニット".
            // ---------------------------------------------------------
            if (compact.IndexOf(
                    "サブユニット",
                    StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "サブユニット";
            }

            bool containsEnglishSub =
                compact.IndexOf(
                    "Sub",
                    StringComparison.OrdinalIgnoreCase) >= 0;

            bool containsUnit =
                compact.IndexOf(
                    "ユニット",
                    StringComparison.OrdinalIgnoreCase) >= 0;

            if (containsEnglishSub && containsUnit)
            {
                return "サブユニット";
            }

            return "";
        }

        private static NoteDiagnosticInfo FindDrawingTypeSlotNote(
            List<NoteDiagnosticInfo> notes)
        {
            if (notes == null)
                return null;

            // Tọa độ slot đã xác nhận trên template hiện tại.
            const double targetX = 0.254899;
            const double targetY = 0.187265;

            NoteDiagnosticInfo best = null;
            double bestDistance2 = double.MaxValue;

            foreach (NoteDiagnosticInfo note in notes)
            {
                if (note == null)
                    continue;

                // Chỉ xét khu vực khung tên quanh 図番 / 出荷状態.
                if (note.X < 0.245 ||
                    note.X > 0.265 ||
                    note.Y < 0.180 ||
                    note.Y > 0.191)
                {
                    continue;
                }

                string text =
                    CleanDrawingTypeSlotText(
                        note.DisplayedText);

                if (string.IsNullOrWhiteSpace(text))
                {
                    text =
                        CleanDrawingTypeSlotText(
                            note.RawText);
                }

                if (string.IsNullOrWhiteSpace(text))
                    continue;

                // Loại các note lân cận không phải slot.
                if (string.Equals(
                        text,
                        "No.",
                        StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("図 番") ||
                    text.Contains("図番"))
                {
                    continue;
                }

                if (Regex.IsMatch(text, @"^\d{4}$"))
                    continue;

                double dx = note.X - targetX;
                double dy = note.Y - targetY;
                double distance2 =
                    (dx * dx) +
                    (dy * dy);

                if (distance2 < bestDistance2)
                {
                    bestDistance2 =
                        distance2;

                    best = note;
                }
            }

            return best;
        }

        private static string CleanDrawingTypeSlotText(
            string text)
        {
            string value =
                (text ?? "")
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();

            if (string.IsNullOrWhiteSpace(value))
                return "";

            value =
                Regex.Replace(
                    value,
                    @"<[^>]+>",
                    "");

            return
                NormalizeText(value)
                .Trim();
        }

        private static NoteDiagnosticInfo FindDrawingTypeNote(
            List<NoteDiagnosticInfo> notes,
            string wantedLabel)
        {
            if (notes == null ||
                string.IsNullOrWhiteSpace(wantedLabel))
            {
                return null;
            }

            NoteDiagnosticInfo best = null;
            double bestScore = double.MaxValue;

            // Khu vực title block ngay dưới No. ở góc phải trên.
            const double targetX = 0.270;
            const double targetY = 0.180;

            foreach (NoteDiagnosticInfo note in notes)
            {
                if (note == null)
                    continue;

                string label =
                    ExtractDrawingTypeLabel(
                        note.DisplayedText);

                if (string.IsNullOrWhiteSpace(label))
                {
                    label =
                        ExtractDrawingTypeLabel(
                            note.RawText);
                }

                if (!string.Equals(
                        label,
                        wantedLabel,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool inTitleArea =
                    note.X >= 0.220 &&
                    note.X <= 0.330 &&
                    note.Y >= 0.145 &&
                    note.Y <= 0.215;

                double dx =
                    note.X - targetX;

                double dy =
                    note.Y - targetY;

                double score =
                    (dx * dx) +
                    (dy * dy);

                // Ưu tiên label ở vùng title block,
                // nhưng vẫn có fallback nếu template khác.
                if (!inTitleArea)
                    score += 1.0;

                if (score < bestScore)
                {
                    bestScore = score;
                    best = note;
                }
            }

            return best;
        }

        private static bool FindDrawingTypeTableCell(
            List<TableDiagnosticInfo> tables,
            string wantedLabel,
            out TableDiagnosticInfo bestTable,
            out TableCellDiagnosticInfo bestCell)
        {
            bestTable = null;
            bestCell = null;

            if (tables == null ||
                string.IsNullOrWhiteSpace(wantedLabel))
            {
                return false;
            }

            double bestScore = double.MaxValue;

            const double targetX = 0.270;
            const double targetY = 0.180;

            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null)
                    continue;

                foreach (TableCellDiagnosticInfo cell in table.Cells)
                {
                    if (cell == null)
                        continue;

                    string label =
                        ExtractDrawingTypeLabel(
                            cell.DisplayedText);

                    if (!string.Equals(
                            label,
                            wantedLabel,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool inTitleArea =
                        cell.X >= 0.220 &&
                        cell.X <= 0.330 &&
                        cell.Y >= 0.145 &&
                        cell.Y <= 0.215;

                    double dx =
                        cell.X - targetX;

                    double dy =
                        cell.Y - targetY;

                    double score =
                        (dx * dx) +
                        (dy * dy);

                    if (!inTitleArea)
                        score += 1.0;

                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestTable = table;
                        bestCell = cell;
                    }
                }
            }

            return
                bestTable != null &&
                bestCell != null;
        }

        private int AddAssemblyPropertyChecks(
            DrawingCheckItemResult itemResult,
            DrawingDisplayedData drawingData,
            List<NoteDiagnosticInfo> notes,
            List<TableDiagnosticInfo> tables,
            ModelDoc2 assemblyModel,
            string configurationName,
            string bomQuantity,
            UnitAssemblyIndex unitIndex,
            UnitAssemblyRecord primaryRecord,
            Dictionary<string, List<UnitDrawingCoverageEntry>> coverageByGoban,
            out bool summaryTableFound,
            List<TableDiagnosticInfo> outsideSheetTables = null,
            SheetFrameBounds frameBounds = null,
            string expectedBomModelName = "",
            string sheetName = "",
            int sheetCount = 1)
        {
            summaryTableFound = false;

            if (itemResult == null ||
                drawingData == null ||
                assemblyModel == null)
            {
                return 0;
            }

            int matchedPropertyCount = 0;

            HashSet<string> checkedLogicalNames =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            if (notes == null)
                notes = new List<NoteDiagnosticInfo>();

            // -------------------------------------------------------------
            // 手配番号:
            // Ưu tiên đúng số 4 chữ số đang HIỂN THỊ kế bên "No."
            // trên khung tên Drawing. Không dùng giá trị resolve từ model
            // nếu Drawing đang hiển thị một số khác.
            // -------------------------------------------------------------
            NoteDiagnosticInfo tehaiDisplayNote =
                FindVisibleTehaiNoNote(notes);

            string assemblyTehaiNoProp =
                GetModelCustomProperty(
                    assemblyModel,
                    configurationName,
                    "手配番号");

            if (tehaiDisplayNote != null)
            {
                string drawingTehaiNo =
                    ExtractFourDigitTehaiNo(
                        tehaiDisplayNote.DisplayedText);

                if (!string.IsNullOrWhiteSpace(drawingTehaiNo) &&
                    !string.IsNullOrWhiteSpace(assemblyTehaiNoProp))
                {
                    drawingData.TehaiNo =
                        drawingTehaiNo;

                    SaveDrawingValueLocation(
                        drawingData,
                        "手配番号",
                        tehaiDisplayNote);

                    checkedLogicalNames.Add(
                        "手配番号");

                    matchedPropertyCount +=
                        AddAssemblyPropertyComparison(
                            itemResult,
                            "手配番号",
                            drawingTehaiNo,
                            assemblyTehaiNoProp,
                            "ASSEMBLY_TITLEBLOCK_NO");

                    LogDebug(
                        $"[TEHAI NO] drawing=\"{drawingTehaiNo}\" " +
                        $"assembly=\"{assemblyTehaiNoProp}\" " +
                        $"X={tehaiDisplayNote.X:F6} " +
                        $"Y={tehaiDisplayNote.Y:F6}");
                }
                else if (!string.IsNullOrWhiteSpace(drawingTehaiNo))
                {
                    drawingData.TehaiNo = drawingTehaiNo;
                    SaveDrawingValueLocation(drawingData, "手配番号", tehaiDisplayNote);
                    checkedLogicalNames.Add("手配番号");
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:手配番号",
                        DrawingValue = drawingTehaiNo,
                        BomValue = "(Trống trên Assembly 3D)",
                        Source = "ASSEMBLY_TITLEBLOCK_NO",
                        Status = DrawingBomCheckStatus.Warning,
                        Message = "Assembly 3D thiếu Custom Property '手配番号' để đối chiếu với No. trên khung tên."
                    });
                    matchedPropertyCount++;
                }
                else if (string.IsNullOrWhiteSpace(drawingTehaiNo))
                {
                    SaveDrawingValueLocation(drawingData, "手配番号", tehaiDisplayNote);
                    checkedLogicalNames.Add("手配番号");
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:手配番号",
                        DrawingValue = "(Trống / sai định dạng)",
                        BomValue = !string.IsNullOrWhiteSpace(assemblyTehaiNoProp) ? assemblyTehaiNoProp : "(No. 4 chữ số)",
                        Source = "ASSEMBLY_TITLEBLOCK_NO",
                        Status = DrawingBomCheckStatus.NG,
                        Message = "Ghi chú 'No.' (手配番号) trên khung tên bị trống hoặc không có 4 chữ số hợp lệ."
                    });
                    matchedPropertyCount++;
                }
            }

            if (!checkedLogicalNames.Contains("手配番号") && notes.Count > 0)
            {
                checkedLogicalNames.Add("手配番号");
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:手配番号",
                    DrawingValue = "(Thiếu trên khung tên)",
                    BomValue = !string.IsNullOrWhiteSpace(assemblyTehaiNoProp) ? assemblyTehaiNoProp : "(No. / 手配番号)",
                    Source = "ASSEMBLY_TITLEBLOCK_NO",
                    Status = DrawingBomCheckStatus.NG,
                    Message = "Không tìm thấy ghi chú 'No.' (手配番号) trong phạm vi khung bản vẽ."
                });
                matchedPropertyCount++;
            }

            matchedPropertyCount +=
                AddAssemblyDrawingTypeCheck(
                    itemResult,
                    drawingData,
                    notes,
                    tables,
                    assemblyModel);

            foreach (NoteDiagnosticInfo note in notes)
            {
                if (note == null)
                    continue;

                string raw = note.RawText ?? "";

                if (string.IsNullOrWhiteSpace(raw) ||
                    !raw.Contains("$PRPSHEET"))
                {
                    continue;
                }

                Match match = Regex.Match(
                    raw,
                    @"\$PRPSHEET\s*:\s*""([^""]+)""",
                    RegexOptions.IgnoreCase);

                if (!match.Success)
                    continue;

                string propertyName =
                    (match.Groups[1].Value ?? "").Trim();

                if (string.IsNullOrWhiteSpace(propertyName))
                    continue;

                // 数量/Qty của UNIT không dùng Custom Property của 3D Assembly
                // làm Expected. Nguồn chuẩn là 数量 của đúng dòng UNIT trong
                // SolidWorks BOM. Bỏ qua linked note quantity ở vòng này để
                // summary-table check bên dưới xử lý bằng BOM_QUANTITY.
                if (IsBomQuantityPropertyName(propertyName))
                    continue;

                // ---------------------------------------------------------
                // SOLIDWORKS system property:
                // SW-ﾌｧｲﾙ名(File Name)
                // Drawing hiển thị:
                // Assem-ﾌｧｲﾙ名 : 4292-02-3FG-1
                // ---------------------------------------------------------
                if (IsSolidWorksFileNameProperty(propertyName))
                {
                    const string logicalName = "Assem-ﾌｧｲﾙ名";

                    if (!checkedLogicalNames.Add(logicalName))
                        continue;

                    string drawingFileName =
                        ExtractDisplayedAssemblyFileName(
                            note.DisplayedText);

                    string assemblyFileName = "";

                    try
                    {
                        assemblyFileName =
                            Path.GetFileNameWithoutExtension(
                                assemblyModel.GetPathName() ?? "");
                    }
                    catch
                    {
                    }

                    string expectedFileName = !string.IsNullOrWhiteSpace(expectedBomModelName)
                        ? expectedBomModelName
                        : assemblyFileName;

                    SaveDrawingValueLocation(
                        drawingData,
                        logicalName,
                        note);

                    matchedPropertyCount +=
                        AddAssemblyPropertyComparison(
                            itemResult,
                            logicalName,
                            drawingFileName,
                            expectedFileName);

                    continue;
                }

                // ---------------------------------------------------------
                // Normal custom property.
                // Chỉ compare khi property đó thật sự tồn tại trong Assembly.
                // ---------------------------------------------------------
                string assemblyValue =
                    GetModelCustomProperty(
                        assemblyModel,
                        configurationName,
                        propertyName);

                if (string.IsNullOrWhiteSpace(assemblyValue))
                    continue;

                if (!checkedLogicalNames.Add(propertyName))
                    continue;

                string drawingValue =
                    (note.DisplayedText ?? "").Trim();

                SaveDrawingValueLocation(
                    drawingData,
                    propertyName,
                    note);

                matchedPropertyCount +=
                    AddAssemblyPropertyComparison(
                        itemResult,
                        propertyName,
                        drawingValue,
                        assemblyValue);
            }

            if (!checkedLogicalNames.Contains("Assem-ﾌｧｲﾙ名") && notes.Count > 0)
            {
                const string logicalName = "Assem-ﾌｧｲﾙ名";
                checkedLogicalNames.Add(logicalName);

                string expectedAsmFileName = !string.IsNullOrWhiteSpace(expectedBomModelName)
                    ? expectedBomModelName
                    : "";
                if (string.IsNullOrWhiteSpace(expectedAsmFileName))
                {
                    try { expectedAsmFileName = Path.GetFileNameWithoutExtension(assemblyModel.GetPathName() ?? ""); }
                    catch { }
                }

                NoteDiagnosticInfo staticAsmNote = notes.FirstOrDefault(n =>
                {
                    if (n == null || string.IsNullOrWhiteSpace(n.DisplayedText))
                        return false;
                    string norm = NormalizeText(n.DisplayedText);
                    return norm.IndexOf("Assem", StringComparison.OrdinalIgnoreCase) >= 0 &&
                           (norm.IndexOf("ﾌｧｲﾙ名", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            norm.IndexOf("ファイル名", StringComparison.OrdinalIgnoreCase) >= 0);
                });

                if (staticAsmNote != null)
                {
                    string drawName = ExtractDisplayedAssemblyFileName(staticAsmNote.DisplayedText);
                    SaveDrawingValueLocation(drawingData, logicalName, staticAsmNote);
                    bool nameMatches = !string.IsNullOrWhiteSpace(expectedAsmFileName) &&
                        AreAssemblyValuesEquivalent(logicalName, drawName, expectedAsmFileName);
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + logicalName,
                        DrawingValue = string.IsNullOrWhiteSpace(drawName) ? "(Trống)" : drawName,
                        BomValue = expectedAsmFileName,
                        Source = "ASSEMBLY_TITLEBLOCK_MISSING",
                        Status = nameMatches ? DrawingBomCheckStatus.Warning : DrawingBomCheckStatus.NG,
                        HasDrawingLocation = staticAsmNote.HasPosition,
                        DrawingX = staticAsmNote.X,
                        DrawingY = staticAsmNote.Y,
                        DrawingViewName = staticAsmNote.ViewName ?? "",
                        Message = nameMatches
                            ? "Ghi chú 'Assem-ﾌｧｲﾙ名' đang nhập chữ cứng, chưa dùng $PRPSHEET:\"SW-ﾌｧｲﾙ名(File Name)\"."
                            : $"Drawing='{drawName}' != Assembly='{expectedAsmFileName}'"
                    });
                }
                else
                {
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + logicalName,
                        DrawingValue = "(Thiếu trên bản vẽ)",
                        BomValue = expectedAsmFileName,
                        Source = "ASSEMBLY_TITLEBLOCK_MISSING",
                        Status = DrawingBomCheckStatus.NG,
                        Message = "Không tìm thấy ghi chú 'Assem-ﾌｧｲﾙ名' trong phạm vi khung bản vẽ (hoặc note đã bị kéo ra ngoài khung)."
                    });
                }
                matchedPropertyCount++;
            }

            EmitStandardNonSummaryTableBoundaryChecks(
                itemResult,
                tables,
                outsideSheetTables,
                frameBounds);

            List<TableDiagnosticInfo> insideSummaryTables = FindAllAssemblySummaryTables(tables);
            TableDiagnosticInfo summaryTable = insideSummaryTables.Count > 0 ? insideSummaryTables[0] : null;
            summaryTableFound = summaryTable != null;

            double sheetW = (frameBounds != null && frameBounds.IsValid) ? (frameBounds.MaxX - frameBounds.MinX) : 0.0;
            double sheetH = (frameBounds != null && frameBounds.IsValid) ? (frameBounds.MaxY - frameBounds.MinY) : 0.0;

            List<UnitDrawingCoverageEntry> registeredCoverages = new List<UnitDrawingCoverageEntry>();
            if (summaryTable != null)
            {
                if (summaryTable.IsPartiallyOutsideSheet && frameBounds != null && frameBounds.IsValid)
                {
                    string overflowDesc = summaryTable.HasFootprint
                        ? DescribeSheetOverflow(summaryTable.MinX, summaryTable.MaxX, summaryTable.MinY, summaryTable.MaxY,
                            frameBounds.MinX, frameBounds.MinY, frameBounds.MaxX, frameBounds.MaxY)
                        : "";
                    string sheetSizeText = $"{sheetW * 1000.0:0}×{sheetH * 1000.0:0}mm";
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番表・枠外",
                        BomValue = !string.IsNullOrWhiteSpace(primaryRecord?.Goban) ? primaryRecord.Goban : $"Trong khổ {sheetSizeText}",
                        DrawingValue = $"Tràn mép khung ({(string.IsNullOrWhiteSpace(overflowDesc) ? "ngoài khổ giấy" : overflowDesc)})",
                        Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                        Status = DrawingBomCheckStatus.NG,
                        HasDrawingLocation = summaryTable.HasPosition,
                        DrawingX = summaryTable.X,
                        DrawingY = summaryTable.Y,
                        DrawingViewName = summaryTable.ViewName ?? "",
                        Message =
                            $"Bảng 合番 / 重量 / 数量 bị tràn một phần ra ngoài khung khổ giấy ({sheetSizeText}: {overflowDesc}). Hãy kéo bảng vào hoàn toàn trong khung bản vẽ."
                    });
                    matchedPropertyCount++;
                }

                if (insideSummaryTables.Count > 1)
                {
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番表・重複表",
                        BomValue = "1 bảng 合番 / 重量 / 数量",
                        DrawingValue = $"{insideSummaryTables.Count} bảng trên sheet",
                        Source = "ASSEMBLY_TABLE_PROPERTY",
                        Status = DrawingBomCheckStatus.NG,
                        HasDrawingLocation = summaryTable.HasPosition,
                        DrawingX = summaryTable.X,
                        DrawingY = summaryTable.Y,
                        DrawingViewName = summaryTable.ViewName ?? "",
                        Message =
                            $"Trên cùng Sheet phát hiện {insideSummaryTables.Count} bảng có tiêu đề 合番 / 重量 / 数量. Chỉ giữ lại 1 bảng duy nhất."
                    });
                    matchedPropertyCount++;
                }

                EmitSummaryTableStructuralAudits(
                    itemResult,
                    summaryTable,
                    tables,
                    outsideSheetTables,
                    isOffSheet: false);

                matchedPropertyCount += EvaluateAssemblySummaryTableCore(
                    itemResult,
                    drawingData,
                    summaryTable,
                    primaryRecord,
                    unitIndex,
                    checkedLogicalNames,
                    coverageByGoban,
                    registeredCoverages);
            }
            else
            {
                List<TableDiagnosticInfo> outsideSummaries = FindAllAssemblySummaryTables(outsideSheetTables);
                TableDiagnosticInfo outsideSummary = outsideSummaries.Count > 0 ? outsideSummaries[0] : null;
                if (outsideSummary != null)
                {
                    itemResult.Fields.Add(CreateOutsideSheetSummaryTableField(
                        primaryRecord != null ? primaryRecord.Goban : "",
                        outsideSummary.X,
                        outsideSummary.Y,
                        sheetW,
                        sheetH,
                        outsideSummary.ViewName));
                    matchedPropertyCount++;

                    if (outsideSummaries.Count > 1)
                    {
                        itemResult.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = "ASM:合番表・枠外重複",
                            BomValue = "1 bảng hợp lệ",
                            DrawingValue = $"{outsideSummaries.Count} bảng ngoài khung",
                            Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                            Status = DrawingBomCheckStatus.Warning,
                            HasDrawingLocation = outsideSummary.HasPosition,
                            DrawingX = outsideSummary.X,
                            DrawingY = outsideSummary.Y,
                            DrawingViewName = outsideSummary.ViewName ?? "",
                            Message = $"Phát hiện {outsideSummaries.Count} bảng 合番 / 重量 / 数量 đang nằm ngoài khung bản vẽ."
                        });
                    }

                    EmitSummaryTableStructuralAudits(
                        itemResult,
                        outsideSummary,
                        null,
                        outsideSheetTables,
                        isOffSheet: true);

                    matchedPropertyCount += EvaluateAssemblySummaryTableCore(
                        itemResult,
                        drawingData,
                        outsideSummary,
                        primaryRecord,
                        unitIndex,
                        checkedLogicalNames,
                        activeOutsideSheetCoverageByGoban,
                        registeredCoverages);

                    summaryTableFound = true;

                    string normDrw = SafeNormalizeFullPath(itemResult.DrawingPath);
                    if (activeOutsideSheetSummaryTables != null && !string.IsNullOrWhiteSpace(normDrw))
                        activeOutsideSheetSummaryTables[normDrw] = outsideSummary;

                    LogDebug(
                        $"[ASM SUMMARY TABLE OUTSIDE SHEET] drawing=\"{Path.GetFileName(itemResult.DrawingPath ?? "")}\" " +
                        $"X={outsideSummary.X:F6} Y={outsideSummary.Y:F6}");
                }
                else
                {
                    string missingCols;
                    bool partialIsOutside = false;
                    TableDiagnosticInfo partialTable = FindPartialHeaderAssemblyTable(tables, out missingCols);
                    if (partialTable == null)
                    {
                        partialTable = FindPartialHeaderAssemblyTable(outsideSheetTables, out missingCols);
                        partialIsOutside = partialTable != null;
                    }

                    itemResult.Fields.Add(CreateMissingSummaryTableField(
                        primaryRecord != null ? primaryRecord.Goban : "",
                        sheetW,
                        sheetH,
                        sheetName,
                        sheetCount,
                        missingCols,
                        partialIsOutside,
                        partialTable));
                    matchedPropertyCount++;

                    string normDrw = SafeNormalizeFullPath(itemResult.DrawingPath);
                    if (activeMissingSummaryTableDrawings != null && !string.IsNullOrWhiteSpace(normDrw))
                        activeMissingSummaryTableDrawings.Add(normDrw);

                    LogDebug(
                        $"[ASM SUMMARY TABLE MISSING] drawing=\"{Path.GetFileName(itemResult.DrawingPath ?? "")}\" " +
                        $"partialColsMissing=\"{missingCols}\" sheetCount={sheetCount}");
                }
            }

            AttachAssemblyDrawingLocations(
                itemResult,
                drawingData);

            SyncUnitCoverageFieldLocations(
                itemResult,
                registeredCoverages);

            return matchedPropertyCount;
        }

        private static List<TableDiagnosticInfo> FindAllAssemblySummaryTables(
            List<TableDiagnosticInfo> tables)
        {
            var found = new List<TableDiagnosticInfo>();
            if (tables == null)
                return found;

            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.RowCount < 1)
                    continue;

                if (FindAssemblySummaryHeaderRow(table) >= 0)
                    found.Add(table);
            }

            return found;
        }

        private static TableDiagnosticInfo FindPartialHeaderAssemblyTable(
            List<TableDiagnosticInfo> tables,
            out string missingColumnsText)
        {
            missingColumnsText = "";
            if (tables == null)
                return null;

            foreach (TableDiagnosticInfo t in tables)
            {
                if (t == null || t.RowCount < 1)
                    continue;
                if (FindAssemblySummaryHeaderRow(t) >= 0)
                    continue;

                for (int r = 0; r < t.RowCount; r++)
                {
                    bool hasBuhinNo = FindHeaderColumnInRow(t, r, "部品番号") >= 0;
                    if (hasBuhinNo)
                        continue;

                    bool hasGoban = FindHeaderColumnInRow(t, r, "合番") >= 0;
                    bool hasWeight = FindHeaderColumnInRow(t, r, "重量") >= 0;
                    bool hasQty = FindHeaderColumnInRow(t, r, "数量") >= 0;

                    if (hasGoban || (hasWeight && hasQty))
                    {
                        var missing = new List<string>();
                        if (!hasGoban) missing.Add("合番");
                        if (!hasWeight) missing.Add("重量");
                        if (!hasQty) missing.Add("数量");
                        if (missing.Count > 0)
                        {
                            missingColumnsText = string.Join(", ", missing);
                            return t;
                        }
                    }
                }
            }

            return null;
        }

        private static bool IsAssemblySummaryOrPartialTable(TableDiagnosticInfo table)
        {
            if (table == null)
                return false;
            if (FindAssemblySummaryHeaderRow(table) >= 0)
                return true;

            for (int r = 0; r < table.RowCount; r++)
            {
                if (FindHeaderColumnInRow(table, r, "部品番号") >= 0)
                    return false;
                if (FindHeaderColumnInRow(table, r, "合番") >= 0)
                    return true;
                if (FindHeaderColumnInRow(table, r, "重量") >= 0 && FindHeaderColumnInRow(table, r, "数量") >= 0)
                    return true;
            }
            return false;
        }

        private static void EmitStandardNonSummaryTableBoundaryChecks(
            DrawingCheckItemResult itemResult,
            List<TableDiagnosticInfo> insideTables,
            List<TableDiagnosticInfo> outsideSheetTables,
            SheetFrameBounds frameBounds)
        {
            if (itemResult == null || frameBounds == null || !frameBounds.IsValid)
                return;

            double sheetW = frameBounds.MaxX - frameBounds.MinX;
            double sheetH = frameBounds.MaxY - frameBounds.MinY;
            string sheetSizeText = $"{sheetW * 1000.0:0}×{sheetH * 1000.0:0}mm";

            if (insideTables != null)
            {
                foreach (TableDiagnosticInfo t in insideTables)
                {
                    if (t == null || !t.IsPartiallyOutsideSheet || IsAssemblySummaryOrPartialTable(t))
                        continue;

                    string label = GetFriendlyTableLabel(t);
                    string overflowDesc = t.HasFootprint
                        ? DescribeSheetOverflow(t.MinX, t.MaxX, t.MinY, t.MaxY, frameBounds.MinX, frameBounds.MinY, frameBounds.MaxX, frameBounds.MaxY)
                        : "";
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = $"ASM:表枠外 [{label}]",
                        DrawingValue = $"Tràn mép khung ({(string.IsNullOrWhiteSpace(overflowDesc) ? "ngoài khổ giấy" : overflowDesc)})",
                        BomValue = $"Trong khổ {sheetSizeText}",
                        Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                        Status = DrawingBomCheckStatus.NG,
                        HasDrawingLocation = t.HasPosition,
                        DrawingX = t.X,
                        DrawingY = t.Y,
                        DrawingViewName = t.ViewName ?? "",
                        Message = $"{label} bị tràn khỏi mép khung bản vẽ ({sheetSizeText}: {overflowDesc})."
                    });
                }
            }

            if (outsideSheetTables != null)
            {
                foreach (TableDiagnosticInfo t in outsideSheetTables)
                {
                    if (t == null || IsAssemblySummaryOrPartialTable(t) || !IsStandardDrawingTable(t))
                        continue;

                    string label = GetFriendlyTableLabel(t);
                    string posText = $"X={t.X * 1000.0:0.0}mm, Y={t.Y * 1000.0:0.0}mm";
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = $"ASM:表枠外 [{label}]",
                        DrawingValue = $"Ngoài khung ({posText})",
                        BomValue = $"Trong khổ {sheetSizeText}",
                        Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                        Status = DrawingBomCheckStatus.NG,
                        HasDrawingLocation = t.HasPosition,
                        DrawingX = t.X,
                        DrawingY = t.Y,
                        DrawingViewName = t.ViewName ?? "",
                        Message = $"{label} đang nằm hoàn toàn ngoài khung bản vẽ ({posText}; khổ {sheetSizeText})."
                    });
                }
            }
        }

        private static void EmitSummaryTableStructuralAudits(
            DrawingCheckItemResult itemResult,
            TableDiagnosticInfo summaryTable,
            List<TableDiagnosticInfo> insideTables,
            List<TableDiagnosticInfo> outsideSheetTables,
            bool isOffSheet)
        {
            if (itemResult == null || summaryTable == null)
                return;

            if (summaryTable.IsSplitTable)
            {
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:合番表・分割",
                    BomValue = "Bảng liền (không split)",
                    DrawingValue = "(Bảng đang bị tách Split)",
                    Source = "ASSEMBLY_TABLE_PROPERTY",
                    Status = DrawingBomCheckStatus.Warning,
                    HasDrawingLocation = summaryTable.HasPosition,
                    DrawingX = summaryTable.X,
                    DrawingY = summaryTable.Y,
                    DrawingViewName = summaryTable.ViewName ?? "",
                    Message = "Bảng 合番 / 重量 / 数量 đang bị tách làm nhiều đoạn (Split Table). Hãy gộp lại (Un-split) để tránh sót dòng khi in/kiểm tra."
                });
            }

            if (summaryTable.HiddenRowCount > 0)
            {
                string rowList = summaryTable.HiddenRowIndices.Count > 0
                    ? string.Join(", ", summaryTable.HiddenRowIndices.Select(r => (r + 1).ToString(CultureInfo.InvariantCulture)))
                    : "";
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:合番表・非表示行",
                    BomValue = "0 dòng ẩn",
                    DrawingValue = $"{summaryTable.HiddenRowCount} dòng đang ẩn" + (!string.IsNullOrWhiteSpace(rowList) ? $" (dòng {rowList})" : ""),
                    Source = "ASSEMBLY_TABLE_PROPERTY",
                    Status = DrawingBomCheckStatus.Warning,
                    HasDrawingLocation = summaryTable.HasPosition,
                    DrawingX = summaryTable.X,
                    DrawingY = summaryTable.Y,
                    DrawingViewName = summaryTable.ViewName ?? "",
                    Message = "Bảng 合番 / 重量 / 数量 có dòng đang bị ẩn (Hide Row). Kiểm tra lại xem có dòng nào bị ẩn nhầm không."
                });
            }

            if (!isOffSheet && outsideSheetTables != null)
            {
                List<TableDiagnosticInfo> extraOffSheetSummaries = FindAllAssemblySummaryTables(outsideSheetTables);
                if (extraOffSheetSummaries.Count > 0)
                {
                    TableDiagnosticInfo firstOff = extraOffSheetSummaries[0];
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番表・枠外重複",
                        BomValue = "Không có bảng thừa ngoài khung",
                        DrawingValue = $"{extraOffSheetSummaries.Count} bảng ngoài khung (X={firstOff.X * 1000.0:0.0}mm, Y={firstOff.Y * 1000.0:0.0}mm)",
                        Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                        Status = DrawingBomCheckStatus.Warning,
                        HasDrawingLocation = firstOff.HasPosition,
                        DrawingX = firstOff.X,
                        DrawingY = firstOff.Y,
                        DrawingViewName = firstOff.ViewName ?? "",
                        Message = "Ngoài bảng 合番 trong khung bản vẽ, còn có bảng 合番 dư bị kéo ra ngoài khung. Nên xóa bảng thừa ngoài khung."
                    });
                }
            }

            if (!isOffSheet && insideTables != null && summaryTable.HasFootprint)
            {
                foreach (TableDiagnosticInfo other in insideTables)
                {
                    if (other == null || ReferenceEquals(other, summaryTable) || !other.HasFootprint)
                        continue;

                    if (TablesOverlapSignificantly(
                        summaryTable.MinX, summaryTable.MinY, summaryTable.MaxX, summaryTable.MaxY,
                        other.MinX, other.MinY, other.MaxX, other.MaxY, 0.001))
                    {
                        string otherLabel = GetFriendlyTableLabel(other);
                        itemResult.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = "ASM:合番表・重なり",
                            BomValue = "Không chồng lấn bảng khác",
                            DrawingValue = $"Đè lên {otherLabel}",
                            Source = "ASSEMBLY_TABLE_PROPERTY",
                            Status = DrawingBomCheckStatus.Warning,
                            HasDrawingLocation = summaryTable.HasPosition,
                            DrawingX = summaryTable.X,
                            DrawingY = summaryTable.Y,
                            DrawingViewName = summaryTable.ViewName ?? "",
                            Message = $"Bảng 合番 / 重量 / 数量 đang bị chồng lấn diện tích với {otherLabel} (> 1mm). Hãy căn lại vị trí để tránh che chữ."
                        });
                        break;
                    }
                }
            }
        }

        private static DrawingBomFieldResult CreateMissingSummaryTableField(
            string expectedGoban,
            double sheetWidthMeters,
            double sheetHeightMeters,
            string sheetName = "",
            int sheetCount = 1,
            string missingColumns = "",
            bool partialTableIsOutside = false,
            TableDiagnosticInfo partialTable = null)
        {
            string sheetInfo = (sheetWidthMeters > 0.0 && sheetHeightMeters > 0.0)
                ? $"{sheetWidthMeters * 1000.0:0}×{sheetHeightMeters * 1000.0:0}mm"
                : "";

            bool isPartial = !string.IsNullOrWhiteSpace(missingColumns);
            string drawingVal = isPartial
                ? (partialTableIsOutside
                    ? $"(Bảng ngoài khung thiếu cột: {missingColumns})"
                    : $"(Thiếu cột tiêu đề: {missingColumns})")
                : "(Không có bảng 合番)";

            var sb = new StringBuilder();
            if (isPartial)
            {
                sb.Append($"Bảng tổng hợp UNIT bị thiếu cột tiêu đề bắt buộc: {missingColumns}");
                if (partialTableIsOutside)
                    sb.Append(" và đang nằm ngoài khung bản vẽ");
                sb.Append(". Cần đủ 3 cột 合番 / 重量 / 数量.");
            }
            else
            {
                sb.Append("Không tìm thấy bảng 合番 / 重量 / 数量 trên Sheet hiện tại");
                if (!string.IsNullOrWhiteSpace(sheetName))
                    sb.Append($" ('{sheetName}')");
                if (!string.IsNullOrWhiteSpace(sheetInfo))
                    sb.Append($" (khổ {sheetInfo})");
                sb.Append(" (kể cả vùng ngoài khung bản vẽ).");
                if (sheetCount > 1)
                    sb.Append($" Lưu ý: Drawing có {sheetCount} sheet — kiểm tra xem bảng có đang nằm ở Sheet khác không.");
            }

            return new DrawingBomFieldResult
            {
                FieldName = "ASM:合番表",
                BomValue = !string.IsNullOrWhiteSpace(expectedGoban) ? expectedGoban.Trim() : "合番 / 重量 / 数量",
                DrawingValue = drawingVal,
                Source = "ASSEMBLY_TABLE_MISSING",
                Status = DrawingBomCheckStatus.NG,
                HasDrawingLocation = partialTable != null && partialTable.HasPosition,
                DrawingX = partialTable != null ? partialTable.X : 0.0,
                DrawingY = partialTable != null ? partialTable.Y : 0.0,
                DrawingViewName = partialTable != null ? (partialTable.ViewName ?? "") : "",
                Message = sb.ToString()
            };
        }

        internal static DrawingBomFieldResult CreateOutsideSheetSummaryTableField(
            string expectedGoban,
            double tableX,
            double tableY,
            double sheetWidthMeters,
            double sheetHeightMeters,
            string viewName)
        {
            string posDetail = "X=" + (tableX * 1000.0).ToString("F1", CultureInfo.InvariantCulture) +
                "mm, Y=" + (tableY * 1000.0).ToString("F1", CultureInfo.InvariantCulture) + "mm";
            if (sheetWidthMeters > 0.0 && sheetHeightMeters > 0.0)
            {
                posDetail += "; khung " + (sheetWidthMeters * 1000.0).ToString("F0", CultureInfo.InvariantCulture) +
                    "×" + (sheetHeightMeters * 1000.0).ToString("F0", CultureInfo.InvariantCulture) + "mm";
            }

            return new DrawingBomFieldResult
            {
                FieldName = "ASM:合番表",
                BomValue = !string.IsNullOrWhiteSpace(expectedGoban) ? expectedGoban.Trim() : "(Trong khung bản vẽ)",
                DrawingValue = "(Nằm ngoài khung bản vẽ)",
                Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                Status = DrawingBomCheckStatus.NG,
                HasDrawingLocation = true,
                DrawingX = tableX,
                DrawingY = tableY,
                DrawingViewName = viewName ?? "",
                Message = "Bảng 合番 / 重量 / 数量 đang nằm ngoài khung khổ giấy (" + posDetail +
                    "). Hãy kéo bảng vào trong khung bản vẽ, lưu lại và chạy CHECK DRAWING lại."
            };
        }

        internal sealed class UnitAssemblyRecord
        {
            public int BomRowIndex { get; set; } = -1;
            public DataGridViewRow BomRow { get; set; }
            public string BomItemNumber { get; set; } = "";
            public string PartNumber { get; set; } = "";
            public string ComponentName { get; set; } = "";
            public string AssemblyPath { get; set; } = "";
            public string DrawingPath { get; set; } = "";
            public string ConfigurationName { get; set; } = "";
            public string Goban { get; set; } = "";
            public string GobanNormalized { get; set; } = "";
            public string Weight { get; set; } = "";
            public string BomQuantity { get; set; } = "";
            public string PropertyQuantity { get; set; } = "";
            public string ComponentSignature { get; set; } = "";
            public bool HasComponentSignature { get; set; }
            public List<SharedUnitPartCount> ChildPartCounts { get; } = new List<SharedUnitPartCount>();
            public ModelPropertyLinkAudit WeightLinkAudit { get; set; }
        }

        internal sealed class UnitAssemblyIndex
        {
            private readonly List<UnitAssemblyRecord> records = new List<UnitAssemblyRecord>();
            private readonly Dictionary<int, UnitAssemblyRecord> byRowIndex = new Dictionary<int, UnitAssemblyRecord>();
            private readonly Dictionary<string, UnitAssemblyRecord> byAssemblyPath = new Dictionary<string, UnitAssemblyRecord>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, List<UnitAssemblyRecord>> byGoban = new Dictionary<string, List<UnitAssemblyRecord>>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, List<UnitAssemblyRecord>> byComponentSignature = new Dictionary<string, List<UnitAssemblyRecord>>(StringComparer.OrdinalIgnoreCase);

            public IReadOnlyList<UnitAssemblyRecord> Records => records;

            public void Add(UnitAssemblyRecord record)
            {
                if (record == null)
                    return;

                record.GobanNormalized = NormalizeGobanToken(record.Goban);
                records.Add(record);

                if (record.BomRowIndex >= 0 && !byRowIndex.ContainsKey(record.BomRowIndex))
                    byRowIndex[record.BomRowIndex] = record;

                string normPath = SafeNormalizeFullPath(record.AssemblyPath);
                if (!string.IsNullOrWhiteSpace(normPath) && !byAssemblyPath.ContainsKey(normPath))
                    byAssemblyPath[normPath] = record;

                if (!string.IsNullOrWhiteSpace(record.GobanNormalized))
                {
                    List<UnitAssemblyRecord> list;
                    if (!byGoban.TryGetValue(record.GobanNormalized, out list))
                    {
                        list = new List<UnitAssemblyRecord>();
                        byGoban[record.GobanNormalized] = list;
                    }
                    list.Add(record);
                }

                if (record.HasComponentSignature && !string.IsNullOrWhiteSpace(record.ComponentSignature))
                {
                    List<UnitAssemblyRecord> sigList;
                    if (!byComponentSignature.TryGetValue(record.ComponentSignature, out sigList))
                    {
                        sigList = new List<UnitAssemblyRecord>();
                        byComponentSignature[record.ComponentSignature] = sigList;
                    }
                    sigList.Add(record);
                }
            }

            public UnitAssemblyRecord FindByRowIndex(int rowIndex)
            {
                UnitAssemblyRecord rec;
                return rowIndex >= 0 && byRowIndex.TryGetValue(rowIndex, out rec) ? rec : null;
            }

            public UnitAssemblyRecord FindByAssemblyPath(string assemblyPath)
            {
                string norm = SafeNormalizeFullPath(assemblyPath);
                UnitAssemblyRecord rec;
                return !string.IsNullOrWhiteSpace(norm) && byAssemblyPath.TryGetValue(norm, out rec) ? rec : null;
            }

            public List<UnitAssemblyRecord> FindByGoban(string goban)
            {
                string norm = NormalizeGobanToken(goban);
                List<UnitAssemblyRecord> list;
                if (string.IsNullOrWhiteSpace(norm) || !byGoban.TryGetValue(norm, out list))
                    return new List<UnitAssemblyRecord>();
                return new List<UnitAssemblyRecord>(list);
            }

            public List<UnitAssemblyRecord> FindSharedComponentSiblings(UnitAssemblyRecord record)
            {
                var result = new List<UnitAssemblyRecord>();
                if (record == null || !record.HasComponentSignature || string.IsNullOrWhiteSpace(record.ComponentSignature))
                    return result;

                List<UnitAssemblyRecord> group;
                if (!byComponentSignature.TryGetValue(record.ComponentSignature, out group))
                    return result;

                foreach (UnitAssemblyRecord candidate in group)
                {
                    if (candidate == null || ReferenceEquals(candidate, record))
                        continue;

                    if (candidate.BomRowIndex >= 0 && record.BomRowIndex >= 0 &&
                        candidate.BomRowIndex == record.BomRowIndex)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(candidate.AssemblyPath) &&
                        !string.IsNullOrWhiteSpace(record.AssemblyPath) &&
                        PathsEqualSafe(candidate.AssemblyPath, record.AssemblyPath))
                    {
                        continue;
                    }

                    result.Add(candidate);
                }

                return result;
            }
        }

        private sealed class AssemblySummaryRowInfo
        {
            public int RowIndex { get; set; } = -1;
            public TableCellDiagnosticInfo GobanCell { get; set; }
            public TableCellDiagnosticInfo WeightCell { get; set; }
            public TableCellDiagnosticInfo QuantityCell { get; set; }
            public string GobanDisplayed { get; set; } = "";
            public string WeightDisplayed { get; set; } = "";
            public string QuantityDisplayed { get; set; } = "";
            public bool GobanIsLinked { get; set; }
            public bool WeightIsLinked { get; set; }
            public bool QuantityIsLinked { get; set; }
            public bool IsPrimaryRow { get; set; }
        }

        internal sealed class UnitDrawingCoverageEntry
        {
            public string Goban { get; set; } = "";
            public string GobanNormalized { get; set; } = "";
            public string SourceDrawingPath { get; set; } = "";
            public string BaseAssemblyName { get; set; } = "";
            public string BaseAssemblyPath { get; set; } = "";
            public string BaseGoban { get; set; } = "";
            public bool IsPrimaryOnDrawing { get; set; }
            public bool SharedComponentVerified { get; set; }
            public bool SharedComponentMismatch { get; set; }
            public List<DrawingBomFieldResult> RowFields { get; } = new List<DrawingBomFieldResult>();
            public List<string> SourceFieldNames { get; } = new List<string>();
        }

        private sealed class PendingSharedUnitSlot
        {
            public int ResultIndex { get; set; }
            public DataGridViewRow BomRow { get; set; }
            public string ResolvedPartPath { get; set; } = "";
            public string FileName { get; set; } = "";
        }

        private static string SafeNormalizeFullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "";
            try { return Path.GetFullPath(path.Trim()); }
            catch { return path.Trim(); }
        }

        internal static string BuildCanonicalComponentSignature(
            IEnumerable<Tuple<string, string>> childPathAndConfigPairs)
        {
            if (childPathAndConfigPairs == null)
                return "";

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> pair in childPathAndConfigPairs)
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.Item1))
                    continue;

                string pathOrName = pair.Item1.Trim();
                string keyName;
                try
                {
                    keyName = Path.GetFileName(pathOrName).ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(keyName))
                        keyName = pathOrName.ToLowerInvariant();
                }
                catch
                {
                    keyName = pathOrName.ToLowerInvariant();
                }

                string cfg = NormalizeText(pair.Item2 ?? "").ToLowerInvariant();
                string key = keyName + "|" + cfg;
                int prev;
                counts[key] = counts.TryGetValue(key, out prev) ? prev + 1 : 1;
            }

            if (counts.Count == 0)
                return "";

            var sorted = counts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .Select(k => k + "=" + counts[k].ToString(CultureInfo.InvariantCulture));
            return string.Join(";", sorted);
        }

        private static string ReadLiveAssemblyComponentSignature(
            ModelDoc2 assemblyModel,
            Component2 bomComponent,
            out bool hasSignature)
        {
            List<SharedUnitPartCount> unused;
            return ReadLiveAssemblyComponentSignature(assemblyModel, bomComponent, "", out hasSignature, out unused);
        }

        private static string ReadLiveAssemblyComponentSignature(
            ModelDoc2 assemblyModel,
            Component2 bomComponent,
            string configurationName,
            out bool hasSignature,
            out List<SharedUnitPartCount> partCounts)
        {
            hasSignature = false;
            partCounts = new List<SharedUnitPartCount>();
            var pairs = new List<Tuple<string, string>>();
            bool internalIdMismatch = false;

            try
            {
                Component2 rootComp = null;
                if (assemblyModel != null)
                {
                    Configuration cfg = null;
                    try
                    {
                        cfg = !string.IsNullOrWhiteSpace(configurationName)
                            ? assemblyModel.GetConfigurationByName(configurationName) as Configuration
                            : null;
                    }
                    catch { }
                    if (cfg == null)
                    {
                        try { cfg = assemblyModel.ConfigurationManager?.ActiveConfiguration; } catch { }
                    }
                    if (cfg != null)
                    {
                        try { rootComp = cfg.GetRootComponent3(true) as Component2; } catch { }
                    }
                }

                if (rootComp != null)
                {
                    CollectLeafPartsRecursive(rootComp, pairs, ref internalIdMismatch);
                }

                if (internalIdMismatch)
                {
                    pairs.Clear();
                }
                else if (pairs.Count == 0)
                {
                    object[] children = null;
                    AssemblyDoc asmDoc = assemblyModel as AssemblyDoc;
                    if (asmDoc != null)
                    {
                        try { children = asmDoc.GetComponents(true) as object[]; }
                        catch { }
                    }

                    if ((children == null || children.Length == 0) && bomComponent != null)
                    {
                        try { children = bomComponent.GetChildren() as object[]; }
                        catch { }
                    }

                    if (children != null)
                    {
                        foreach (object obj in children)
                        {
                            Component2 child = obj as Component2;
                            if (child == null)
                                continue;

                            bool suppressed = false;
                            bool envelope = false;
                            try { suppressed = child.IsSuppressed(); } catch { }
                            try { envelope = child.IsEnvelope(); } catch { }
                            if (suppressed || envelope)
                                continue;

                            string childPath = "";
                            string childCfg = "";
                            try { childPath = child.GetPathName() ?? ""; } catch { }
                            try { childCfg = child.ReferencedConfiguration ?? ""; } catch { }

                            if (string.IsNullOrWhiteSpace(childPath))
                            {
                                try { childPath = child.Name2 ?? ""; } catch { }
                            }

                            if (!string.IsNullOrWhiteSpace(childPath) &&
                                !IsAssemblyModelPath(childPath) &&
                                Has3DBodyIfResolved(child))
                            {
                                pairs.Add(Tuple.Create(childPath, childCfg));
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug("[UNIT COMP SIG ERROR] " + ex.Message);
            }

            if (internalIdMismatch)
                return "";

            partCounts = SharedUnitDrawingMerger.BuildPartCountSummary(pairs);
            string signature = BuildCanonicalComponentSignature(pairs);
            hasSignature = !string.IsNullOrWhiteSpace(signature);
            return signature;
        }

        private static void CollectLeafPartsRecursive(
            Component2 parent,
            List<Tuple<string, string>> pairs,
            ref bool internalIdMismatch)
        {
            if (parent == null || internalIdMismatch)
                return;

            object[] children = null;
            try { children = parent.GetChildren() as object[]; } catch { }
            if (children == null || children.Length == 0)
                return;

            foreach (object obj in children)
            {
                Component2 child = obj as Component2;
                if (child == null)
                    continue;

                int supState = -1;
                try { supState = child.GetSuppression2(); } catch { }
                if (supState == (int)swComponentSuppressionState_e.swComponentInternalIdMismatch)
                {
                    internalIdMismatch = true;
                    return;
                }
                if (supState == (int)swComponentSuppressionState_e.swComponentSuppressed)
                    continue;

                bool suppressed = false;
                bool envelope = false;
                try { suppressed = child.IsSuppressed(); } catch { }
                try { envelope = child.IsEnvelope(); } catch { }
                if (suppressed || envelope)
                    continue;

                string childPath = "";
                string childCfg = "";
                try { childPath = child.GetPathName() ?? ""; } catch { }
                try { childCfg = child.ReferencedConfiguration ?? ""; } catch { }
                if (string.IsNullOrWhiteSpace(childPath))
                {
                    try { childPath = child.Name2 ?? ""; } catch { }
                }
                if (string.IsNullOrWhiteSpace(childPath))
                    continue;

                if (IsAssemblyModelPath(childPath))
                {
                    CollectLeafPartsRecursive(child, pairs, ref internalIdMismatch);
                    if (internalIdMismatch) return;
                }
                else if (Has3DBodyIfResolved(child))
                {
                    pairs.Add(Tuple.Create(childPath, childCfg));
                }
            }
        }

        private static bool Has3DBodyIfResolved(Component2 component)
        {
            if (component == null)
                return false;

            int supState = -1;
            try { supState = component.GetSuppression2(); } catch { }
            if (supState != (int)swComponentSuppressionState_e.swComponentResolved &&
                supState != (int)swComponentSuppressionState_e.swComponentFullyResolved)
            {
                // Lightweight components cannot report 3D bodies without resolving; keep fail-safe
                return true;
            }

            try
            {
                object info;
                object solidBodies = component.GetBodies3((int)swBodyType_e.swSolidBody, out info);
                if (solidBodies is Array solidArr && solidArr.Length > 0)
                    return true;

                object sheetBodies = component.GetBodies3((int)swBodyType_e.swSheetBody, out info);
                if (sheetBodies is Array sheetArr && sheetArr.Length > 0)
                    return true;

                return false;
            }
            catch
            {
                return true;
            }
        }

        private UnitAssemblyIndex BuildUnitAssemblyIndex(List<string> searchDirectories)
        {
            var index = new UnitAssemblyIndex();
            if (bomGrid == null || bomGrid.Rows == null || bomGrid.Rows.Count == 0)
                return index;

            foreach (DataGridViewRow row in bomGrid.Rows)
            {
                if (row == null || row.IsNewRow)
                    continue;

                string fileName = GetCellText(row, 5);
                Component2 firstComp = null;
                ModelDoc2 liveModel = null;
                string compCfg = "";
                string resolvedAsmPath = "";

                object tag = row.Tag;
                if (tag is object[] comps && comps.Length > 0)
                {
                    foreach (object obj in comps)
                    {
                        Component2 c = obj as Component2;
                        if (c == null) continue;
                        firstComp = c;
                        try { resolvedAsmPath = c.GetPathName() ?? ""; } catch { }
                        try { liveModel = c.GetModelDoc2() as ModelDoc2; } catch { }
                        try { compCfg = c.ReferencedConfiguration ?? ""; } catch { }
                        if (liveModel != null || !string.IsNullOrWhiteSpace(resolvedAsmPath))
                            break;
                    }
                }

                string drawingPath = ResolveDrawingPath(row, searchDirectories, out string pathFromResolver);
                if (string.IsNullOrWhiteSpace(resolvedAsmPath))
                    resolvedAsmPath = pathFromResolver;

                bool isUnitRow =
                    IsAssemblyDocument(liveModel) ||
                    IsAssemblyModelPath(resolvedAsmPath) ||
                    IsAssemblyModelPath(fileName);

                if (!isUnitRow)
                    continue;

                bool openedTemporarily = false;
                try
                {
                    if (liveModel == null && swApp != null && !string.IsNullOrWhiteSpace(resolvedAsmPath))
                    {
                        liveModel = swApp.GetOpenDocumentByName(resolvedAsmPath) as ModelDoc2;
                    }

                    if (liveModel == null && !string.IsNullOrWhiteSpace(resolvedAsmPath) && File.Exists(resolvedAsmPath))
                    {
                        liveModel = OpenAssemblyDocumentSilentReadOnly(resolvedAsmPath, out openedTemporarily);
                    }

                    if (string.IsNullOrWhiteSpace(compCfg) && liveModel != null)
                        compCfg = GetSafeActiveConfigurationName(liveModel);

                    string goban = liveModel != null
                        ? GetModelCustomProperty(liveModel, compCfg, "合番")
                        : "";
                    string weight = liveModel != null
                        ? GetModelCustomProperty(liveModel, compCfg, "重量")
                        : "";
                    string propQty = liveModel != null
                        ? GetModelCustomProperty(liveModel, compCfg, "数量")
                        : "";
                    if (string.IsNullOrWhiteSpace(propQty) && liveModel != null)
                        propQty = GetModelCustomProperty(liveModel, compCfg, "Qty");
                    ModelPropertyLinkAudit weightAudit = liveModel != null
                        ? ReadModelPropertyLinkAudit(liveModel, compCfg, "重量")
                        : null;

                    bool hasSig;
                    List<SharedUnitPartCount> partCounts;
                    string sig = ReadLiveAssemblyComponentSignature(liveModel, firstComp, compCfg, out hasSig, out partCounts);

                    string compName = Path.GetFileNameWithoutExtension(
                        !string.IsNullOrWhiteSpace(resolvedAsmPath) ? resolvedAsmPath : fileName);

                    var rec = new UnitAssemblyRecord
                    {
                        BomRowIndex = row.Index,
                        BomRow = row,
                        BomItemNumber = GetBomNumberValues(row)?.ItemNumber ?? "",
                        PartNumber = GetCellText(row, 1),
                        ComponentName = compName ?? "",
                        AssemblyPath = resolvedAsmPath ?? "",
                        DrawingPath = (!string.IsNullOrWhiteSpace(drawingPath) && File.Exists(drawingPath)) ? drawingPath : "",
                        ConfigurationName = compCfg ?? "",
                        Goban = (goban ?? "").Trim(),
                        Weight = (weight ?? "").Trim(),
                        BomQuantity = GetBomQuantityFromRow(row),
                        PropertyQuantity = (propQty ?? "").Trim(),
                        ComponentSignature = sig,
                        HasComponentSignature = hasSig,
                        WeightLinkAudit = weightAudit
                    };
                    if (partCounts != null)
                        rec.ChildPartCounts.AddRange(partCounts);

                    index.Add(rec);

                    LogDebug(
                        $"[UNIT INDEX] row={rec.BomRowIndex} item=\"{rec.BomItemNumber}\" " +
                        $"asm=\"{rec.ComponentName}\" goban=\"{rec.Goban}\" weight=\"{rec.Weight}\" " +
                        $"bomQty=\"{rec.BomQuantity}\" hasDrw={!string.IsNullOrWhiteSpace(rec.DrawingPath)} " +
                        $"hasSig={rec.HasComponentSignature}");
                }
                catch (Exception ex)
                {
                    LogDebug($"[UNIT INDEX WARN] row={row.Index} file=\"{fileName}\" error=\"{ex.Message}\"");
                }
                finally
                {
                    if (openedTemporarily && liveModel != null)
                    {
                        string closeTitle = "";
                        try { closeTitle = liveModel.GetTitle(); } catch { }
                        SafeCloseDocument(closeTitle);
                    }
                }
            }

            return index;
        }

        private UnitAssemblyRecord ResolveOrCreatePrimaryUnitRecord(
            UnitAssemblyIndex unitIndex,
            DrawingCheckItemResult itemResult,
            ModelDoc2 assemblyModel,
            string configurationName,
            string bomQuantity)
        {
            string asmPath = itemResult?.PartPath ?? "";
            if (string.IsNullOrWhiteSpace(asmPath) && assemblyModel != null)
            {
                try { asmPath = assemblyModel.GetPathName() ?? ""; } catch { }
            }

            UnitAssemblyRecord rec = null;
            if (unitIndex != null)
            {
                if (itemResult != null && itemResult.BomRowIndex >= 0)
                    rec = unitIndex.FindByRowIndex(itemResult.BomRowIndex);
                if (rec == null && !string.IsNullOrWhiteSpace(asmPath))
                    rec = unitIndex.FindByAssemblyPath(asmPath);
            }

            if (rec != null)
            {
                if (string.IsNullOrWhiteSpace(rec.Goban))
                    rec.Goban = GetModelCustomProperty(assemblyModel, configurationName, "合番");
                if (string.IsNullOrWhiteSpace(rec.Weight))
                    rec.Weight = GetModelCustomProperty(assemblyModel, configurationName, "重量");
                if (string.IsNullOrWhiteSpace(rec.BomQuantity))
                    rec.BomQuantity = (bomQuantity ?? "").Trim();
                if (rec.WeightLinkAudit == null && assemblyModel != null)
                    rec.WeightLinkAudit = ReadModelPropertyLinkAudit(assemblyModel, configurationName, "重量");
                if (!rec.HasComponentSignature && assemblyModel != null)
                {
                    bool hasSig;
                    string sig = ReadLiveAssemblyComponentSignature(assemblyModel, null, out hasSig);
                    rec.ComponentSignature = sig;
                    rec.HasComponentSignature = hasSig;
                }
                rec.GobanNormalized = NormalizeGobanToken(rec.Goban);
                return rec;
            }

            bool createdHasSig = false;
            string createdSig = assemblyModel != null
                ? ReadLiveAssemblyComponentSignature(assemblyModel, null, out createdHasSig)
                : "";

            var created = new UnitAssemblyRecord
            {
                BomRowIndex = itemResult != null ? itemResult.BomRowIndex : -1,
                BomItemNumber = itemResult?.BomItemNumber ?? "",
                PartNumber = itemResult?.PartNumber ?? "",
                ComponentName = !string.IsNullOrWhiteSpace(itemResult?.Component)
                    ? itemResult.Component
                    : Path.GetFileNameWithoutExtension(asmPath ?? ""),
                AssemblyPath = asmPath ?? "",
                DrawingPath = itemResult?.DrawingPath ?? "",
                ConfigurationName = configurationName ?? "",
                Goban = GetModelCustomProperty(assemblyModel, configurationName, "合番"),
                Weight = GetModelCustomProperty(assemblyModel, configurationName, "重量"),
                BomQuantity = (bomQuantity ?? "").Trim(),
                ComponentSignature = createdSig,
                HasComponentSignature = createdHasSig,
                WeightLinkAudit = ReadModelPropertyLinkAudit(assemblyModel, configurationName, "重量")
            };
            created.GobanNormalized = NormalizeGobanToken(created.Goban);
            return created;
        }

        private static List<AssemblySummaryRowInfo> ExtractAssemblySummaryRows(
            TableDiagnosticInfo table,
            int headerRow,
            string primaryGoban)
        {
            bool dummy;
            return ExtractAssemblySummaryRows(table, headerRow, primaryGoban, out dummy);
        }

        private static List<AssemblySummaryRowInfo> ExtractAssemblySummaryRows(
            TableDiagnosticInfo table,
            int headerRow,
            string primaryGoban,
            out bool hasInternalBlankRow)
        {
            hasInternalBlankRow = false;
            var rows = new List<AssemblySummaryRowInfo>();
            if (table == null || headerRow < 0)
                return rows;

            int gobanCol = FindTableHeaderColumn(table, "合番", headerRow);
            int weightCol = FindTableHeaderColumn(table, "重量", headerRow);
            int qtyCol = FindTableHeaderColumn(table, "数量", headerRow);

            if (gobanCol < 0 && qtyCol < 0 && weightCol < 0)
                return rows;

            bool sawBlankAfterData = false;

            for (int r = headerRow + 1; r < table.RowCount; r++)
            {
                TableCellDiagnosticInfo gobanCell = gobanCol >= 0 ? FindTableCell(table, r, gobanCol) : null;
                TableCellDiagnosticInfo weightCell = weightCol >= 0 ? FindTableCell(table, r, weightCol) : null;
                TableCellDiagnosticInfo qtyCell = qtyCol >= 0 ? FindTableCell(table, r, qtyCol) : null;

                string gobanText = CleanTableCellText(gobanCell?.DisplayedText ?? "");
                string weightText = CleanTableCellText(weightCell?.DisplayedText ?? "");
                string qtyText = CleanTableCellText(qtyCell?.DisplayedText ?? "");

                string gobanRaw = gobanCell?.RawText ?? "";
                string weightRaw = weightCell?.RawText ?? "";
                string qtyRaw = qtyCell?.RawText ?? "";

                bool allBlank =
                    string.IsNullOrWhiteSpace(gobanText) &&
                    string.IsNullOrWhiteSpace(weightText) &&
                    string.IsNullOrWhiteSpace(qtyText) &&
                    string.IsNullOrWhiteSpace(gobanRaw) &&
                    string.IsNullOrWhiteSpace(weightRaw) &&
                    string.IsNullOrWhiteSpace(qtyRaw);

                if (allBlank)
                {
                    if (rows.Count > 0)
                        sawBlankAfterData = true;
                    continue;
                }

                if (sawBlankAfterData)
                    hasInternalBlankRow = true;

                if (!string.IsNullOrWhiteSpace(gobanText) && HeaderMatchesLogicalName(gobanText, "合番"))
                    continue;

                rows.Add(new AssemblySummaryRowInfo
                {
                    RowIndex = r,
                    GobanCell = gobanCell,
                    WeightCell = weightCell,
                    QuantityCell = qtyCell,
                    GobanDisplayed = gobanText,
                    WeightDisplayed = weightText,
                    QuantityDisplayed = qtyText,
                    GobanIsLinked = ContainsTablePropertyExpression(gobanRaw),
                    WeightIsLinked = ContainsTablePropertyExpression(weightRaw),
                    QuantityIsLinked = ContainsTablePropertyExpression(qtyRaw)
                });
            }

            if (rows.Count > 0)
            {
                string normPrimary = NormalizeGobanToken(primaryGoban);
                int primaryIndex = -1;
                if (!string.IsNullOrWhiteSpace(normPrimary))
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (string.Equals(
                                NormalizeGobanToken(rows[i].GobanDisplayed),
                                normPrimary,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            primaryIndex = i;
                            break;
                        }
                    }
                }
                if (primaryIndex < 0)
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (rows[i].GobanIsLinked)
                        {
                            primaryIndex = i;
                            break;
                        }
                    }
                }
                if (primaryIndex < 0)
                    primaryIndex = 0;

                rows[primaryIndex].IsPrimaryRow = true;
            }

            return rows;
        }

        private static void CheckPrimaryRowPropertyLinkAudit(
            DrawingCheckItemResult itemResult,
            List<AssemblySummaryRowInfo> rows,
            TableDiagnosticInfo summaryTable)
        {
            if (itemResult == null || rows == null || rows.Count == 0 || summaryTable == null)
                return;

            AssemblySummaryRowInfo primaryRow = rows.FirstOrDefault(r => r != null && r.IsPrimaryRow);
            if (primaryRow == null)
                return;

            var unlinkedCols = new List<string>();
            if (primaryRow.GobanCell != null && primaryRow.GobanCell.RawTextReadSucceeded &&
                !ContainsTablePropertyExpression(primaryRow.GobanCell.RawText))
            {
                unlinkedCols.Add("合番");
            }
            if (primaryRow.WeightCell != null && primaryRow.WeightCell.RawTextReadSucceeded &&
                !ContainsTablePropertyExpression(primaryRow.WeightCell.RawText))
            {
                unlinkedCols.Add("重量");
            }
            if (primaryRow.QuantityCell != null && primaryRow.QuantityCell.RawTextReadSucceeded &&
                !ContainsTablePropertyExpression(primaryRow.QuantityCell.RawText))
            {
                unlinkedCols.Add("数量");
            }

            if (unlinkedCols.Count > 0)
            {
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:合番表・リンク",
                    BomValue = "$PRPSHEET (dòng gốc)",
                    DrawingValue = $"Nhập tay / mất link: {string.Join(", ", unlinkedCols)}",
                    Source = "ASSEMBLY_TABLE_PROPERTY_LINK",
                    Status = DrawingBomCheckStatus.Warning,
                    HasDrawingLocation = summaryTable.HasPosition,
                    DrawingX = summaryTable.X,
                    DrawingY = summaryTable.Y,
                    DrawingViewName = summaryTable.ViewName ?? "",
                    Message =
                        $"Dòng gốc trên bảng 合番 (dòng {primaryRow.RowIndex + 1}) có cột nhập tay / mất liên kết $PRPSHEET: {string.Join(", ", unlinkedCols)}. Dòng gốc nên dùng $PRPSHEET để tự cập nhật theo Assembly."
                });
            }
        }

        private static int EvaluateAssemblySummaryTableCore(
            DrawingCheckItemResult itemResult,
            DrawingDisplayedData drawingData,
            TableDiagnosticInfo summaryTable,
            UnitAssemblyRecord primaryRecord,
            UnitAssemblyIndex unitIndex,
            HashSet<string> checkedLogicalNames,
            Dictionary<string, List<UnitDrawingCoverageEntry>> coverageByGoban,
            List<UnitDrawingCoverageEntry> registeredCoverages = null)
        {
            if (itemResult == null || drawingData == null || summaryTable == null || primaryRecord == null)
                return 0;

            if (string.IsNullOrWhiteSpace(itemResult.Goban) && !string.IsNullOrWhiteSpace(primaryRecord.Goban))
                itemResult.Goban = primaryRecord.Goban;

            int headerRow = FindAssemblySummaryHeaderRow(summaryTable);
            if (headerRow < 0)
                return 0;

            bool hasInternalBlankRow;
            List<AssemblySummaryRowInfo> rows =
                ExtractAssemblySummaryRows(summaryTable, headerRow, primaryRecord.Goban, out hasInternalBlankRow);

            int addedStructural = 0;
            if (hasInternalBlankRow)
            {
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:合番表・空行",
                    BomValue = "Không có dòng trống xen giữa",
                    DrawingValue = "(Có dòng trống trong bảng)",
                    Source = "ASSEMBLY_TABLE_PROPERTY",
                    Status = DrawingBomCheckStatus.Warning,
                    HasDrawingLocation = summaryTable.HasPosition,
                    DrawingX = summaryTable.X,
                    DrawingY = summaryTable.Y,
                    DrawingViewName = summaryTable.ViewName ?? "",
                    Message = "Bảng 合番 / 重量 / 数量 có dòng trống xen giữa các dòng dữ liệu. Nên xóa dòng trống thừa để tránh lỗi đọc/hiển thị."
                });
                addedStructural++;
            }

            if (rows.Count == 0)
            {
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = summaryTable.IsOutsideSheet ? "ASM:合番表・内容" : "ASM:合番表",
                    BomValue = !string.IsNullOrWhiteSpace(primaryRecord.Goban) ? primaryRecord.Goban : "(Có dòng dữ liệu UNIT)",
                    DrawingValue = "(Bảng rỗng - chưa có dữ liệu)",
                    Source = "ASSEMBLY_TABLE_EMPTY",
                    Status = DrawingBomCheckStatus.NG,
                    HasDrawingLocation = summaryTable.HasPosition,
                    DrawingX = summaryTable.X,
                    DrawingY = summaryTable.Y,
                    DrawingViewName = summaryTable.ViewName ?? "",
                    Message = summaryTable.IsOutsideSheet
                        ? "Bảng 合番 / 重量 / 数量 ngoài khung cũng chưa có dòng dữ liệu nào."
                        : "Bảng 合番 / 重量 / 数量 trên Drawing chỉ có dòng tiêu đề, chưa có dòng dữ liệu nào."
                });
                return addedStructural + 1;
            }

            CheckPrimaryRowPropertyLinkAudit(itemResult, rows, summaryTable);

            // Single-row UNIT summary table: preserve exact legacy field names
            // ("ASM:合番", "ASM:重量", "ASM:数量") for 100% backward compatibility.
            if (rows.Count == 1)
            {
                AssemblySummaryRowInfo singleRow = rows[0];
                int addedSingle = addedStructural;

                var singleCov = new UnitDrawingCoverageEntry
                {
                    Goban = !string.IsNullOrWhiteSpace(singleRow.GobanDisplayed) ? singleRow.GobanDisplayed : primaryRecord.Goban,
                    GobanNormalized = NormalizeGobanToken(!string.IsNullOrWhiteSpace(singleRow.GobanDisplayed) ? singleRow.GobanDisplayed : primaryRecord.Goban),
                    SourceDrawingPath = itemResult.DrawingPath ?? "",
                    BaseAssemblyName = primaryRecord.ComponentName ?? "",
                    BaseAssemblyPath = primaryRecord.AssemblyPath ?? "",
                    BaseGoban = primaryRecord.Goban ?? "",
                    IsPrimaryOnDrawing = true,
                    SharedComponentVerified = true
                };

                addedSingle += EmitUnitSummaryRowFields(
                    itemResult,
                    drawingData,
                    summaryTable,
                    headerRow,
                    singleRow,
                    primaryRecord,
                    primaryRecord,
                    useRowSuffix: false,
                    rowTag: "",
                    checkedLogicalNames: checkedLogicalNames,
                    coverageOut: singleCov,
                    isDuplicateGoban: false,
                    sharedComponentCheckOk: true,
                    sharedComponentUnverified: false);

                if (primaryRecord.WeightLinkAudit != null)
                {
                    ApplyAssemblyMassLinkAuditFromAudit(itemResult, primaryRecord.WeightLinkAudit, "ASM:重量");
                }

                RegisterUnitDrawingCoverage(coverageByGoban, singleCov, registeredCoverages);
                return addedSingle;
            }

            // Multi-row UNIT summary table (shared UNIT drawing / 共通図, e.g., K1 + K3).
            int added = addedStructural;
            checkedLogicalNames?.Add("合番");
            checkedLogicalNames?.Add("重量");
            checkedLogicalNames?.Add("数量");

            var drawingGobans = new List<string>();
            var expectedGobans = new List<string>();
            var overviewIssues = new List<string>();
            var seenRowGobans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Insert overview field placeholder first so it appears above individual [K1], [K3] rows.
            var overviewField = new DrawingBomFieldResult
            {
                FieldName = "ASM:合番一覧",
                Source = "ASSEMBLY_SHARED_SUMMARY_TABLE",
                Status = DrawingBomCheckStatus.OK
            };
            itemResult.Fields.Add(overviewField);
            added++;

            TableCellDiagnosticInfo overviewAnchorCell =
                rows[0].GobanCell ?? rows[0].WeightCell ?? rows[0].QuantityCell;
            if (overviewAnchorCell != null)
            {
                SaveDrawingTableValueLocation(drawingData, "合番一覧", summaryTable, overviewAnchorCell);
            }

            for (int i = 0; i < rows.Count; i++)
            {
                AssemblySummaryRowInfo row = rows[i];
                string rowGoban = (row.GobanDisplayed ?? "").Trim();
                string normGoban = NormalizeGobanToken(rowGoban);
                string rowTag = !string.IsNullOrWhiteSpace(rowGoban)
                    ? rowGoban
                    : ("Row" + row.RowIndex.ToString(CultureInfo.InvariantCulture));

                drawingGobans.Add(rowTag);

                bool isDuplicate = !string.IsNullOrWhiteSpace(normGoban) && !seenRowGobans.Add(normGoban);

                if (row.IsPrimaryRow)
                {
                    if (!string.IsNullOrWhiteSpace(primaryRecord.Goban))
                        expectedGobans.Add(primaryRecord.Goban);

                    var primaryCov = new UnitDrawingCoverageEntry
                    {
                        Goban = rowGoban,
                        GobanNormalized = normGoban,
                        SourceDrawingPath = itemResult.DrawingPath ?? "",
                        BaseAssemblyName = primaryRecord.ComponentName ?? "",
                        BaseAssemblyPath = primaryRecord.AssemblyPath ?? "",
                        BaseGoban = primaryRecord.Goban ?? "",
                        IsPrimaryOnDrawing = true,
                        SharedComponentVerified = true
                    };

                    added += EmitUnitSummaryRowFields(
                        itemResult,
                        drawingData,
                        summaryTable,
                        headerRow,
                        row,
                        primaryRecord,
                        primaryRecord,
                        useRowSuffix: true,
                        rowTag: rowTag,
                        checkedLogicalNames: null,
                        coverageOut: primaryCov,
                        isDuplicateGoban: isDuplicate,
                        sharedComponentCheckOk: true,
                        sharedComponentUnverified: false);

                    if (primaryRecord.WeightLinkAudit != null)
                    {
                        ApplyAssemblyMassLinkAuditFromAudit(
                            itemResult,
                            primaryRecord.WeightLinkAudit,
                            "ASM:重量 [" + rowTag + "]");
                    }

                    RegisterUnitDrawingCoverage(coverageByGoban, primaryCov, registeredCoverages);
                    if (isDuplicate)
                        overviewIssues.Add("Trùng dòng 合番 '" + rowTag + "'");
                    continue;
                }

                // Secondary row (e.g., K3 on K1.SLDDRW): resolve strictly from live Assembly/BOM index.
                List<UnitAssemblyRecord> matchedRecords = unitIndex != null
                    ? unitIndex.FindByGoban(rowGoban)
                    : new List<UnitAssemblyRecord>();

                UnitAssemblyRecord targetRecord = SelectBestMatchingUnitRecord(primaryRecord, matchedRecords);

                if (isDuplicate)
                {
                    string dupLogical = "合番 [" + rowTag + "]";
                    if (row.GobanCell != null)
                        SaveDrawingTableValueLocation(drawingData, dupLogical, summaryTable, row.GobanCell);

                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + dupLogical,
                        DrawingValue = string.IsNullOrWhiteSpace(rowGoban) ? "(Trống)" : rowGoban,
                        BomValue = targetRecord != null ? targetRecord.Goban : "(Trùng dòng)",
                        Source = "ASSEMBLY_SHARED_SUMMARY_TABLE",
                        Status = DrawingBomCheckStatus.NG,
                        Message = "Trùng dòng 合番 '" + rowTag + "' trong cùng bảng tổng hợp của bản vẽ."
                    });
                    added++;
                    overviewIssues.Add("Trùng dòng 合番 '" + rowTag + "'");
                    continue;
                }

                if (targetRecord == null)
                {
                    string orphanLogical = "合番 [" + rowTag + "]";
                    if (row.GobanCell != null)
                        SaveDrawingTableValueLocation(drawingData, orphanLogical, summaryTable, row.GobanCell);

                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + orphanLogical,
                        DrawingValue = string.IsNullOrWhiteSpace(rowGoban) ? "(Trống)" : rowGoban,
                        BomValue = "(Không có trong BOM)",
                        Source = "ASSEMBLY_SHARED_SUMMARY_TABLE",
                        Status = DrawingBomCheckStatus.NG,
                        Message = "合番 '" + rowTag + "' có trong bảng Drawing nhưng không tồn tại trong BOM / Assembly đang mở."
                    });
                    added++;
                    overviewIssues.Add("合番 '" + rowTag + "' không có trong BOM");
                    continue;
                }

                expectedGobans.Add(targetRecord.Goban);

                bool sharedCompOk = false;
                bool sharedCompUnverified = false;
                if (primaryRecord.HasComponentSignature && targetRecord.HasComponentSignature)
                {
                    sharedCompOk = string.Equals(
                        primaryRecord.ComponentSignature,
                        targetRecord.ComponentSignature,
                        StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    sharedCompUnverified = true;
                }

                var secondaryCov = new UnitDrawingCoverageEntry
                {
                    Goban = rowGoban,
                    GobanNormalized = normGoban,
                    SourceDrawingPath = itemResult.DrawingPath ?? "",
                    BaseAssemblyName = primaryRecord.ComponentName ?? "",
                    BaseAssemblyPath = primaryRecord.AssemblyPath ?? "",
                    BaseGoban = primaryRecord.Goban ?? "",
                    IsPrimaryOnDrawing = false,
                    SharedComponentVerified = sharedCompOk,
                    SharedComponentMismatch = !sharedCompOk && !sharedCompUnverified
                };

                added += EmitUnitSummaryRowFields(
                    itemResult,
                    drawingData,
                    summaryTable,
                    headerRow,
                    row,
                    primaryRecord,
                    targetRecord,
                    useRowSuffix: true,
                    rowTag: rowTag,
                    checkedLogicalNames: null,
                    coverageOut: secondaryCov,
                    isDuplicateGoban: false,
                    sharedComponentCheckOk: sharedCompOk,
                    sharedComponentUnverified: sharedCompUnverified);

                if (targetRecord.WeightLinkAudit != null)
                {
                    ApplyAssemblyMassLinkAuditFromAudit(
                        itemResult,
                        targetRecord.WeightLinkAudit,
                        "ASM:重量 [" + rowTag + "]");
                }

                if (!sharedCompOk && !sharedCompUnverified)
                    overviewIssues.Add(rowTag + " không chung Component với " + primaryRecord.Goban);
                else if (sharedCompUnverified)
                    overviewIssues.Add("Chưa xác minh cây Component của " + rowTag);

                RegisterUnitDrawingCoverage(coverageByGoban, secondaryCov, registeredCoverages);
            }

            var expectedSame3DGobans = new List<string>();
            var expectedSame3DSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(primaryRecord.Goban))
            {
                expectedSame3DGobans.Add(primaryRecord.Goban.Trim());
                expectedSame3DSet.Add(NormalizeGobanToken(primaryRecord.Goban));
            }
            if (unitIndex != null && primaryRecord.HasComponentSignature)
            {
                List<UnitAssemblyRecord> same3DSiblings = unitIndex.FindSharedComponentSiblings(primaryRecord);
                if (same3DSiblings != null && same3DSiblings.Count > 0)
                {
                    foreach (UnitAssemblyRecord sib in same3DSiblings
                        .OrderBy(r => { int n; return int.TryParse((r.BomItemNumber ?? "").Trim(), out n) ? n : int.MaxValue; })
                        .ThenBy(r => r.BomRowIndex)
                        .ThenBy(r => r.ComponentName, StringComparer.OrdinalIgnoreCase))
                    {
                        if (sib == null || string.IsNullOrWhiteSpace(sib.Goban))
                            continue;
                        string sibNorm = NormalizeGobanToken(sib.Goban);
                        if (!string.IsNullOrWhiteSpace(sibNorm) && expectedSame3DSet.Add(sibNorm))
                            expectedSame3DGobans.Add(sib.Goban.Trim());
                    }
                }
            }

            overviewField.DrawingValue = string.Join(" / ", drawingGobans);
            overviewField.BomValue = expectedSame3DGobans.Count > 0
                ? string.Join(" / ", expectedSame3DGobans)
                : (expectedGobans.Count > 0 ? string.Join(" / ", expectedGobans) : "(Không có)");

            if (overviewIssues.Count > 0)
            {
                bool hasHardError = itemResult.Fields.Any(f =>
                    f != null &&
                    !ReferenceEquals(f, overviewField) &&
                    f.Status == DrawingBomCheckStatus.NG &&
                    f.FieldName != null &&
                    f.FieldName.StartsWith("ASM:合番 [", StringComparison.OrdinalIgnoreCase));

                overviewField.Status = hasHardError
                    ? DrawingBomCheckStatus.NG
                    : DrawingBomCheckStatus.Warning;
                overviewField.Message = string.Join(" ; ", overviewIssues);
            }
            else
            {
                overviewField.Status = DrawingBomCheckStatus.OK;
                overviewField.Message = "Bản vẽ dùng chung " + rows.Count.ToString(CultureInfo.InvariantCulture) +
                    " UNIT (chung Component thực tế trong Assembly).";
            }

            LogDebug(
                $"[ASM MULTI-GOBAN SUMMARY] drawing=\"{Path.GetFileName(itemResult.DrawingPath ?? "")}\" " +
                $"rows={rows.Count} drawingGobans=\"{overviewField.DrawingValue}\" " +
                $"expected=\"{overviewField.BomValue}\" status={overviewField.Status}");

            return added;
        }

        private static UnitAssemblyRecord SelectBestMatchingUnitRecord(
            UnitAssemblyRecord primaryRecord,
            List<UnitAssemblyRecord> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return null;

            if (candidates.Count == 1)
                return candidates[0];

            // Prefer candidate that shares exact ComponentSignature with primaryRecord.
            if (primaryRecord != null && primaryRecord.HasComponentSignature)
            {
                UnitAssemblyRecord shared = candidates.FirstOrDefault(c =>
                    c != null &&
                    c.HasComponentSignature &&
                    string.Equals(c.ComponentSignature, primaryRecord.ComponentSignature, StringComparison.OrdinalIgnoreCase));
                if (shared != null)
                    return shared;
            }

            return candidates[0];
        }

        private static int EmitUnitSummaryRowFields(
            DrawingCheckItemResult itemResult,
            DrawingDisplayedData drawingData,
            TableDiagnosticInfo table,
            int headerRow,
            AssemblySummaryRowInfo row,
            UnitAssemblyRecord primaryRecord,
            UnitAssemblyRecord targetRecord,
            bool useRowSuffix,
            string rowTag,
            HashSet<string> checkedLogicalNames,
            UnitDrawingCoverageEntry coverageOut,
            bool isDuplicateGoban,
            bool sharedComponentCheckOk,
            bool sharedComponentUnverified)
        {
            int added = 0;
            string suffix = useRowSuffix ? (" [" + rowTag + "]") : "";

            // 1) 合番
            string gobanLogical = "合番" + suffix;
            if (row.GobanCell != null && (checkedLogicalNames == null || checkedLogicalNames.Add(gobanLogical)))
            {
                string drawGoban = CleanTableCellText(row.GobanDisplayed);
                string expGoban = (targetRecord?.Goban ?? "").Trim();

                if (string.IsNullOrWhiteSpace(expGoban) && row.IsPrimaryRow)
                {
                    SaveDrawingTableValueLocation(drawingData, gobanLogical, table, row.GobanCell);
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + gobanLogical,
                        DrawingValue = string.IsNullOrWhiteSpace(drawGoban) ? "(Trống)" : drawGoban,
                        BomValue = "(Trống trên Assembly 3D)",
                        Source = "ASSEMBLY_TABLE_PROPERTY",
                        Status = DrawingBomCheckStatus.Warning,
                        Message = "Assembly 3D chưa có Custom Property '合番' để đối chiếu với bảng."
                    });
                    added++;
                }
                else if (!string.IsNullOrWhiteSpace(expGoban))
                {
                    LogDebug(
                        $"[ASM TABLE FIELD] field=\"{gobanLogical}\" " +
                        $"table={table.Index} headerRow={headerRow} row={row.RowIndex} col={row.GobanCell.Column} " +
                        $"drawing=\"{drawGoban}\" expected=\"{expGoban}\" " +
                        $"expectedSource=\"ASSEMBLY_PROPERTY\" " +
                        $"source=\"{row.GobanCell.ValueSource}\" " +
                        $"apiDisplayed=\"{row.GobanCell.ApiDisplayedText}\" " +
                        $"apiDisplayedHidden=\"{row.GobanCell.ApiDisplayedTextWithHidden}\" " +
                        $"raw=\"{row.GobanCell.RawText}\" " +
                        $"X={row.GobanCell.X:F6} Y={row.GobanCell.Y:F6}");

                    SaveDrawingTableValueLocation(drawingData, gobanLogical, table, row.GobanCell);

                    var gobanField = new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + gobanLogical,
                        DrawingValue = string.IsNullOrWhiteSpace(drawGoban) ? "(Trống)" : drawGoban,
                        BomValue = expGoban,
                        Source = row.IsPrimaryRow ? "ASSEMBLY_TABLE_PROPERTY" : "SHARED_UNIT_ASSEMBLY"
                    };

                    if (isDuplicateGoban)
                    {
                        gobanField.Status = DrawingBomCheckStatus.NG;
                        gobanField.Message = "Trùng dòng 合番 '" + drawGoban + "' trong cùng bảng tổng hợp.";
                    }
                    else if (string.IsNullOrWhiteSpace(drawGoban))
                    {
                        gobanField.Status = DrawingBomCheckStatus.Warning;
                        gobanField.Message = $"Drawing không đọc được 合番, Assembly='{expGoban}'.";
                    }
                    else if (!AreAssemblyValuesEquivalent("合番", drawGoban, expGoban))
                    {
                        gobanField.Status = DrawingBomCheckStatus.NG;
                        gobanField.Message = $"Drawing='{drawGoban}' != Assembly='{expGoban}'";
                    }
                    else if (!row.IsPrimaryRow && !sharedComponentCheckOk && !sharedComponentUnverified)
                    {
                        gobanField.Status = DrawingBomCheckStatus.NG;
                        gobanField.Message =
                            $"Assembly '{targetRecord.ComponentName}' ({expGoban}) không dùng chung bộ Component thực tế với Assembly gốc '{primaryRecord.ComponentName}' ({primaryRecord.Goban}).";
                    }
                    else if (!row.IsPrimaryRow && sharedComponentUnverified)
                    {
                        gobanField.Status = DrawingBomCheckStatus.Warning;
                        gobanField.Message =
                            $"Đã khớp 合番 '{expGoban}' trong BOM nhưng chưa đọc được cây Component con để xác minh chung Component với '{primaryRecord.ComponentName}'.";
                    }
                    else
                    {
                        gobanField.Status = DrawingBomCheckStatus.OK;
                        if (!row.IsPrimaryRow)
                        {
                            gobanField.Message =
                                $"Khớp Assembly '{targetRecord.ComponentName}' (chung Component thực tế với '{primaryRecord.ComponentName}').";
                        }
                    }

                    itemResult.Fields.Add(gobanField);
                    coverageOut?.SourceFieldNames.Add(gobanField.FieldName);
                    added++;
                }
            }

            // 2) 重量
            string weightLogical = "重量" + suffix;
            if (row.WeightCell != null && (checkedLogicalNames == null || checkedLogicalNames.Add(weightLogical)))
            {
                string drawWeight = CleanTableCellText(row.WeightDisplayed);
                string expWeight = (targetRecord?.Weight ?? "").Trim();

                if (string.IsNullOrWhiteSpace(expWeight) && row.IsPrimaryRow)
                {
                    SaveDrawingTableValueLocation(drawingData, weightLogical, table, row.WeightCell);
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + weightLogical,
                        DrawingValue = string.IsNullOrWhiteSpace(drawWeight) ? "(Trống)" : drawWeight,
                        BomValue = "(Trống trên Assembly 3D)",
                        Source = "ASSEMBLY_TABLE_PROPERTY",
                        Status = DrawingBomCheckStatus.Warning,
                        Message = "Assembly 3D chưa có Custom Property '重量' để đối chiếu với bảng."
                    });
                    added++;
                }
                else if (!string.IsNullOrWhiteSpace(expWeight))
                {
                    LogDebug(
                        $"[ASM TABLE FIELD] field=\"{weightLogical}\" " +
                        $"table={table.Index} headerRow={headerRow} row={row.RowIndex} col={row.WeightCell.Column} " +
                        $"drawing=\"{drawWeight}\" expected=\"{expWeight}\" " +
                        $"expectedSource=\"ASSEMBLY_PROPERTY\" " +
                        $"source=\"{row.WeightCell.ValueSource}\" " +
                        $"apiDisplayed=\"{row.WeightCell.ApiDisplayedText}\" " +
                        $"apiDisplayedHidden=\"{row.WeightCell.ApiDisplayedTextWithHidden}\" " +
                        $"raw=\"{row.WeightCell.RawText}\" " +
                        $"X={row.WeightCell.X:F6} Y={row.WeightCell.Y:F6}");

                    SaveDrawingTableValueLocation(drawingData, weightLogical, table, row.WeightCell);

                    var weightField = new DrawingBomFieldResult
                    {
                        FieldName = "ASM:" + weightLogical,
                        DrawingValue = string.IsNullOrWhiteSpace(drawWeight) ? "(Trống)" : drawWeight,
                        BomValue = expWeight,
                        Source = (!row.IsPrimaryRow && row.WeightIsLinked)
                            ? "ASSEMBLY_TABLE_PROPERTY_SHARED_LINK"
                            : "ASSEMBLY_TABLE_PROPERTY"
                    };

                    if (string.IsNullOrWhiteSpace(drawWeight))
                    {
                        weightField.Status = DrawingBomCheckStatus.Warning;
                        weightField.Message = $"Drawing không đọc được 重量, Assembly='{expWeight}'.";
                    }
                    else if (AreAssemblyValuesEquivalent("重量", drawWeight, expWeight))
                    {
                        weightField.Status = DrawingBomCheckStatus.OK;
                    }
                    else
                    {
                        weightField.Status = DrawingBomCheckStatus.NG;
                        weightField.Message = (!row.IsPrimaryRow && row.WeightIsLinked)
                            ? $"Drawing='{drawWeight}' (ô đang dùng $PRPSHEET theo Assembly gốc '{primaryRecord.Goban}') != Assembly '{targetRecord.Goban}'='{expWeight}'"
                            : $"Drawing='{drawWeight}' != Assembly='{expWeight}'";
                    }

                    itemResult.Fields.Add(weightField);
                    coverageOut?.SourceFieldNames.Add(weightField.FieldName);
                    added++;
                }
            }

            // 3) 数量 (Always compared against the EXACT BOM row for THIS UNIT assembly!)
            string qtyLogical = "数量" + suffix;
            if (row.QuantityCell != null && (checkedLogicalNames == null || checkedLogicalNames.Add(qtyLogical)))
            {
                string drawQty = CleanTableCellText(row.QuantityDisplayed);
                string expBomQty = (targetRecord?.BomQuantity ?? "").Trim();

                LogDebug(
                    $"[ASM TABLE FIELD] field=\"{qtyLogical}\" " +
                    $"table={table.Index} headerRow={headerRow} row={row.RowIndex} col={row.QuantityCell.Column} " +
                    $"drawing=\"{drawQty}\" expected=\"{expBomQty}\" " +
                    $"expectedSource=\"BOM_QUANTITY\" " +
                    $"source=\"{row.QuantityCell.ValueSource}\" " +
                    $"apiDisplayed=\"{row.QuantityCell.ApiDisplayedText}\" " +
                    $"apiDisplayedHidden=\"{row.QuantityCell.ApiDisplayedTextWithHidden}\" " +
                    $"raw=\"{row.QuantityCell.RawText}\" " +
                    $"X={row.QuantityCell.X:F6} Y={row.QuantityCell.Y:F6}");

                SaveDrawingTableValueLocation(drawingData, qtyLogical, table, row.QuantityCell);

                DrawingBomFieldResult quantityField =
                    CompareQuantityField(drawQty, expBomQty, "BOM_QUANTITY");

                quantityField.FieldName = "ASM:" + qtyLogical;
                if (quantityField.Status == DrawingBomCheckStatus.NG &&
                    !row.IsPrimaryRow &&
                    row.QuantityIsLinked)
                {
                    quantityField.Message =
                        $"Số lượng không khớp: Drawing={drawQty} (ô đang dùng $PRPSHEET theo Assembly gốc '{primaryRecord.Goban}') != BOM({targetRecord?.Goban ?? rowTag})={expBomQty}";
                }

                itemResult.Fields.Add(quantityField);
                coverageOut?.SourceFieldNames.Add(quantityField.FieldName);

                LogDebug(
                    $"[ASM QTY BOM] field=\"{quantityField.FieldName}\" drawing=\"{drawQty}\" bom=\"{expBomQty}\" status={quantityField.Status}");
                added++;
            }

            return added;
        }

        private static void RegisterUnitDrawingCoverage(
            Dictionary<string, List<UnitDrawingCoverageEntry>> coverageByGoban,
            UnitDrawingCoverageEntry entry,
            List<UnitDrawingCoverageEntry> registeredList)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.GobanNormalized))
                return;

            registeredList?.Add(entry);

            if (coverageByGoban == null)
                return;

            List<UnitDrawingCoverageEntry> list;
            if (!coverageByGoban.TryGetValue(entry.GobanNormalized, out list))
            {
                list = new List<UnitDrawingCoverageEntry>();
                coverageByGoban[entry.GobanNormalized] = list;
            }

            bool alreadyFromSameDrawing = list.Any(e =>
                e != null &&
                PathsEqualSafe(e.SourceDrawingPath, entry.SourceDrawingPath));

            if (!alreadyFromSameDrawing)
                list.Add(entry);
        }

        private static void SyncUnitCoverageFieldLocations(
            DrawingCheckItemResult itemResult,
            List<UnitDrawingCoverageEntry> registeredCoverages)
        {
            if (itemResult == null || registeredCoverages == null || registeredCoverages.Count == 0)
                return;

            foreach (UnitDrawingCoverageEntry cov in registeredCoverages)
            {
                if (cov == null) continue;
                cov.RowFields.Clear();
                foreach (string fieldName in cov.SourceFieldNames)
                {
                    DrawingBomFieldResult src = itemResult.Fields.FirstOrDefault(f =>
                        f != null && string.Equals(f.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));
                    if (src != null)
                        cov.RowFields.Add(CloneDrawingBomFieldResult(src));
                }
            }
        }

        private static DrawingBomFieldResult CloneDrawingBomFieldResult(DrawingBomFieldResult src)
        {
            if (src == null) return null;
            return new DrawingBomFieldResult
            {
                FieldName = src.FieldName,
                BomValue = src.BomValue,
                DrawingValue = src.DrawingValue,
                Source = src.Source,
                Status = src.Status,
                Message = src.Message,
                HasDrawingLocation = src.HasDrawingLocation,
                DrawingX = src.DrawingX,
                DrawingY = src.DrawingY,
                DrawingViewName = src.DrawingViewName
            };
        }

        private void ResolvePendingSharedUnitRows(
            DrawingBatchCheckResult result,
            List<PendingSharedUnitSlot> pendingSlots,
            string originalTitle,
            Dictionary<string, string> cdAsmAtStart,
            Dictionary<string, DrawingCheckItemResult> unitItemsByDrawingPath)
        {
            if (result == null || pendingSlots == null || pendingSlots.Count == 0)
                return;

            foreach (PendingSharedUnitSlot slot in pendingSlots)
            {
                if (slot == null || slot.ResultIndex < 0 || slot.ResultIndex >= result.Items.Count)
                    continue;

                DrawingCheckItemResult itemResult = result.Items[slot.ResultIndex];
                UnitAssemblyRecord unitRec = activeUnitAssemblyIndex?.FindByRowIndex(slot.BomRow != null ? slot.BomRow.Index : -1);
                if (unitRec == null && !string.IsNullOrWhiteSpace(slot.ResolvedPartPath))
                    unitRec = activeUnitAssemblyIndex?.FindByAssemblyPath(slot.ResolvedPartPath);

                string normGoban = unitRec != null ? unitRec.GobanNormalized : "";

                List<UnitDrawingCoverageEntry> coverages = null;
                if (!string.IsNullOrWhiteSpace(normGoban) && activeUnitDrawingCoverage != null)
                    activeUnitDrawingCoverage.TryGetValue(normGoban, out coverages);

                // If not yet covered in Pass 1 (e.g., user ticked ONLY K3 without ticking K1, or H5 missing on H4):
                // Look strictly at live Assembly siblings sharing the same ComponentSignature.
                List<UnitAssemblyRecord> siblingsWithDrawing = new List<UnitAssemblyRecord>();
                if ((coverages == null || coverages.Count == 0) && unitRec != null && activeUnitAssemblyIndex != null)
                {
                    foreach (UnitAssemblyRecord sib in activeUnitAssemblyIndex.FindSharedComponentSiblings(unitRec))
                    {
                        if (sib == null || string.IsNullOrWhiteSpace(sib.DrawingPath) || !File.Exists(sib.DrawingPath))
                            continue;

                        siblingsWithDrawing.Add(sib);

                        string normSibDrw = SafeNormalizeFullPath(sib.DrawingPath);
                        if (activeScannedUnitDrawingPaths != null && !activeScannedUnitDrawingPaths.Contains(normSibDrw))
                        {
                            ScanSiblingUnitDrawingReadOnly(sib, originalTitle, cdAsmAtStart);
                            activeScannedUnitDrawingPaths.Add(normSibDrw);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(normGoban) && activeUnitDrawingCoverage != null)
                        activeUnitDrawingCoverage.TryGetValue(normGoban, out coverages);
                }

                if (coverages != null && coverages.Count > 0)
                {
                    UnitDrawingCoverageEntry primaryCov = coverages[0];
                    itemResult.DrawingPath = primaryCov.SourceDrawingPath;
                    itemResult.PartPath = !string.IsNullOrWhiteSpace(unitRec?.AssemblyPath)
                        ? unitRec.AssemblyPath
                        : slot.ResolvedPartPath;
                    itemResult.Goban = !string.IsNullOrWhiteSpace(unitRec?.Goban)
                        ? unitRec.Goban
                        : (primaryCov.Goban ?? "");
                    itemResult.IsSharedUnitConsumer = true;
                    itemResult.SharedDrawingBaseComponent = primaryCov.BaseAssemblyName ?? "";

                    DrawingBomFieldResult firstLocated = primaryCov.RowFields.FirstOrDefault(f => f != null && f.HasDrawingLocation);

                    var sharedField = new DrawingBomFieldResult
                    {
                        FieldName = "ASM:共通図",
                        BomValue = primaryCov.BaseAssemblyName + " (chung Component với " + (unitRec?.ComponentName ?? itemResult.Component) + ")",
                        DrawingValue = Path.GetFileName(primaryCov.SourceDrawingPath ?? ""),
                        Source = "SHARED_UNIT_DRAWING",
                        Status = primaryCov.SharedComponentMismatch
                            ? DrawingBomCheckStatus.NG
                            : (primaryCov.SharedComponentVerified ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.Warning),
                        Message = primaryCov.SharedComponentMismatch
                            ? "Bản vẽ dùng chung nhưng cây Component thực tế trong Assembly không khớp với bản vẽ gốc."
                            : "Dùng chung bản vẽ " + Path.GetFileName(primaryCov.SourceDrawingPath ?? "") +
                              " (chung Component thực tế trong Assembly).",
                        HasDrawingLocation = firstLocated != null && firstLocated.HasDrawingLocation,
                        DrawingX = firstLocated != null ? firstLocated.DrawingX : 0.0,
                        DrawingY = firstLocated != null ? firstLocated.DrawingY : 0.0,
                        DrawingViewName = firstLocated != null ? firstLocated.DrawingViewName : ""
                    };
                    itemResult.Fields.Add(sharedField);

                    foreach (DrawingBomFieldResult cloned in primaryCov.RowFields)
                    {
                        if (cloned != null)
                            itemResult.Fields.Add(CloneDrawingBomFieldResult(cloned));
                    }

                    if (coverages.Count > 1)
                    {
                        string dupFiles = string.Join(", ", coverages.Select(c => Path.GetFileName(c.SourceDrawingPath ?? "")));
                        itemResult.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = "ASM:共通図・重複",
                            BomValue = unitRec?.Goban ?? normGoban,
                            DrawingValue = dupFiles,
                            Source = "SHARED_UNIT_DRAWING_AUDIT",
                            Status = DrawingBomCheckStatus.NG,
                            Message = "合番 '" + (unitRec?.Goban ?? normGoban) + "' xuất hiện trên nhiều bản vẽ dùng chung: " + dupFiles
                        });
                    }

                    FinalizeItemResult(itemResult, "Assembly");
                    result.ProcessedCount++;

                    LogDebug(
                        $"[SHARED UNIT RESOLVED] component={itemResult.Component} goban=\"{unitRec?.Goban}\" " +
                        $"sharedDrawing=\"{Path.GetFileName(itemResult.DrawingPath ?? "")}\" status={itemResult.Status}");
                    continue;
                }

                // Not covered by any drawing's table. Check if a live Assembly sibling shares the same Component!
                if (siblingsWithDrawing.Count == 0 && unitRec != null && activeUnitAssemblyIndex != null)
                {
                    foreach (UnitAssemblyRecord sib in activeUnitAssemblyIndex.FindSharedComponentSiblings(unitRec))
                    {
                        if (sib != null && !string.IsNullOrWhiteSpace(sib.DrawingPath) && File.Exists(sib.DrawingPath))
                            siblingsWithDrawing.Add(sib);
                    }
                }

                if (siblingsWithDrawing.Count > 0)
                {
                    UnitAssemblyRecord sib = siblingsWithDrawing[0];
                    itemResult.DrawingPath = sib.DrawingPath;
                    itemResult.PartPath = !string.IsNullOrWhiteSpace(unitRec?.AssemblyPath)
                        ? unitRec.AssemblyPath
                        : slot.ResolvedPartPath;
                    itemResult.Goban = unitRec?.Goban ?? "";
                    itemResult.IsSharedUnitConsumer = true;
                    itemResult.SharedDrawingBaseComponent = sib.ComponentName ?? "";

                    string sibDrwName = Path.GetFileName(sib.DrawingPath ?? "");
                    string normSibDrw = SafeNormalizeFullPath(sib.DrawingPath);
                    TableDiagnosticInfo offTable = null;
                    if (activeOutsideSheetSummaryTables != null && !string.IsNullOrWhiteSpace(normSibDrw))
                        activeOutsideSheetSummaryTables.TryGetValue(normSibDrw, out offTable);

                    bool missingSummaryTableOnSib =
                        activeMissingSummaryTableDrawings != null &&
                        !string.IsNullOrWhiteSpace(normSibDrw) &&
                        activeMissingSummaryTableDrawings.Contains(normSibDrw);

                    if (missingSummaryTableOnSib)
                    {
                        itemResult.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = "ASM:共通図",
                            BomValue = unitRec.Goban + " (chung Component với " + sib.ComponentName + ")",
                            DrawingValue = "(Bản vẽ " + sibDrwName + " chưa có bảng 合番)",
                            Source = "SHARED_UNIT_DRAWING_AUDIT",
                            Status = DrawingBomCheckStatus.NG,
                            Message =
                                $"Bản vẽ dùng chung {sibDrwName} hiện chưa có bảng 合番 / 重量 / 数量 nào trên bản vẽ (cần tạo bảng và thêm cả '{sib.Goban}' và '{unitRec.Goban}')."
                        });
                        FinalizeItemResult(itemResult, "Assembly");
                        result.ProcessedCount++;

                        LogDebug(
                            $"[SHARED UNIT MISSING SUMMARY TABLE] component={itemResult.Component} goban=\"{unitRec.Goban}\" " +
                            $"drawing=\"{sibDrwName}\" status=NG");
                        continue;
                    }

                    if (offTable != null)
                    {
                        List<UnitDrawingCoverageEntry> offCovList = null;
                        bool coveredInOutsideTable =
                            activeOutsideSheetCoverageByGoban != null &&
                            !string.IsNullOrWhiteSpace(unitRec.GobanNormalized) &&
                            activeOutsideSheetCoverageByGoban.TryGetValue(unitRec.GobanNormalized, out offCovList) &&
                            offCovList != null &&
                            offCovList.Any(c => c != null && PathsEqualSafe(c.SourceDrawingPath, sib.DrawingPath));

                        itemResult.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = "ASM:共通図",
                            BomValue = unitRec.Goban + " (chung Component với " + sib.ComponentName + ")",
                            DrawingValue = coveredInOutsideTable
                                ? "(Bảng ngoài khung trên " + sibDrwName + " đã có dòng '" + unitRec.Goban + "')"
                                : "(Bảng ngoài khung trên " + sibDrwName + " và thiếu dòng '" + unitRec.Goban + "')",
                            Source = "SHARED_UNIT_DRAWING_AUDIT",
                            Status = coveredInOutsideTable ? DrawingBomCheckStatus.Warning : DrawingBomCheckStatus.NG,
                            HasDrawingLocation = offTable.HasPosition,
                            DrawingX = offTable.X,
                            DrawingY = offTable.Y,
                            DrawingViewName = offTable.ViewName ?? "",
                            Message = coveredInOutsideTable
                                ? $"Bảng 合番 trên bản vẽ dùng chung {sibDrwName} đã có dòng '{unitRec.Goban}' nhưng cả bảng đang nằm ngoài khung khổ giấy. Hãy kéo bảng vào trong khung."
                                : $"Bảng 合番 trên bản vẽ dùng chung {sibDrwName} đang nằm ngoài khung khổ giấy VÀ chưa có dòng '{unitRec.Goban}'."
                        });
                        FinalizeItemResult(itemResult, "Assembly");
                        result.ProcessedCount++;

                        LogDebug(
                            $"[SHARED UNIT TABLE OUTSIDE SHEET] component={itemResult.Component} goban=\"{unitRec.Goban}\" " +
                            $"drawing=\"{sibDrwName}\" coveredInOutside={coveredInOutsideTable}");
                        continue;
                    }

                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:共通図",
                        BomValue = unitRec.Goban + " (chung Component với " + sib.ComponentName + ")",
                        DrawingValue = "(Chưa có dòng '" + unitRec.Goban + "' trên " + sibDrwName + ")",
                        Source = "SHARED_UNIT_DRAWING_AUDIT",
                        Status = DrawingBomCheckStatus.NG,
                        Message =
                            $"Assembly '{unitRec.ComponentName}' ({unitRec.Goban}) chung Component thực tế với '{sib.ComponentName}' ({sibDrwName}), nhưng bảng 合番 trên bản vẽ {sibDrwName} chưa có dòng '{unitRec.Goban}'."
                    });
                    FinalizeItemResult(itemResult, "Assembly");
                    result.ProcessedCount++;

                    LogDebug(
                        $"[SHARED UNIT MISSING ROW] component={itemResult.Component} goban=\"{unitRec.Goban}\" " +
                        $"expectedOn=\"{sibDrwName}\" status=NG");
                    continue;
                }

                // Truly missing UNIT drawing.
                itemResult.Status = DrawingBomCheckStatus.Warning;
                itemResult.Note = "Drawing not found";
                itemResult.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "Drawing",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Không tìm thấy file Drawing tương ứng."
                });
                result.ProcessedCount++;
            }
        }

        private void ScanSiblingUnitDrawingReadOnly(
            UnitAssemblyRecord siblingRecord,
            string originalTitle,
            Dictionary<string, string> cdAsmAtStart)
        {
            if (siblingRecord == null || string.IsNullOrWhiteSpace(siblingRecord.DrawingPath) || !File.Exists(siblingRecord.DrawingPath))
                return;

            ModelDoc2 drawingDoc = null;
            bool openedByCommand = false;
            try
            {
                drawingDoc = OpenDrawingDocumentSilent(siblingRecord.DrawingPath, out openedByCommand);
                if (drawingDoc == null)
                    return;

                LogDebug(
                    $"[SHARED UNIT SIBLING SCAN] sibling=\"{siblingRecord.ComponentName}\" " +
                    $"drawing=\"{Path.GetFileName(siblingRecord.DrawingPath)}\" openedByCommand={openedByCommand}");

                CheckOneDrawing(drawingDoc, siblingRecord.BomRow, siblingRecord.DrawingPath, siblingRecord.AssemblyPath);
            }
            catch (Exception ex)
            {
                LogDebug("[SHARED UNIT SIBLING SCAN ERROR] " + ex.Message);
            }
            finally
            {
                if (openedByCommand && drawingDoc != null)
                {
                    try
                    {
                        string closeTitle = drawingDoc.GetTitle();
                        string actualPath = drawingDoc.GetPathName();
                        if (PathsEqualSafe(actualPath, siblingRecord.DrawingPath))
                            swApp.QuitDoc(closeTitle);
                    }
                    catch
                    {
                        try { SafeCloseDocument(drawingDoc.GetTitle()); } catch { }
                    }
                }
                RestoreBatchActiveDocument(originalTitle);
            }
        }

        internal static void ApplyCrossDrawingUnitAudits(
            List<DrawingCheckItemResult> items,
            UnitAssemblyIndex unitIndex,
            Dictionary<string, List<UnitDrawingCoverageEntry>> coverageByGoban,
            HashSet<string> outsideSheetSummaryDrawingPaths = null,
            HashSet<string> missingSummaryTableDrawingPaths = null,
            Dictionary<string, List<UnitDrawingCoverageEntry>> outsideSheetCoverageByGoban = null)
        {
            if (items == null || items.Count == 0 || unitIndex == null)
                return;

            // 1) Duplicate coverage across multiple distinct Drawings (e.g., K3 in both K1.SLDDRW and K3.SLDDRW or K2.SLDDRW).
            if (coverageByGoban != null)
            {
                foreach (KeyValuePair<string, List<UnitDrawingCoverageEntry>> kv in coverageByGoban)
                {
                    List<UnitDrawingCoverageEntry> list = kv.Value;
                    if (list == null || list.Count <= 1)
                        continue;

                    string dupFiles = string.Join(", ", list.Select(c => Path.GetFileName(c.SourceDrawingPath ?? "")));
                    string displayGoban = list[0]?.Goban ?? kv.Key;

                    foreach (UnitDrawingCoverageEntry entry in list)
                    {
                        if (entry == null || string.IsNullOrWhiteSpace(entry.SourceDrawingPath))
                            continue;

                        foreach (DrawingCheckItemResult item in items)
                        {
                            if (item == null || !PathsEqualSafe(item.DrawingPath, entry.SourceDrawingPath))
                                continue;

                            string dupFieldName = "ASM:共通図・重複 [" + displayGoban + "]";
                            bool alreadyHas = item.Fields.Any(f =>
                                f != null &&
                                (string.Equals(f.FieldName, dupFieldName, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(f.FieldName, "ASM:共通図・重複", StringComparison.OrdinalIgnoreCase)));

                            if (!alreadyHas)
                            {
                                item.Fields.Add(new DrawingBomFieldResult
                                {
                                    FieldName = dupFieldName,
                                    BomValue = displayGoban,
                                    DrawingValue = dupFiles,
                                    Source = "SHARED_UNIT_DRAWING_AUDIT",
                                    Status = DrawingBomCheckStatus.NG,
                                    Message = "合番 '" + displayGoban + "' bị trùng trên nhiều bản vẽ: " + dupFiles
                                });
                                FinalizeItemResult(item, "Assembly");
                            }
                        }
                    }
                }
            }

            // 2) Missing shared-component sibling warning on base drawing (e.g., H4.SLDDRW missing row for H5
            //    when H5 shares H4's exact ComponentSignature in live Assembly and has no own .SLDDRW).
            foreach (DrawingCheckItemResult item in items)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.DrawingPath))
                    continue;

                bool isSharedConsumerItem = item.Fields.Any(f =>
                    f != null && string.Equals(f.FieldName, "ASM:共通図", StringComparison.OrdinalIgnoreCase));
                if (isSharedConsumerItem)
                    continue;

                UnitAssemblyRecord baseRec = unitIndex.FindByRowIndex(item.BomRowIndex)
                    ?? unitIndex.FindByAssemblyPath(item.PartPath);
                if (baseRec == null || !baseRec.HasComponentSignature)
                    continue;

                if (string.IsNullOrWhiteSpace(item.Goban) && !string.IsNullOrWhiteSpace(baseRec.Goban))
                    item.Goban = baseRec.Goban;

                List<UnitAssemblyRecord> siblings = unitIndex.FindSharedComponentSiblings(baseRec);
                if (siblings.Count == 0)
                    continue;

                bool changed = false;
                foreach (UnitAssemblyRecord sib in siblings)
                {
                    if (sib == null || string.IsNullOrWhiteSpace(sib.GobanNormalized))
                        continue;

                    if (string.IsNullOrWhiteSpace(sib.DrawingPath))
                    {
                        string normItemDrw = SafeNormalizeFullPath(item.DrawingPath);
                        if (missingSummaryTableDrawingPaths != null &&
                            missingSummaryTableDrawingPaths.Contains(normItemDrw))
                        {
                            continue;
                        }

                        bool isOutsideSummaryDrawing =
                            outsideSheetSummaryDrawingPaths != null &&
                            outsideSheetSummaryDrawingPaths.Contains(normItemDrw);

                        if (isOutsideSummaryDrawing)
                        {
                            if (outsideSheetCoverageByGoban == null)
                                continue;

                            List<UnitDrawingCoverageEntry> offCovList = null;
                            bool coveredOnOutsideTable =
                                outsideSheetCoverageByGoban.TryGetValue(sib.GobanNormalized, out offCovList) &&
                                offCovList != null &&
                                offCovList.Any(c => c != null && PathsEqualSafe(c.SourceDrawingPath, item.DrawingPath));

                            if (coveredOnOutsideTable)
                                continue;

                            string outsideLeakFieldName = "ASM:共通図・漏れ [" + sib.Goban + "]";
                            if (item.Fields.Any(f => f != null && string.Equals(f.FieldName, outsideLeakFieldName, StringComparison.OrdinalIgnoreCase)))
                                continue;

                            item.Fields.Add(new DrawingBomFieldResult
                            {
                                FieldName = outsideLeakFieldName,
                                BomValue = sib.Goban + " (" + sib.ComponentName + ")",
                                DrawingValue = "(Ngoài khung & thiếu dòng trong bảng)",
                                Source = "SHARED_UNIT_DRAWING_AUDIT",
                                Status = DrawingBomCheckStatus.NG,
                                Message =
                                    $"Assembly '{sib.ComponentName}' ({sib.Goban}) chung Component thực tế với '{baseRec.ComponentName}' ({baseRec.Goban}), nhưng bảng 合番 đang nằm ngoài khung của bản vẽ này VÀ cũng chưa có dòng '{sib.Goban}'."
                            });
                            changed = true;
                            continue;
                        }

                        List<UnitDrawingCoverageEntry> sibCoverages = null;
                        bool coveredSomewhere =
                            coverageByGoban != null &&
                            coverageByGoban.TryGetValue(sib.GobanNormalized, out sibCoverages) &&
                            sibCoverages != null &&
                            sibCoverages.Count > 0;

                        if (coveredSomewhere)
                            continue;

                        string warnFieldName = "ASM:共通図・漏れ [" + sib.Goban + "]";
                        if (item.Fields.Any(f => f != null && string.Equals(f.FieldName, warnFieldName, StringComparison.OrdinalIgnoreCase)))
                            continue;

                        item.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = warnFieldName,
                            BomValue = sib.Goban + " (" + sib.ComponentName + ")",
                            DrawingValue = "(Chưa có trong bảng)",
                            Source = "SHARED_UNIT_DRAWING_AUDIT",
                            Status = DrawingBomCheckStatus.Warning,
                            Message =
                                $"Assembly '{sib.ComponentName}' ({sib.Goban}) chung Component thực tế với '{baseRec.ComponentName}' ({baseRec.Goban}) và chưa có bản vẽ riêng, nhưng bảng trên Drawing này chưa có dòng '{sib.Goban}'."
                        });
                        changed = true;
                    }
                    else if (!PathsEqualSafe(sib.DrawingPath, item.DrawingPath) &&
                             !string.IsNullOrWhiteSpace(baseRec.GobanNormalized) &&
                             !string.Equals(sib.GobanNormalized, baseRec.GobanNormalized, StringComparison.OrdinalIgnoreCase))
                    {
                        string dupField = "ASM:共通図・重複 [" + sib.Goban + "]";
                        bool hasDuplicate = item.Fields.Any(f =>
                            f != null &&
                            (string.Equals(f.FieldName, dupField, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(f.FieldName, "ASM:共通図・重複", StringComparison.OrdinalIgnoreCase)));
                        if (hasDuplicate)
                            continue;

                        List<UnitDrawingCoverageEntry> sibCoverages = null;
                        bool coveredOnSameDrawing =
                            coverageByGoban != null &&
                            coverageByGoban.TryGetValue(sib.GobanNormalized, out sibCoverages) &&
                            sibCoverages != null &&
                            sibCoverages.Any(c => c != null && PathsEqualSafe(c.SourceDrawingPath, item.DrawingPath));
                        if (coveredOnSameDrawing)
                            continue;

                        string mergeFieldName = "ASM:共通図・統合候補 [" + sib.Goban + "]";
                        if (item.Fields.Any(f => f != null && string.Equals(f.FieldName, mergeFieldName, StringComparison.OrdinalIgnoreCase)))
                            continue;

                        item.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = mergeFieldName,
                            BomValue = sib.Goban + " (" + sib.ComponentName + ")",
                            DrawingValue = Path.GetFileName(sib.DrawingPath) + " (tách bản vẽ riêng)",
                            Source = "SHARED_UNIT_DRAWING_AUDIT",
                            Status = DrawingBomCheckStatus.Warning,
                            Message =
                                $"Assembly '{baseRec.ComponentName}' ({baseRec.Goban}) và '{sib.ComponentName}' ({sib.Goban}) khác 合番 nhưng trùng tên & số lượng chi tiết con, hiện đang tách 2 bản vẽ riêng ({Path.GetFileName(item.DrawingPath)} và {Path.GetFileName(sib.DrawingPath)}). Kiểm tra xem có thể gộp chung bản vẽ (共通図) hay không."
                        });
                        changed = true;
                    }
                }

                if (changed)
                    FinalizeItemResult(item, "Assembly");
            }
        }

        internal static List<SharedUnitMergeGroup> BuildSharedUnitMergeGroups(
            List<DrawingCheckItemResult> items,
            UnitAssemblyIndex unitIndex,
            Dictionary<string, List<UnitDrawingCoverageEntry>> coverageByGoban,
            HashSet<string> outsideSheetSummaryDrawingPaths = null,
            HashSet<string> missingSummaryTableDrawingPaths = null)
        {
            var groups = new List<SharedUnitMergeGroup>();
            if (items == null || unitIndex == null || unitIndex.Records == null || unitIndex.Records.Count < 2)
                return groups;

            var itemByRecord = new Dictionary<UnitAssemblyRecord, DrawingCheckItemResult>();
            var matchedRecords = new List<UnitAssemblyRecord>();
            foreach (DrawingCheckItemResult item in items)
            {
                if (item == null) continue;
                UnitAssemblyRecord rec = unitIndex.FindByRowIndex(item.BomRowIndex)
                    ?? unitIndex.FindByAssemblyPath(item.PartPath);
                if (rec == null || !rec.HasComponentSignature || string.IsNullOrWhiteSpace(rec.ComponentSignature))
                    continue;
                if (!itemByRecord.ContainsKey(rec))
                {
                    itemByRecord[rec] = item;
                    matchedRecords.Add(rec);
                }
            }

            if (matchedRecords.Count < 2)
                return groups;

            var bySig = new Dictionary<string, List<UnitAssemblyRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (UnitAssemblyRecord rec in matchedRecords)
            {
                List<UnitAssemblyRecord> list;
                if (!bySig.TryGetValue(rec.ComponentSignature, out list))
                {
                    list = new List<UnitAssemblyRecord>();
                    bySig[rec.ComponentSignature] = list;
                }
                list.Add(rec);
            }

            int groupSeq = 1;
            foreach (KeyValuePair<string, List<UnitAssemblyRecord>> kv in bySig)
            {
                List<UnitAssemblyRecord> rawMembers = kv.Value;
                if (rawMembers == null || rawMembers.Count < 2)
                    continue;

                var ordered = rawMembers
                    .OrderBy(r =>
                    {
                        int n;
                        return int.TryParse((r.BomItemNumber ?? "").Trim(), out n) ? n : int.MaxValue;
                    })
                    .ThenBy(r => r.BomRowIndex)
                    .ThenBy(r => r.ComponentName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var distinctGobans = ordered
                    .Select(r => NormalizeGobanToken(r.Goban))
                    .Where(g => !string.IsNullOrWhiteSpace(g))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctGobans.Count < 2)
                    continue;

                var distinctDrawings = ordered
                    .Where(r => !string.IsNullOrWhiteSpace(r.DrawingPath))
                    .Select(r => SafeNormalizeFullPath(r.DrawingPath))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctDrawings.Count == 0)
                    continue;

                bool isSeparateDrawings = distinctDrawings.Count >= 2;
                bool needsTableSync = false;
                if (!isSeparateDrawings)
                {
                    string singleDrw = distinctDrawings[0];
                    if ((outsideSheetSummaryDrawingPaths != null &&
                         outsideSheetSummaryDrawingPaths.Contains(singleDrw)) ||
                        (missingSummaryTableDrawingPaths != null &&
                         missingSummaryTableDrawingPaths.Contains(singleDrw)))
                    {
                        continue;
                    }

                    foreach (UnitAssemblyRecord rec in ordered)
                    {
                        List<UnitDrawingCoverageEntry> covList = null;
                        bool coveredOnSingleDrw =
                            coverageByGoban != null &&
                            !string.IsNullOrWhiteSpace(rec.GobanNormalized) &&
                            coverageByGoban.TryGetValue(rec.GobanNormalized, out covList) &&
                            covList != null &&
                            covList.Any(c => c != null && PathsEqualSafe(c.SourceDrawingPath, singleDrw));

                        if (!coveredOnSingleDrw)
                        {
                            needsTableSync = true;
                            break;
                        }

                        DrawingCheckItemResult item;
                        if (itemByRecord.TryGetValue(rec, out item) && item != null)
                        {
                            string tag = !string.IsNullOrWhiteSpace(rec.Goban) ? rec.Goban.Trim() : rec.GobanNormalized;
                            bool hasActionableIssue = item.Fields.Any(f =>
                                f != null &&
                                (f.Status == DrawingBomCheckStatus.NG || f.Status == DrawingBomCheckStatus.Warning) &&
                                !string.IsNullOrWhiteSpace(f.FieldName) &&
                                (f.FieldName.StartsWith("ASM:共通図・漏れ", StringComparison.OrdinalIgnoreCase) ||
                                 f.FieldName.StartsWith("ASM:共通図・重複", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(f.FieldName, "ASM:共通図", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(f.FieldName, "ASM:数量", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(f.FieldName, "ASM:数量 [" + tag + "]", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(f.FieldName, "ASM:合番", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(f.FieldName, "ASM:合番 [" + tag + "]", StringComparison.OrdinalIgnoreCase)));
                            if (hasActionableIssue)
                            {
                                needsTableSync = true;
                                break;
                            }
                        }
                    }
                }

                if (!isSeparateDrawings && !needsTableSync)
                    continue;

                UnitAssemblyRecord firstWithDrw = ordered.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.DrawingPath));
                var group = new SharedUnitMergeGroup
                {
                    GroupId = "G" + (groupSeq++).ToString(CultureInfo.InvariantCulture),
                    ComponentSignature = kv.Key,
                    Kind = isSeparateDrawings
                        ? SharedUnitMergeGroupKind.SeparateDrawings
                        : SharedUnitMergeGroupKind.MissingOrOutdatedTableRows,
                    DefaultBaseDrawingPath = firstWithDrw != null ? firstWithDrw.DrawingPath : "",
                    ReasonSummary = isSeparateDrawings
                        ? ("Đang tách " + distinctDrawings.Count.ToString(CultureInfo.InvariantCulture) + " bản vẽ riêng dù cùng chi tiết con 3D & số lượng.")
                        : "Đã có 1 bản vẽ nhưng bảng 合番 / 重量 / 数量 chưa đủ dòng hoặc lệch số lượng."
                };

                foreach (UnitAssemblyRecord rec in ordered)
                    group.Members.Add(ToMergeMember(rec));

                UnitAssemblyRecord partSource = ordered.FirstOrDefault(r => r.ChildPartCounts != null && r.ChildPartCounts.Count > 0);
                if (partSource != null)
                {
                    foreach (SharedUnitPartCount pc in partSource.ChildPartCounts)
                    {
                        group.SharedParts.Add(new SharedUnitPartCount
                        {
                            FileName = pc.FileName,
                            Configuration = pc.Configuration,
                            Count = pc.Count
                        });
                    }
                }

                groups.Add(group);
            }

            return groups;
        }

        private static SharedUnitMergeMember ToMergeMember(UnitAssemblyRecord rec)
        {
            return new SharedUnitMergeMember
            {
                BomRowIndex = rec.BomRowIndex,
                BomItemNumber = rec.BomItemNumber ?? "",
                ComponentName = rec.ComponentName ?? "",
                AssemblyPath = rec.AssemblyPath ?? "",
                DrawingPath = rec.DrawingPath ?? "",
                Goban = rec.Goban ?? "",
                Weight = rec.Weight ?? "",
                BomQuantity = rec.BomQuantity ?? "",
                PropertyQuantity = rec.PropertyQuantity ?? "",
                ComponentSignature = rec.ComponentSignature ?? ""
            };
        }

        private static List<SharedUnitMergeMember> BuildBomUnitCatalog(UnitAssemblyIndex unitIndex)
        {
            var catalog = new List<SharedUnitMergeMember>();
            if (unitIndex == null || unitIndex.Records == null || unitIndex.Records.Count == 0)
                return catalog;

            foreach (UnitAssemblyRecord rec in unitIndex.Records
                .Where(r => r != null)
                .OrderBy(r =>
                {
                    int n;
                    return int.TryParse((r.BomItemNumber ?? "").Trim(), out n) ? n : int.MaxValue;
                })
                .ThenBy(r => r.BomRowIndex)
                .ThenBy(r => r.ComponentName, StringComparer.OrdinalIgnoreCase))
            {
                catalog.Add(ToMergeMember(rec));
            }
            return catalog;
        }

        private static void ResolveAssemblyTableCells(
            List<TableDiagnosticInfo> tables,
            ModelDoc2 drawingModel,
            ModelDoc2 assemblyModel = null,
            string configurationName = "")
        {
            ResolveAssemblyTableCellsCore(
                tables,
                (rawText, propName) =>
                {
                    string resolved =
                        ResolveLinkedTableProperty(
                            drawingModel,
                            rawText,
                            propName);

                    if (string.IsNullOrWhiteSpace(resolved) &&
                        assemblyModel != null &&
                        !string.IsNullOrWhiteSpace(propName))
                    {
                        resolved =
                            GetModelCustomProperty(
                                assemblyModel,
                                configurationName ?? "",
                                propName);
                    }

                    return resolved;
                });
        }

        private static void ResolveAssemblyTableCellsCore(
            List<TableDiagnosticInfo> tables,
            Func<string, string, string> linkedPropertyResolver)
        {
            if (tables == null)
                return;

            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.Cells == null)
                    continue;

                foreach (TableCellDiagnosticInfo cell in table.Cells)
                {
                    if (cell == null)
                        continue;

                    string apiDisplayedText = cell.ApiDisplayedText ?? "";
                    string apiDisplayedTextWithHidden = cell.ApiDisplayedTextWithHidden ?? "";
                    string rawText = cell.RawText ?? "";
                    string displayText = apiDisplayedText;
                    string valueSource = "DISPLAYED_TEXT2";

                    Match linkedPropertyMatch = Regex.Match(
                        rawText,
                        @"\$PRP(?:SHEET|MODEL)?\s*:\s*""([^""]+)""",
                        RegexOptions.IgnoreCase);

                    if (linkedPropertyMatch.Success)
                    {
                        string propName =
                            (linkedPropertyMatch.Groups[1].Value ?? "").Trim();

                        string resolved =
                            linkedPropertyResolver != null
                                ? (linkedPropertyResolver(rawText, propName) ?? "")
                                : "";

                        if (!string.IsNullOrWhiteSpace(resolved))
                        {
                            displayText = resolved;
                            valueSource = "LINK_RESOLVED";
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(rawText) &&
                             !rawText.TrimStart().StartsWith("$", StringComparison.OrdinalIgnoreCase))
                    {
                        // Static/general-table text: the raw cell text is the source of truth.
                        displayText = rawText;
                        valueSource = "RAW_TEXT";
                    }

                    if (string.IsNullOrWhiteSpace(displayText) &&
                        !string.IsNullOrWhiteSpace(apiDisplayedTextWithHidden))
                    {
                        displayText = apiDisplayedTextWithHidden;
                        valueSource = "DISPLAYED_TEXT2_INCLUDE_HIDDEN";
                    }

                    cell.DisplayedText = displayText;
                    cell.ValueSource = valueSource;
                }
            }
        }


        private static TableDiagnosticInfo FindAssemblySummaryTable(
            List<TableDiagnosticInfo> tables)
        {
            if (tables == null)
                return null;

            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null || table.RowCount < 1)
                    continue;

                if (FindAssemblySummaryHeaderRow(table) >= 0)
                    return table;
            }

            return null;
        }

        private static int FindAssemblySummaryHeaderRow(
            TableDiagnosticInfo table)
        {
            if (table == null)
                return -1;

            for (int r = 0; r < table.RowCount; r++)
            {
                int gobanCol = FindHeaderColumnInRow(table, r, "合番");
                int qtyCol = FindHeaderColumnInRow(table, r, "数量");
                int weightCol = FindHeaderColumnInRow(table, r, "重量");

                if (gobanCol >= 0 && qtyCol >= 0 && weightCol >= 0)
                    return r;
            }

            return -1;
        }

        private static int FindAssemblySummaryDataRow(
            TableDiagnosticInfo table,
            int headerRow,
            string expectedGoban)
        {
            if (table == null || headerRow < 0)
                return -1;

            int gobanCol = FindTableHeaderColumn(table, "合番", headerRow);
            int qtyCol = FindTableHeaderColumn(table, "数量", headerRow);

            if (gobanCol < 0 && qtyCol < 0)
                return -1;

            string normalizedExpected = NormalizeGobanToken(expectedGoban);
            int firstDataRow = -1;

            for (int r = headerRow + 1; r < table.RowCount; r++)
            {
                string goban =
                    gobanCol >= 0
                        ? CleanTableCellText(GetTableCellText(table, r, gobanCol))
                        : "";

                string qty =
                    qtyCol >= 0
                        ? CleanTableCellText(GetTableCellText(table, r, qtyCol))
                        : "";

                if (string.IsNullOrWhiteSpace(goban) &&
                    string.IsNullOrWhiteSpace(qty))
                {
                    if (firstDataRow >= 0)
                        break;

                    continue;
                }

                if (firstDataRow < 0)
                    firstDataRow = r;

                if (!string.IsNullOrWhiteSpace(normalizedExpected) &&
                    string.Equals(
                        NormalizeGobanToken(goban),
                        normalizedExpected,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return r;
                }
            }

            return firstDataRow;
        }

        private static int FindTableHeaderColumn(
            TableDiagnosticInfo table,
            string logicalName,
            int headerRow)
        {
            return FindHeaderColumnInRow(
                table,
                headerRow,
                logicalName);
        }

        private static int FindHeaderColumnInRow(
            TableDiagnosticInfo table,
            int row,
            string logicalName)
        {
            if (table == null ||
                row < 0 ||
                row >= table.RowCount ||
                string.IsNullOrWhiteSpace(logicalName))
            {
                return -1;
            }

            for (int c = 0; c < table.ColumnCount; c++)
            {
                string header =
                    CleanTableCellText(
                        GetTableCellText(
                            table,
                            row,
                            c));

                if (HeaderMatchesLogicalName(header, logicalName))
                    return c;
            }

            return -1;
        }

        private static bool HeaderMatchesLogicalName(
            string header,
            string logicalName)
        {
            string h = NormalizeText(header ?? "")
                .Replace(" ", "")
                .Replace("　", "")
                .Trim();

            string target = NormalizeText(logicalName ?? "")
                .Replace(" ", "")
                .Replace("　", "")
                .Trim();

            if (string.IsNullOrWhiteSpace(h) ||
                string.IsNullOrWhiteSpace(target))
            {
                return false;
            }

            if (string.Equals(
                    h,
                    target,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Một số template ghi "重量/ユニット" hoặc thêm đơn vị vào header.
            if ((target == "重量" || target == "数量" || target == "合番") &&
                h.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }




        private static TableCellDiagnosticInfo FindTableCell(
            TableDiagnosticInfo table,
            int row,
            int column)
        {
            if (table == null)
                return null;

            foreach (TableCellDiagnosticInfo cell in table.Cells)
            {
                if (cell != null &&
                    cell.Row == row &&
                    cell.Column == column)
                {
                    return cell;
                }
            }

            return null;
        }

        private static string GetTableCellText(
            TableDiagnosticInfo table,
            int row,
            int column)
        {
            TableCellDiagnosticInfo cell =
                FindTableCell(
                    table,
                    row,
                    column);

            return cell != null
                ? (cell.DisplayedText ?? "")
                : "";
        }

        private static string CleanTableCellText(
            string text)
        {
            string value =
                text ?? "";

            value =
                Regex.Replace(
                    value,
                    @"<[^>]+>",
                    "");

            return
                NormalizeText(value)
                .Trim();
        }

        private static void SaveDrawingTableValueLocation(
            DrawingDisplayedData data,
            string fieldName,
            TableDiagnosticInfo table,
            TableCellDiagnosticInfo cell)
        {
            if (data == null ||
                table == null ||
                cell == null ||
                string.IsNullOrWhiteSpace(fieldName))
            {
                return;
            }

            data.ValueLocations[fieldName] =
                new DrawingValueLocation
                {
                    X = cell.X,
                    Y = cell.Y,
                    ViewName =
                        !string.IsNullOrWhiteSpace(table.ViewName)
                            ? table.ViewName
                            : (table.SheetName ?? ""),
                    SheetName = table.SheetName ?? "",
                    Text = cell.DisplayedText ?? ""
                };
        }

        private static bool IsSolidWorksFileNameProperty(
            string propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
                return false;

            string n =
                NormalizeText(propertyName)
                .Replace(" ", "");

            return
                n.IndexOf(
                    "SW-ﾌｧｲﾙ名",
                    StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf(
                    "SW-ファイル名",
                    StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf(
                    "SW-FileName",
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractDisplayedAssemblyFileName(
            string displayedText)
        {
            string text =
                (displayedText ?? "").Trim();

            if (string.IsNullOrWhiteSpace(text))
                return "";

            int colonIndex = text.IndexOf(':');

            if (colonIndex >= 0 &&
                colonIndex + 1 < text.Length)
            {
                text =
                    text.Substring(
                        colonIndex + 1)
                    .Trim();
            }

            return
                Path.GetFileNameWithoutExtension(text);
        }

        private static string GetLocatedDrawingValue(
            DrawingDisplayedData drawingData,
            string logicalName,
            string fallbackValue)
        {
            if (drawingData == null ||
                string.IsNullOrWhiteSpace(logicalName))
            {
                return "";
            }

            DrawingValueLocation location;

            // For Assembly verification, a Drawing value is trusted only if
            // we actually found the corresponding Note on the Drawing.
            if (!drawingData.ValueLocations.TryGetValue(
                    logicalName,
                    out location) ||
                location == null)
            {
                return "";
            }

            string text =
                (location.Text ?? "").Trim();

            if (!string.IsNullOrWhiteSpace(text))
                return text;

            return
                (fallbackValue ?? "").Trim();
        }

        private static int AddAssemblyPropertyComparison(
            DrawingCheckItemResult itemResult,
            string logicalName,
            string drawingValue,
            string assemblyValue,
            string source = "ASSEMBLY_LINKED_PROPERTY")
        {
            if (itemResult == null || string.IsNullOrWhiteSpace(logicalName))
                return 0;

            // Chỉ kiểm tra những property thực sự tồn tại trong Assembly.
            // Tránh tạo Warning giả cho các property tùy chọn không được công ty sử dụng.
            if (string.IsNullOrWhiteSpace(assemblyValue))
                return 0;

            string draw = (drawingValue ?? "").Trim();
            string asm = (assemblyValue ?? "").Trim();

            DrawingBomFieldResult field = new DrawingBomFieldResult
            {
                FieldName = "ASM:" + logicalName,
                DrawingValue = string.IsNullOrWhiteSpace(draw) ? "(Trống)" : draw,
                BomValue = asm,
                Source = source
            };

            if (string.IsNullOrWhiteSpace(draw))
            {
                field.Status = DrawingBomCheckStatus.Warning;
                field.Message = $"Drawing không đọc được {logicalName}, Assembly='{asm}'.";
            }
            else if (AreAssemblyValuesEquivalent(logicalName, draw, asm))
            {
                field.Status = DrawingBomCheckStatus.OK;
            }
            else
            {
                field.Status = DrawingBomCheckStatus.NG;
                field.Message = $"Drawing='{draw}' != Assembly='{asm}'";
            }

            itemResult.Fields.Add(field);
            return 1;
        }

        private static string StripAssemblyFieldRowSuffix(string logicalName)
        {
            string s = (logicalName ?? "").Trim();
            int bracketIdx = s.IndexOf(" [", StringComparison.Ordinal);
            if (bracketIdx > 0 && s.EndsWith("]", StringComparison.Ordinal))
                return s.Substring(0, bracketIdx).Trim();
            return s;
        }

        private static bool AreAssemblyValuesEquivalent(
            string logicalName,
            string drawingValue,
            string assemblyValue)
        {
            string baseLogicalName = StripAssemblyFieldRowSuffix(logicalName);

            if (string.Equals(baseLogicalName, "板厚", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(baseLogicalName, "重量", StringComparison.OrdinalIgnoreCase))
            {
                string d = Regex.Replace(drawingValue ?? "", @"[tTmM\s]", "").Trim();
                string a = Regex.Replace(assemblyValue ?? "", @"[tTmM\s]", "").Trim();

                double dv;
                double av;
                if (double.TryParse(d.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out dv) &&
                    double.TryParse(a.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out av))
                {
                    return Math.Abs(dv - av) <= NumericTolerance;
                }
            }

            if (string.Equals(baseLogicalName, "重量", StringComparison.OrdinalIgnoreCase) &&
                AreDisplayedMassValuesEquivalent(drawingValue, assemblyValue))
            {
                return true;
            }

            string normDrawing = NormalizeText(drawingValue).TrimEnd('-').Trim();
            string normAssembly = NormalizeText(assemblyValue).TrimEnd('-').Trim();

            return string.Equals(
                normDrawing,
                normAssembly,
                StringComparison.OrdinalIgnoreCase);
        }

        private static void ApplyAssemblyMassLinkAudit(
            DrawingCheckItemResult itemResult,
            ModelDoc2 assemblyModel,
            string configurationName,
            string targetFieldName = "ASM:重量")
        {
            if (itemResult == null || assemblyModel == null)
                return;

            ModelPropertyLinkAudit audit = ReadModelPropertyLinkAudit(
                assemblyModel,
                configurationName,
                "重量");

            ApplyAssemblyMassLinkAuditFromAudit(itemResult, audit, targetFieldName);
        }

        private static void ApplyAssemblyMassLinkAuditFromAudit(
            DrawingCheckItemResult itemResult,
            ModelPropertyLinkAudit audit,
            string targetFieldName = "ASM:重量")
        {
            if (itemResult == null || audit == null || !audit.Exists || audit.IsLinked)
                return;

            string fieldName = string.IsNullOrWhiteSpace(targetFieldName) ? "ASM:重量" : targetFieldName;
            DrawingBomFieldResult massField = null;
            foreach (DrawingBomFieldResult field in itemResult.Fields)
            {
                if (field != null &&
                    string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    massField = field;
                    break;
                }
            }

            if (massField == null)
            {
                massField = new DrawingBomFieldResult
                {
                    FieldName = fieldName,
                    DrawingValue = "(Không đọc được từ Drawing)",
                    BomValue = string.IsNullOrWhiteSpace(audit.ResolvedValue)
                        ? audit.RawExpression
                        : audit.ResolvedValue,
                    Status = DrawingBomCheckStatus.OK
                };
                itemResult.Fields.Add(massField);
            }

            ApplyRequiredPropertyLinkAudit(massField, audit);
        }

        private static void AttachAssemblyDrawingLocations(
            DrawingCheckItemResult itemResult,
            DrawingDisplayedData drawingData)
        {
            if (itemResult == null || drawingData == null)
                return;

            foreach (DrawingBomFieldResult field in itemResult.Fields)
            {
                if (field == null ||
                    string.IsNullOrWhiteSpace(field.FieldName) ||
                    !field.FieldName.StartsWith("ASM:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string logicalName = field.FieldName.Substring(4);
                DrawingValueLocation location;

                if (drawingData.ValueLocations.TryGetValue(logicalName, out location))
                {
                    field.HasDrawingLocation = true;
                    field.DrawingX = location.X;
                    field.DrawingY = location.Y;
                    field.DrawingViewName = location.ViewName;
                }
            }
        }

        private static void AttachPartDrawingLocations(
            DrawingCheckItemResult itemResult,
            DrawingDisplayedData drawingData)
        {
            if (itemResult == null || drawingData == null)
                return;

            foreach (DrawingBomFieldResult field in itemResult.Fields)
            {
                if (field == null || string.IsNullOrWhiteSpace(field.FieldName))
                    continue;

                if (field.FieldName.StartsWith("ASM:", StringComparison.OrdinalIgnoreCase))
                    continue;

                DrawingValueLocation location;
                if (drawingData.ValueLocations.TryGetValue(field.FieldName, out location))
                {
                    field.HasDrawingLocation = true;
                    field.DrawingX = location.X;
                    field.DrawingY = location.Y;
                    field.DrawingViewName = location.ViewName;
                }
                else if (field.FieldName.Contains("合番") || field.Source?.Contains("合番") == true)
                {
                    if (drawingData.ValueLocations.TryGetValue("合番", out location))
                    {
                        field.HasDrawingLocation = true;
                        field.DrawingX = location.X;
                        field.DrawingY = location.Y;
                        field.DrawingViewName = location.ViewName;
                    }
                }
                else if (field.FieldName.Contains("部品番号") || field.Source?.Contains("部品番号") == true)
                {
                    if (drawingData.ValueLocations.TryGetValue("部品番号", out location))
                    {
                        field.HasDrawingLocation = true;
                        field.DrawingX = location.X;
                        field.DrawingY = location.Y;
                        field.DrawingViewName = location.ViewName;
                    }
                }
            }
        }

        private static void FinalizeItemResult(
            DrawingCheckItemResult itemResult,
            string comparisonLabel)
        {
            if (itemResult == null)
                return;

            bool hasNg = false;
            bool hasWarning = false;
            List<string> errorNotes = new List<string>();

            foreach (DrawingBomFieldResult field in itemResult.Fields)
            {
                if (field == null || field.Status == DrawingBomCheckStatus.NotApplicable)
                    continue;

                if (field.Status == DrawingBomCheckStatus.NG)
                {
                    hasNg = true;
                    errorNotes.Add(
                        $"{field.FieldName}: {comparisonLabel}={field.BomValue} / Drawing={field.DrawingValue}");
                }
                else if (field.Status == DrawingBomCheckStatus.Warning)
                {
                    hasWarning = true;
                    if (!string.IsNullOrEmpty(field.Message))
                        errorNotes.Add($"{field.FieldName}: {field.Message}");
                }
            }

            if (hasNg)
                itemResult.Status = DrawingBomCheckStatus.NG;
            else if (hasWarning)
                itemResult.Status = DrawingBomCheckStatus.Warning;
            else
                itemResult.Status = DrawingBomCheckStatus.OK;

            itemResult.Note = string.Join(" | ", errorNotes);
        }

        private static bool IsAssemblyModelPath(string pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName))
                return false;

            return string.Equals(
                Path.GetExtension(pathOrName),
                ".SLDASM",
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAssemblyDocument(ModelDoc2 model)
        {
            if (model == null)
                return false;

            try
            {
                return model.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY;
            }
            catch
            {
                return false;
            }
        }

        private static void GetPrimaryReferencedModel(
            DrawingDoc drawing,
            out ModelDoc2 referencedModel,
            out string referencedConfiguration)
        {
            referencedModel = null;
            referencedConfiguration = "";

            if (drawing == null)
                return;

            ModelDoc2 firstReferencedModel = null;
            string firstReferencedConfiguration = "";

            try
            {
                SolidWorks.Interop.sldworks.View view =
                    drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;

                while (view != null)
                {
                    ModelDoc2 model = null;
                    try { model = view.ReferencedDocument as ModelDoc2; }
                    catch { }

                    if (model != null)
                    {
                        string cfg = "";
                        try { cfg = view.ReferencedConfiguration ?? ""; }
                        catch { }

                        if (firstReferencedModel == null)
                        {
                            firstReferencedModel = model;
                            firstReferencedConfiguration = cfg;
                        }

                        if (IsAssemblyDocument(model))
                        {
                            referencedModel = model;
                            referencedConfiguration = cfg;
                            return;
                        }
                    }

                    view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
                }
            }
            catch { }

            referencedModel = firstReferencedModel;
            referencedConfiguration = firstReferencedConfiguration;
        }

        private ModelDoc2 OpenAssemblyDocumentSilentReadOnly(
            string assemblyPath,
            out bool openedByCommand)
        {
            openedByCommand = false;

            if (swApp == null ||
                string.IsNullOrWhiteSpace(assemblyPath) ||
                !File.Exists(assemblyPath) ||
                !IsAssemblyModelPath(assemblyPath))
            {
                return null;
            }

            ModelDoc2 alreadyOpen = swApp.GetOpenDocumentByName(assemblyPath) as ModelDoc2;
            if (alreadyOpen != null)
                return alreadyOpen;

            int errors = 0;
            int warnings = 0;
            int options = (int)(
                swOpenDocOptions_e.swOpenDocOptions_Silent |
                swOpenDocOptions_e.swOpenDocOptions_ReadOnly);

            ModelDoc2 opened = swApp.OpenDoc6(
                assemblyPath,
                (int)swDocumentTypes_e.swDocASSEMBLY,
                options,
                "",
                ref errors,
                ref warnings) as ModelDoc2;

            openedByCommand = opened != null;
            return opened;
        }

        private static string GetSafeActiveConfigurationName(ModelDoc2 model)
        {
            if (model == null)
                return "";

            try
            {
                ConfigurationManager mgr = model.ConfigurationManager;
                Configuration cfg = mgr != null ? mgr.ActiveConfiguration : null;
                return cfg != null ? (cfg.Name ?? "") : "";
            }
            catch
            {
                return "";
            }
        }

        private void ReadBomAndComponentProperties(
            DataGridViewRow row,
            string targetPartNo,
            ref string w,
            ref string l,
            ref string material,
            ref string thickness,
            ref string goban,
            ref string jobNo,
            ref string tehaiNo,
            ref string siteName,
            ref string productName,
            Dictionary<string, ModelPropertyLinkAudit> propertyLinkAudits)
        {
            if (row != null && row.DataGridView != null)
            {
                for (int c = 0; c < row.DataGridView.Columns.Count; c++)
                {
                    string h = NormalizeText(row.DataGridView.Columns[c].HeaderText);
                    if (h == "W" && string.IsNullOrWhiteSpace(w)) w = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                    if (h == "L" && string.IsNullOrWhiteSpace(l)) l = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                    if (h == "材質" && string.IsNullOrWhiteSpace(material)) material = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                    if (h == "板厚" && string.IsNullOrWhiteSpace(thickness)) thickness = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                    if (h == "合番" && string.IsNullOrWhiteSpace(goban)) goban = Convert.ToString(row.Cells[c].Value ?? "").Trim();
                }
            }

            try
            {
                object tag = row.Tag;
                // Background rows carry file/configuration names rather than
                // Component2 objects belonging to the user's SOLIDWORKS process.
                var snapshot = tag as BomDrawingReference;
                if (snapshot != null && swApp != null)
                {
                    ModelDoc2 compModel = swApp.GetOpenDocumentByName(snapshot.ModelPath ?? "") as ModelDoc2;
                    if (compModel == null)
                    {
                        ModelDoc2 active = swApp.ActiveDoc as ModelDoc2;
                        DrawingDoc activeDrawing = active as DrawingDoc;
                        ModelDoc2 referenced; string referencedConfiguration;
                        GetPrimaryReferencedModel(activeDrawing, out referenced, out referencedConfiguration);
                        if (referenced != null && string.Equals(referenced.GetPathName(), snapshot.ModelPath,
                            StringComparison.OrdinalIgnoreCase)) compModel = referenced;
                    }
                    if (compModel != null)
                    {
                        string cfg = snapshot.Configuration ?? "";
                        CaptureRequiredPropertyLinkAudits(compModel, cfg, propertyLinkAudits);
                        if (string.IsNullOrWhiteSpace(w)) w = GetModelCustomProperty(compModel, cfg, "W");
                        if (string.IsNullOrWhiteSpace(l)) l = GetModelCustomProperty(compModel, cfg, "L");
                        if (string.IsNullOrWhiteSpace(material)) material = GetModelCustomProperty(compModel, cfg, "材質");
                        if (string.IsNullOrWhiteSpace(thickness)) thickness = GetModelCustomProperty(compModel, cfg, "板厚");
                        if (string.IsNullOrWhiteSpace(goban)) goban = GetModelCustomProperty(compModel, cfg, "合番");
                        if (string.IsNullOrWhiteSpace(tehaiNo)) tehaiNo = GetModelCustomProperty(compModel, cfg, "手配番号");
                        if (string.IsNullOrWhiteSpace(tehaiNo)) tehaiNo = GetModelCustomProperty(compModel, "", "手配番号");
                        if (string.IsNullOrWhiteSpace(jobNo)) jobNo = GetModelCustomProperty(compModel, cfg, "工事番号");
                        if (string.IsNullOrWhiteSpace(jobNo)) jobNo = GetModelCustomProperty(compModel, "", "工事番号");
                        if (string.IsNullOrWhiteSpace(siteName)) siteName = GetModelCustomProperty(compModel, cfg, "現場名");
                        if (string.IsNullOrWhiteSpace(productName)) productName = GetModelCustomProperty(compModel, cfg, "品名");
                    }
                }
                if (tag is object[] comps && comps.Length > 0)
                {
                    foreach (object obj in comps)
                    {
                        Component2 comp = obj as Component2;
                        if (comp != null)
                        {
                            ModelDoc2 compModel = comp.GetModelDoc2() as ModelDoc2;
                            if (compModel != null)
                            {
                                string cfg = comp.ReferencedConfiguration ?? "";

                                CaptureRequiredPropertyLinkAudits(
                                    compModel,
                                    cfg,
                                    propertyLinkAudits);

                                if (string.IsNullOrWhiteSpace(w)) w = GetModelCustomProperty(compModel, cfg, "W");
                                if (string.IsNullOrWhiteSpace(l)) l = GetModelCustomProperty(compModel, cfg, "L");
                                if (string.IsNullOrWhiteSpace(material)) material = GetModelCustomProperty(compModel, cfg, "材質");
                                if (string.IsNullOrWhiteSpace(thickness)) thickness = GetModelCustomProperty(compModel, cfg, "板厚");
                                if (string.IsNullOrWhiteSpace(goban)) goban = GetModelCustomProperty(compModel, cfg, "合番");

                                if (string.IsNullOrWhiteSpace(tehaiNo)) tehaiNo = GetModelCustomProperty(compModel, cfg, "手配番号");
                                if (string.IsNullOrWhiteSpace(tehaiNo)) tehaiNo = GetModelCustomProperty(compModel, "", "手配番号");

                                if (string.IsNullOrWhiteSpace(jobNo)) jobNo = GetModelCustomProperty(compModel, cfg, "工事番号");
                                if (string.IsNullOrWhiteSpace(jobNo)) jobNo = GetModelCustomProperty(compModel, "", "工事番号");

                                if (string.IsNullOrWhiteSpace(siteName)) siteName = GetModelCustomProperty(compModel, cfg, "現場名");
                                if (string.IsNullOrWhiteSpace(productName)) productName = GetModelCustomProperty(compModel, cfg, "品名");
                            }
                        }
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(tehaiNo) && swApp != null)
            {
                ModelDoc2 activeDoc = swApp.ActiveDoc as ModelDoc2;
                if (activeDoc != null)
                {
                    tehaiNo = GetModelCustomProperty(activeDoc, "", "手配番号");
                    if (string.IsNullOrWhiteSpace(jobNo)) jobNo = GetModelCustomProperty(activeDoc, "", "工事番号");
                }
            }
        }

        private static void CaptureRequiredPropertyLinkAudits(
            ModelDoc2 model,
            string configurationName,
            Dictionary<string, ModelPropertyLinkAudit> audits)
        {
            if (model == null || audits == null)
                return;

            string[] requiredProperties = { "材質", "板厚" };
            foreach (string propertyName in requiredProperties)
            {
                ModelPropertyLinkAudit audit = ReadModelPropertyLinkAudit(
                    model,
                    configurationName,
                    propertyName);

                ModelPropertyLinkAudit current;
                bool hasCurrent = audits.TryGetValue(propertyName, out current);
                if (audit != null && audit.Exists &&
                    (!hasCurrent || (current.IsLinked && !audit.IsLinked)))
                {
                    audits[propertyName] = audit;
                }
            }
        }

        private static ModelPropertyLinkAudit ReadModelPropertyLinkAudit(
            ModelDoc2 model,
            string configurationName,
            string propertyName)
        {
            ModelPropertyLinkAudit audit = ReadModelPropertyLinkAuditAtScope(
                model,
                configurationName ?? "",
                propertyName);

            if (audit != null && audit.Exists)
                return audit;

            if (!string.IsNullOrWhiteSpace(configurationName))
                return ReadModelPropertyLinkAuditAtScope(model, "", propertyName);

            return audit;
        }

        private static ModelPropertyLinkAudit ReadModelPropertyLinkAuditAtScope(
            ModelDoc2 model,
            string scope,
            string propertyName)
        {
            ModelPropertyLinkAudit audit = new ModelPropertyLinkAudit
            {
                PropertyName = propertyName,
                Scope = string.IsNullOrWhiteSpace(scope) ? "DOCUMENT" : "CONFIG:" + scope
            };

            if (model == null || string.IsNullOrWhiteSpace(propertyName))
                return audit;

            try
            {
                CustomPropertyManager manager =
                    model.Extension.get_CustomPropertyManager(scope ?? "");

                string raw;
                string resolved;
                bool wasResolved;
                bool linkedToParent;
                int getResult = manager.Get6(
                    propertyName,
                    false,
                    out raw,
                    out resolved,
                    out wasResolved,
                    out linkedToParent);

                audit.RawExpression = raw ?? "";
                audit.ResolvedValue = resolved ?? "";
                audit.Exists = getResult ==
                    (int)swCustomInfoGetResult_e.swCustomInfoGetResult_ResolvedValue;

                if (!audit.Exists)
                {
                    audit.Exists =
                        !string.IsNullOrWhiteSpace(audit.RawExpression) ||
                        !string.IsNullOrWhiteSpace(audit.ResolvedValue);
                }

                audit.IsLinked =
                    audit.Exists &&
                    (linkedToParent ||
                     LooksLikePropertyExpression(audit.RawExpression));
            }
            catch (Exception ex)
            {
                LogDebug(
                    "[PROPERTY LINK AUDIT ERROR] property=\"" + propertyName +
                    "\" scope=\"" + audit.Scope + "\" error=" + ex.Message);
            }

            return audit;
        }

        private static bool LooksLikePropertyExpression(string rawValue)
        {
            string raw = (rawValue ?? "").Trim();
            if (raw.Length == 0)
                return false;

            return raw.IndexOf("$PRP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   raw.IndexOf("$PRPSHEET", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   raw.IndexOf("$PRPMODEL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   raw.IndexOf("SW-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (raw.IndexOf('@') >= 0 && raw.IndexOf('"') >= 0);
        }

        /// <summary>
        /// Helper đọc số lượng từ Custom Property của 3D model.
        /// LƯU Ý: CHECK DRAWING không còn dùng helper này làm nguồn chuẩn 数量.
        /// Nguồn chuẩn của 数量 cho cả COMPONENT và UNIT là SolidWorks BOM row.
        /// Giữ helper để tương thích với các logic khác nếu cần.
        /// </summary>
        private static string GetModelQuantityProperty(ModelDoc2 model, string configurationName)
        {
            if (model == null)
                return "";

            string quantity =
                GetModelCustomProperty(
                    model,
                    configurationName,
                    "数量");

            if (string.IsNullOrWhiteSpace(quantity))
            {
                quantity =
                    GetModelCustomProperty(
                        model,
                        configurationName,
                        "Qty");
            }

            return (quantity ?? "").Trim();
        }

        private static string GetModelCustomProperty(ModelDoc2 model, string configurationName, string propName)
        {
            if (model == null || string.IsNullOrWhiteSpace(propName))
                return "";

            try
            {
                CustomPropertyManager propMgr = model.Extension.get_CustomPropertyManager(configurationName ?? "");
                string valOut;
                string resolvedValOut;
                bool wasResolved;
                bool linkToProperty;
                propMgr.Get6(propName, false, out valOut, out resolvedValOut, out wasResolved, out linkToProperty);
                if (!string.IsNullOrWhiteSpace(resolvedValOut))
                    return resolvedValOut;

                propMgr = model.Extension.get_CustomPropertyManager("");
                propMgr.Get6(propName, false, out valOut, out resolvedValOut, out wasResolved, out linkToProperty);
                return !string.IsNullOrWhiteSpace(resolvedValOut) ? resolvedValOut : (valOut ?? "");
            }
            catch
            {
                return "";
            }
        }

        #endregion

        #region Path Resolution & Silent Document Helpers

        internal string ResolveBomDrawingPath(DataGridViewRow row, ModelDoc2 bomDocument, out string partPath)
        { return ResolveDrawingPath(row, BuildSearchDirectories(bomDocument), out partPath); }

        internal string ReadDisplayedDxfName(ModelDoc2 model)
        {
            var drawing = model as DrawingDoc;
            if (drawing == null) return "";
            var sheet = drawing.GetCurrentSheet() as Sheet;
            string name = ResolveCurrentSheetName(drawing, sheet);
            var bounds = ResolveSheetFrameBounds(sheet);
            return ExtractAllTitleBlockValues(ScanCurrentSheetNotes(drawing, name, bounds),
                ScanCurrentSheetTables(drawing, name, model, bounds), model).DxfFileName;
        }
        private string ResolveDrawingPath(
            DataGridViewRow row,
            List<string> searchDirectories,
            out string resolvedPartPath)
        {
            resolvedPartPath = "";
            if (row == null)
                return "";

            var snapshot = row.Tag as BomDrawingReference;
            if (snapshot != null)
            {
                resolvedPartPath = snapshot.ModelPath ?? "";
                return snapshot.DrawingPath ?? "";
            }

            string fileName = GetCellText(row, 5);
            string baseName = Path.GetFileNameWithoutExtension(fileName);

            object tag = row.Tag;
            if (tag is object[] comps && comps.Length > 0)
            {
                foreach (object obj in comps)
                {
                    Component2 comp = obj as Component2;
                    if (comp != null)
                    {
                        string path = comp.GetPathName();
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        {
                            resolvedPartPath = path;
                            string drwUpper = Path.ChangeExtension(path, ".SLDDRW");
                            if (File.Exists(drwUpper)) return drwUpper;
                            string drwLower = Path.ChangeExtension(path, ".slddrw");
                            if (File.Exists(drwLower)) return drwLower;
                        }
                    }
                }
            }
            else if (tag is string pathStr && !string.IsNullOrWhiteSpace(pathStr) && File.Exists(pathStr))
            {
                resolvedPartPath = pathStr;
                string drwUpper = Path.ChangeExtension(pathStr, ".SLDDRW");
                if (File.Exists(drwUpper)) return drwUpper;
                string drwLower = Path.ChangeExtension(pathStr, ".slddrw");
                if (File.Exists(drwLower)) return drwLower;
            }

            if (!string.IsNullOrWhiteSpace(fileName) && Path.IsPathRooted(fileName))
            {
                resolvedPartPath = fileName;
                string drwUpper = Path.ChangeExtension(fileName, ".SLDDRW");
                if (File.Exists(drwUpper)) return drwUpper;
                string drwLower = Path.ChangeExtension(fileName, ".slddrw");
                if (File.Exists(drwLower)) return drwLower;
            }

            if (!string.IsNullOrWhiteSpace(baseName) && searchDirectories != null)
            {
                foreach (string dir in searchDirectories)
                {
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                        continue;

                    // Resolve model path BEFORE returning the Drawing path.
                    // Old code returned .SLDDRW first, which left resolvedPartPath empty for Assembly rows.
                    if (string.IsNullOrWhiteSpace(resolvedPartPath))
                    {
                        string prtUpper = Path.Combine(dir, baseName + ".SLDPRT");
                        string prtLower = Path.Combine(dir, baseName + ".sldprt");
                        string asmUpper = Path.Combine(dir, baseName + ".SLDASM");
                        string asmLower = Path.Combine(dir, baseName + ".sldasm");

                        if (File.Exists(prtUpper))
                            resolvedPartPath = prtUpper;
                        else if (File.Exists(prtLower))
                            resolvedPartPath = prtLower;
                        else if (File.Exists(asmUpper))
                            resolvedPartPath = asmUpper;
                        else if (File.Exists(asmLower))
                            resolvedPartPath = asmLower;
                    }

                    string drwUpper = Path.Combine(dir, baseName + ".SLDDRW");
                    if (File.Exists(drwUpper)) return drwUpper;

                    string drwLower = Path.Combine(dir, baseName + ".slddrw");
                    if (File.Exists(drwLower)) return drwLower;
                }
            }

            return "";
        }

        private List<string> BuildSearchDirectories(ModelDoc2 activeModel)
        {
            List<string> directories = new List<string>();
            HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (activeModel != null)
            {
                string activePath = activeModel.GetPathName();
                if (!string.IsNullOrWhiteSpace(activePath))
                {
                    string dir = Path.GetDirectoryName(activePath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && visited.Add(dir))
                        directories.Add(dir);
                }
            }

            if (bomGrid != null)
            {
                foreach (DataGridViewRow row in bomGrid.Rows)
                {
                    if (row.IsNewRow)
                        continue;

                    object tag = row.Tag;
                    if (tag is object[] comps)
                    {
                        foreach (object obj in comps)
                        {
                            Component2 comp = obj as Component2;
                            if (comp != null)
                            {
                                string compPath = comp.GetPathName();
                                if (!string.IsNullOrWhiteSpace(compPath))
                                {
                                    string dir = Path.GetDirectoryName(compPath);
                                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && visited.Add(dir))
                                        directories.Add(dir);
                                }
                            }
                        }
                    }
                    else if (tag is string partPath && !string.IsNullOrWhiteSpace(partPath))
                    {
                        string dir = Path.GetDirectoryName(partPath);
                        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && visited.Add(dir))
                            directories.Add(dir);
                    }
                }
            }

            return directories;
        }

        private void ActivateDrawingForDisplayRead(ModelDoc2 model, DrawingDoc drawing)
        {
            if (swApp == null || model == null || drawing == null)
                return;
            try
            {
                try { model.Visible = true; } catch { }
                int errors = 0;
                ModelDoc2 activated = swApp.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors) as ModelDoc2;
                LogDebug($"[DRAWING ACTIVATE] title={model.GetTitle()} success={activated != null} errors={errors}");
                Sheet sheet = drawing.GetCurrentSheet() as Sheet;
                string current = sheet != null ? (sheet.GetName() ?? "").Trim() : "";
                if (string.IsNullOrWhiteSpace(current))
                {
                    Array names = drawing.GetSheetNames() as Array;
                    if (names != null && names.Length > 0)
                    {
                        string first = Convert.ToString(names.GetValue(0));
                        if (!string.IsNullOrWhiteSpace(first))
                        {
                            bool switched = drawing.ActivateSheet(first);
                            LogDebug($"[DRAWING SHEET ACTIVATE] sheet={first} success={switched}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug($"[DRAWING ACTIVATE WARNING] message={ex.Message}");
            }
        }

        private void RefreshDrawingBeforeCheck(
            ModelDoc2 drawingModel,
            DrawingDoc drawing,
            string sheetName)
        {
            if (drawingModel == null)
                return;

            try
            {
                // Bảo đảm đúng sheet đang được kiểm tra là active trước rebuild.
                if (drawing != null &&
                    !string.IsNullOrWhiteSpace(sheetName))
                {
                    try
                    {
                        Sheet curSheet = drawing.GetCurrentSheet() as Sheet;
                        string curName = curSheet != null ? (curSheet.GetName() ?? "").Trim() : "";
                        if (!string.Equals(curName, sheetName, StringComparison.OrdinalIgnoreCase))
                        {
                            drawing.ActivateSheet(sheetName);
                        }
                    }
                    catch
                    {
                    }
                }

                try
                {
                    drawingModel.GraphicsRedraw2();
                }
                catch
                {
                }

                LogDebug(
                    $"[DRAWING REFRESH] sheet=\"{sheetName}\" " +
                    "DISPLAY_READ_READY");
            }
            catch (Exception ex)
            {
                // Không dừng batch chỉ vì rebuild thất bại.
                // Scanner vẫn tiếp tục đọc dữ liệu hiện có và log sẽ cho biết.
                LogDebug(
                    $"[DRAWING REFRESH WARNING] sheet=\"{sheetName}\" " +
                    $"message=\"{ex.Message}\"");
            }
        }

        // Diagnostic: enumerate open documents in the same SOLIDWORKS
        // process. Never reuse a same-named Drawing from a different folder.
        // Never activate or close a user-owned document.
        private ModelDoc2 FindOpenDrawingByExactPath(string expectedDrawingPath)
        {
            if (swApp == null || string.IsNullOrWhiteSpace(expectedDrawingPath))
                return null;

            string expected;
            try { expected = Path.GetFullPath(expectedDrawingPath); }
            catch (Exception ex)
            {
                LogDebug("[DRAWING OPEN DOC SCAN] invalid expected path " +
                    ex.GetType().Name);
                return null;
            }

            try
            {
                ModelDoc2 direct = swApp.GetOpenDocumentByName(expected) as ModelDoc2;
                if (direct != null)
                {
                    string directPath = direct.GetPathName() ?? "";
                    string fullDirect = "";
                    try { fullDirect = Path.GetFullPath(directPath); } catch { }
                    if (string.Equals(expected, fullDirect,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        LogDebug("[DRAWING OPEN DOC SCAN] direct=EXACT_MATCH " +
                            "path=" + fullDirect);
                        return direct;
                    }
                    LogDebug("[DRAWING OPEN DOC SCAN] direct=PATH_MISMATCH " +
                        "path=" + directPath);
                }
            }
            catch (Exception ex)
            {
                LogDebug("[DRAWING OPEN DOC SCAN] direct=ERROR " +
                    ex.GetType().Name + " " + ex.Message);
            }

            int scanned = 0, sameNameDifferentPath = 0;
            ModelDoc2 exact = null;
            try
            {
                object openDocs = swApp.GetDocuments();
                Array docs = openDocs as Array;
                if (docs != null)
                {
                    foreach (object entry in docs)
                    {
                        ModelDoc2 doc = entry as ModelDoc2;
                        if (doc == null) continue;
                        string candidatePath = "";
                        try { candidatePath = doc.GetPathName() ?? ""; }
                        catch { continue; }
                        scanned++;
                        if (string.IsNullOrWhiteSpace(candidatePath)) continue;
                        string fullPath;
                        try { fullPath = Path.GetFullPath(candidatePath); }
                        catch { continue; }

                        if (string.Equals(fullPath, expected,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            exact = doc;
                            break;
                        }
                        if (string.Equals(Path.GetFileName(fullPath),
                                Path.GetFileName(expected),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            sameNameDifferentPath++;
                            LogDebug("[DRAWING OPEN DOC SCAN] SAME_NAME_DIFFERENT_PATH " +
                                "target=" + expected + " open=" + fullPath);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug("[DRAWING OPEN DOC SCAN] enumeration=ERROR " +
                    ex.GetType().Name + " " + ex.Message);
            }

            LogDebug("[DRAWING OPEN DOC SCAN] process=" +
                Process.GetCurrentProcess().Id + " scanned=" + scanned +
                " exactMatch=" + (exact != null) +
                " sameNameOtherPath=" + sameNameDifferentPath +
                " target=" + expected);
            return exact;
        }

        private ModelDoc2 OpenDrawingDocumentSilent(string drawingPath, out bool openedByCommand)
        {
            openedByCommand = false;

            if (string.IsNullOrWhiteSpace(drawingPath) || !File.Exists(drawingPath))
                return null;

            // GetOpenDocumentByName can return null for a document that the
            // user believes is already open (different folder, session, etc.).
            // Verify full path and enumerate THIS ISldWorks session before
            // concluding the Drawing must be opened invisibly.
            ModelDoc2 openDoc = FindOpenDrawingByExactPath(drawingPath);
            if (openDoc != null)
            {
                LogDebug("[DRAWING REUSE] path=" + drawingPath +
                    " openedByCommand=False (user-owned document preserved)");
                return openDoc;
            }
            LogDebug("[DRAWING REUSE] exact match unavailable; hidden OpenDoc6 required");

            int errors = 0;
            int warnings = 0;
            int docType = (int)swDocumentTypes_e.swDocDRAWING;
            bool visibilityChanged = false;
            bool restoreTo = true;
            try
            {
                if (strictHiddenBatch)
                {
                    restoreTo = swApp.GetDocumentVisible(docType);
                    swApp.DocumentVisible(false, docType);
                    visibilityChanged = true;
                    LogDebug("[STRICT HIDDEN OPEN] visible=false path=" + drawingPath);
                }
                else
                {
                    swApp.DocumentVisible(true, docType);
                    visibilityChanged = true;
                }

                int openOptions = (int)(swOpenDocOptions_e.swOpenDocOptions_Silent |
                    swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
                ModelDoc2 openedDoc = swApp.OpenDoc6(drawingPath, docType,
                    openOptions, "", ref errors, ref warnings) as ModelDoc2;
                openedByCommand = openedDoc != null;
                LogDebug("[DRAWING OPEN] hidden=" + strictHiddenBatch +
                    " success=" + openedByCommand + " errors=" + errors +
                    " warnings=" + warnings);
                return openedDoc;
            }
            finally
            {
                if (visibilityChanged)
                {
                    try { swApp.DocumentVisible(restoreTo, docType); }
                    catch (Exception ex) { LogDebug("[DRAWING VISIBILITY RESTORE ERROR] " + ex); }
                }
            }
        }

        #endregion

        #region Scanning & Data Helper Methods

        private List<NoteDiagnosticInfo> ScanCurrentSheetNotes(
            DrawingDoc drawing,
            string targetSheetName,
            SheetFrameBounds frameBounds)
        {
            List<NoteDiagnosticInfo> result =
                new List<NoteDiagnosticInfo>();

            if (drawing == null)
                return result;

            HashSet<string> seen =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            int noteCounter = 1;
            int outsideFrameSkipped = 0;

            // PASS 1:
            // Normal notes owned by Drawing Views / Sheet View.
            try
            {
                SolidWorks.Interop.sldworks.View view =
                    drawing.GetFirstView()
                    as SolidWorks.Interop.sldworks.View;

                while (view != null)
                {
                    if (IsViewOnSheet(
                            view,
                            targetSheetName))
                    {
                        string viewName =
                            view.Name ?? "";

                        try
                        {
                            Note note =
                                view.GetFirstNote()
                                as Note;

                            while (note != null)
                            {
                                try
                                {
                                    Annotation ann =
                                        note.GetAnnotation()
                                        as Annotation;

                                    NoteDiagnosticInfo info =
                                        ExtractNoteInfo(
                                            note,
                                            ann,
                                            viewName,
                                            targetSheetName,
                                            noteCounter);

                                    if (!IsNoteInsideFrame(info, frameBounds))
                                    {
                                        outsideFrameSkipped++;
                                    }
                                    else if (TryAddUniqueNote(
                                                 result,
                                                 seen,
                                                 info))
                                    {
                                        noteCounter++;
                                    }
                                }
                                catch
                                {
                                }

                                note =
                                    note.GetNext()
                                    as Note;
                            }
                        }
                        catch
                        {
                        }
                    }

                    view =
                        view.GetNextView()
                        as SolidWorks.Interop.sldworks.View;
                }
            }
            catch
            {
            }

            // PASS 2:
            // Sheet-format notes are not always returned by View.GetFirstNote().
            // Walk the current document annotation chain as a fallback.
            try
            {
                ModelDoc2 model =
                    drawing as ModelDoc2;

                if (model != null)
                {
                    Annotation ann =
                        model.GetFirstAnnotation2()
                        as Annotation;

                    while (ann != null)
                    {
                        try
                        {
                            Note note =
                                ann.GetSpecificAnnotation()
                                as Note;

                            if (note != null)
                            {
                                NoteDiagnosticInfo info =
                                    ExtractNoteInfo(
                                        note,
                                        ann,
                                        targetSheetName,
                                        targetSheetName,
                                        noteCounter);

                                if (!IsNoteInsideFrame(info, frameBounds))
                                {
                                    outsideFrameSkipped++;
                                }
                                else if (TryAddUniqueNote(
                                             result,
                                             seen,
                                             info))
                                {
                                    noteCounter++;
                                }
                            }
                        }
                        catch
                        {
                        }

                        try
                        {
                            ann =
                                ann.GetNext3()
                                as Annotation;
                        }
                        catch
                        {
                            ann = null;
                        }
                    }
                }
            }
            catch
            {
            }

            LogDebug(
                $"[NOTE SCAN] sheet=\"" +
                $"{(string.IsNullOrWhiteSpace(targetSheetName) ? "<ALL_VIEWS>" : targetSheetName)}\" " +
                $"count={result.Count} outsideFrameSkipped={outsideFrameSkipped}");

            return result;
        }

        private static bool TryAddUniqueNote(
            List<NoteDiagnosticInfo> result,
            HashSet<string> seen,
            NoteDiagnosticInfo info)
        {
            if (result == null ||
                seen == null ||
                info == null)
            {
                return false;
            }

            string key =
                (info.Name ?? "") + "|" +
                (info.DisplayedText ?? "") + "|" +
                (info.RawText ?? "") + "|" +
                Math.Round(info.X, 7)
                    .ToString(
                        CultureInfo.InvariantCulture) + "|" +
                Math.Round(info.Y, 7)
                    .ToString(
                        CultureInfo.InvariantCulture);

            if (!seen.Add(key))
                return false;

            result.Add(info);
            return true;
        }

        private NoteDiagnosticInfo ExtractNoteInfo(
            Note note,
            Annotation ann,
            string viewName,
            string sheetName,
            int index)
        {
            if (note == null)
                return null;

            string displayedText = "";
            try { displayedText = note.GetText() ?? ""; }
            catch { displayedText = ""; }

            string rawText = "";
            try { rawText = note.PropertyLinkedText ?? ""; }
            catch { rawText = displayedText; }

            if (string.IsNullOrEmpty(rawText))
                rawText = displayedText;

            double x = 0;
            double y = 0;
            bool hasPosition = false;
            bool isHidden = false;
            string annName = "";

            if (ann != null)
            {
                try { isHidden = ann.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden; }
                catch { }
                try
                {
                    annName = ann.GetName() ?? "";
                    double[] pos = ann.GetPosition() as double[];
                    if (pos != null && pos.Length >= 2)
                    {
                        x = pos[0];
                        y = pos[1];
                        hasPosition = true;
                    }
                }
                catch { }
            }

            // Không dùng dynamic IsBomBalloon()/IsBalloon() ở đây.
            // Một số phiên bản SOLIDWORKS Interop không expose các member này
            // qua runtime binder và tạo hàng loạt RuntimeBinderException trong Output.
            // Type chỉ dùng cho diagnostic, không ảnh hưởng logic kiểm tra.
            string objType = "Note";

            string source = "MANUAL_OR_STATIC";
            if (!string.IsNullOrEmpty(rawText) &&
                (rawText.Contains("$PRP") ||
                 rawText.Contains("$PRPSHEET") ||
                 rawText.Contains("$PRPMODEL") ||
                 rawText.Contains("$PRPVIEW") ||
                 rawText.Contains("\"SW-") ||
                 rawText.Contains("\"sw-")))
            {
                source = "LINKED";
            }

            return new NoteDiagnosticInfo
            {
                Index = index,
                Name = annName,
                ViewName = viewName,
                SheetName = sheetName,
                Type = objType,
                DisplayedText = displayedText,
                RawText = rawText,
                Source = source,
                HasPosition = hasPosition,
                IsHidden = isHidden,
                X = x,
                Y = y
            };
        }

        private static void LogTableDiagnostics(
            List<TableDiagnosticInfo> tables)
        {
            int count = tables != null ? tables.Count : 0;

            LogDebug(
                $"[TABLE SCAN] count={count}");

            if (tables == null)
                return;

            foreach (TableDiagnosticInfo table in tables)
            {
                if (table == null)
                    continue;

                LogDebug(
                    $"[TABLE] index={table.Index} " +
                    $"name=\"{table.Name}\" " +
                    $"view=\"{table.ViewName}\" " +
                    $"rows={table.RowCount} cols={table.ColumnCount} " +
                    $"X={table.X:F6} Y={table.Y:F6}");

                foreach (TableCellDiagnosticInfo cell in table.Cells)
                {
                    if (cell == null)
                        continue;

                    string text =
                        (cell.DisplayedText ?? "")
                        .Replace("\r", " ")
                        .Replace("\n", " ")
                        .Trim();

                    if (string.IsNullOrWhiteSpace(text))
                        continue;

                    LogDebug(
                        $"[TABLE CELL] table={table.Index} " +
                        $"r={cell.Row} c={cell.Column} " +
                        $"text=\"{text}\" " +
                        $"X={cell.X:F6} Y={cell.Y:F6}");
                }
            }
        }

        private List<TableDiagnosticInfo> ScanCurrentSheetTables(
            DrawingDoc drawing,
            string targetSheetName,
            ModelDoc2 drawingModel,
            SheetFrameBounds frameBounds,
            List<TableDiagnosticInfo> outsideSheetTables = null)
        {
            List<TableDiagnosticInfo> result = new List<TableDiagnosticInfo>();
            HashSet<ITableAnnotation> visited = new HashSet<ITableAnnotation>();
            int tableCounter = 1;

            if (drawing != null)
            {
                try
                {
                    SolidWorks.Interop.sldworks.View view = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
                    while (view != null)
                    {
                        if (IsViewOnSheet(view, targetSheetName))
                        {
                            string viewName = view.Name ?? "";

                            object[] tables = null;
                            try { tables = view.GetTableAnnotations() as object[]; }
                            catch { }

                            if (tables != null && tables.Length > 0)
                            {
                                foreach (object obj in tables)
                                {
                                    ITableAnnotation table = obj as ITableAnnotation;
                                    if (table != null && visited.Add(table))
                                    {
                                        TableDiagnosticInfo info = ExtractTableInfo(
                                            table,
                                            viewName,
                                            targetSheetName,
                                            tableCounter,
                                            drawingModel,
                                            frameBounds,
                                            outsideSheetTables);
                                        if (info != null)
                                        {
                                            result.Add(info);
                                            tableCounter++;
                                        }
                                    }
                                }
                            }
                        }

                        view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
                    }
                }
                catch { }
            }

            return result;
        }

        private static string ResolveLinkedTableProperty(
            ModelDoc2 drawingModel,
            string rawExpression,
            string propertyName)
        {
            if (drawingModel == null ||
                string.IsNullOrWhiteSpace(propertyName))
            {
                return "";
            }

            string raw = rawExpression ?? "";

            // $PRP:"..." thường là property của chính Drawing document.
            // Thử Drawing trước, rồi mới fallback sang model được Drawing tham chiếu.
            if (raw.IndexOf("$PRP:", StringComparison.OrdinalIgnoreCase) >= 0 &&
                raw.IndexOf("$PRPSHEET", StringComparison.OrdinalIgnoreCase) < 0 &&
                raw.IndexOf("$PRPMODEL", StringComparison.OrdinalIgnoreCase) < 0)
            {
                string drawingValue =
                    GetModelCustomProperty(
                        drawingModel,
                        "",
                        propertyName);

                if (!string.IsNullOrWhiteSpace(drawingValue))
                    return drawingValue;
            }

            DrawingDoc drawing = drawingModel as DrawingDoc;
            if (drawing != null)
            {
                string referencedValue =
                    ResolvePropertyFromDrawingViews(
                        drawing,
                        propertyName);

                if (!string.IsNullOrWhiteSpace(referencedValue))
                    return referencedValue;
            }

            return "";
        }

        internal static string SelectDrawingTableText(
            string displayed, string displayedWithHidden, string raw, out string source)
        {
            if (!string.IsNullOrWhiteSpace(displayed) && !ContainsTablePropertyExpression(displayed))
            {
                source = "DISPLAYED_TEXT2";
                return displayed;
            }
            if (!string.IsNullOrWhiteSpace(displayedWithHidden) && !ContainsTablePropertyExpression(displayedWithHidden))
            {
                source = "DISPLAYED_TEXT2_INCLUDE_HIDDEN";
                return displayedWithHidden;
            }
            if (!string.IsNullOrWhiteSpace(raw) && !ContainsTablePropertyExpression(raw)
                && !raw.TrimStart().StartsWith("$", StringComparison.OrdinalIgnoreCase))
            {
                source = "RAW_STATIC_FALLBACK";
                return raw;
            }
            // A missing/unresolved display must remain missing, so the comparison
            // warns instead of comparing a model property against itself.
            source = "DRAWING_DISPLAY_UNAVAILABLE";
            return "";
        }

        internal static bool IsIncompleteLinkedTableDisplay(string raw, string display)
        {
            if (!ContainsTablePropertyExpression(raw))
                return false;
            // The linked value can vanish while a fixed suffix such as (kg)
            // survives. This is missing display evidence, not a mass mismatch.
            string literal = Regex.Replace(raw ?? "",
                @"\$PRP(?:SHEET|MODEL|VIEW)?\s*:\s*""[^""]+""", "", RegexOptions.IgnoreCase);
            return string.Equals(CleanTableCellText(display), CleanTableCellText(literal), StringComparison.Ordinal);
        }

        internal static bool AreDisplayedMassValuesEquivalent(string display, string expected)
        {
            const string pattern = @"^\s*(?<number>[+-]?\d+(?:[.,]\d+)?)\s*(?:\(\s*kg\s*\)|kg)?\s*$";
            Match d = Regex.Match(display ?? "", pattern, RegexOptions.IgnoreCase);
            Match e = Regex.Match(expected ?? "", pattern, RegexOptions.IgnoreCase);
            if (!d.Success || !e.Success)
                return false;
            string dNum = d.Groups["number"].Value.Replace(',', '.');
            string eNum = e.Groups["number"].Value.Replace(',', '.');
            decimal dv, ev;
            const NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
            if (!decimal.TryParse(dNum, styles, CultureInfo.InvariantCulture, out dv)
                || !decimal.TryParse(eNum, styles, CultureInfo.InvariantCulture, out ev))
                return false;
            // Exact numeric equivalence (formatting and trailing zeros may differ).
            if (dv == ev)
                return true;
            // Allow SOLIDWORKS display rounding when the Drawing displays fewer decimal places
            // than the underlying Assembly property (e.g., 1.3(kg) vs 1.31, 1.0(kg) vs 0.95, 5.9(kg) vs 5.86).
            int dDecimals = CountDecimalPlaces(dNum);
            int eDecimals = CountDecimalPlaces(eNum);
            if (dDecimals < eDecimals)
            {
                decimal roundedAway = Math.Round(ev, dDecimals, MidpointRounding.AwayFromZero);
                decimal roundedEven = Math.Round(ev, dDecimals, MidpointRounding.ToEven);
                if (dv == roundedAway || dv == roundedEven)
                    return true;
            }
            return false;
        }

        private static int CountDecimalPlaces(string normalizedNumber)
        {
            if (string.IsNullOrWhiteSpace(normalizedNumber))
                return 0;
            int dot = normalizedNumber.IndexOf('.');
            return dot < 0 ? 0 : Math.Max(0, normalizedNumber.Length - dot - 1);
        }

        private static bool ContainsTablePropertyExpression(string text)
        {
            return Regex.IsMatch(text ?? "", @"\$PRP(?:SHEET|MODEL|VIEW)?\s*:", RegexOptions.IgnoreCase);
        }

        internal static bool TryComputeTableFootprintFromDimensions(
            double x, double y, double width, double height, int anchorType,
            out double minX, out double maxX, out double minY, out double maxY,
            out string diagnostic)
        {
            minX = 0.0;
            maxX = 0.0;
            minY = 0.0;
            maxY = 0.0;

            if (!(width > 0.0 && height > 0.0) ||
                double.IsNaN(width) || double.IsNaN(height) ||
                double.IsInfinity(width) || double.IsInfinity(height) ||
                double.IsNaN(x) || double.IsNaN(y) ||
                double.IsInfinity(x) || double.IsInfinity(y))
            {
                diagnostic = "geometry=INVALID_DIM";
                return false;
            }

            switch ((swBOMConfigurationAnchorType_e)anchorType)
            {
                case swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft:
                    minX = x; maxX = x + width;
                    minY = y - height; maxY = y;
                    break;
                case swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopRight:
                    minX = x - width; maxX = x;
                    minY = y - height; maxY = y;
                    break;
                case swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomLeft:
                    minX = x; maxX = x + width;
                    minY = y; maxY = y + height;
                    break;
                case swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomRight:
                    minX = x - width; maxX = x;
                    minY = y; maxY = y + height;
                    break;
                default:
                    diagnostic = "anchorType=" + anchorType + " unsupported";
                    return false;
            }

            diagnostic = "anchorType=" + anchorType +
                " X=[" + minX.ToString("F6", CultureInfo.InvariantCulture) +
                "," + maxX.ToString("F6", CultureInfo.InvariantCulture) +
                "] Y=[" + minY.ToString("F6", CultureInfo.InvariantCulture) +
                "," + maxY.ToString("F6", CultureInfo.InvariantCulture) + "]";
            return true;
        }

        private static bool ComputeTableFootprintRect(
            ITableAnnotation table, double x, double y, int rows, int columns,
            out double minX, out double maxX, out double minY, out double maxY,
            out string diagnostic)
        {
            minX = 0.0;
            maxX = 0.0;
            minY = 0.0;
            maxY = 0.0;
            diagnostic = "geometry=UNAVAILABLE";

            if (table == null || rows < 1 || columns < 1 || rows > 500 || columns > 500)
                return false;

            try
            {
                double width = 0.0, height = 0.0;
                for (int c = 0; c < columns; c++)
                    width += table.GetColumnWidth(c);
                for (int r = 0; r < rows; r++)
                    height += table.GetRowHeight(r);

                int anchorType = table.AnchorType;
                return TryComputeTableFootprintFromDimensions(
                    x, y, width, height, anchorType,
                    out minX, out maxX, out minY, out maxY, out diagnostic);
            }
            catch (Exception e)
            {
                diagnostic = "geometry=ERROR " + e.GetType().Name;
                return false;
            }
        }

        internal static void EvaluateTableRectBoundary(
            double minX, double maxX, double minY, double maxY,
            double sheetMinX, double sheetMinY, double sheetMaxX, double sheetMaxY,
            out bool intersectsSheet, out bool isPartiallyOutside)
        {
            intersectsSheet =
                maxX >= sheetMinX - DrawingFrameEpsilon &&
                minX <= sheetMaxX + DrawingFrameEpsilon &&
                maxY >= sheetMinY - DrawingFrameEpsilon &&
                minY <= sheetMaxY + DrawingFrameEpsilon;

            if (!intersectsSheet)
            {
                isPartiallyOutside = false;
                return;
            }

            bool fullyInside =
                minX >= sheetMinX - DrawingFrameEpsilon &&
                maxX <= sheetMaxX + DrawingFrameEpsilon &&
                minY >= sheetMinY - DrawingFrameEpsilon &&
                maxY <= sheetMaxY + DrawingFrameEpsilon;

            isPartiallyOutside = !fullyInside;
        }

        private static void EvaluateTableSheetBoundary(
            double minX, double maxX, double minY, double maxY,
            SheetFrameBounds sheet,
            out bool intersectsSheet, out bool isPartiallyOutside)
        {
            if (sheet == null || !sheet.IsValid)
            {
                intersectsSheet = true;
                isPartiallyOutside = false;
                return;
            }

            EvaluateTableRectBoundary(
                minX, maxX, minY, maxY,
                sheet.MinX, sheet.MinY, sheet.MaxX, sheet.MaxY,
                out intersectsSheet, out isPartiallyOutside);
        }

        internal static bool TablesOverlapSignificantly(
            double aMinX, double aMinY, double aMaxX, double aMaxY,
            double bMinX, double bMinY, double bMaxX, double bMaxY,
            double minOverlapMeters = 0.001)
        {
            double overlapW = Math.Min(aMaxX, bMaxX) - Math.Max(aMinX, bMinX);
            double overlapH = Math.Min(aMaxY, bMaxY) - Math.Max(aMinY, bMinY);
            return overlapW > minOverlapMeters && overlapH > minOverlapMeters;
        }

        internal static string DescribeSheetOverflow(
            double minX, double maxX, double minY, double maxY,
            double sheetMinX, double sheetMinY, double sheetMaxX, double sheetMaxY)
        {
            List<string> edges = new List<string>();
            if (minX < sheetMinX - DrawingFrameEpsilon)
                edges.Add("trái " + ((sheetMinX - minX) * 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "mm");
            if (maxX > sheetMaxX + DrawingFrameEpsilon)
                edges.Add("phải " + ((maxX - sheetMaxX) * 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "mm");
            if (minY < sheetMinY - DrawingFrameEpsilon)
                edges.Add("dưới " + ((sheetMinY - minY) * 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "mm");
            if (maxY > sheetMaxY + DrawingFrameEpsilon)
                edges.Add("trên " + ((maxY - sheetMaxY) * 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "mm");
            return edges.Count > 0 ? string.Join(", ", edges) : "";
        }

        private static string GetTableCombinedNormalizedText(TableDiagnosticInfo table)
        {
            if (table == null || table.Cells == null)
                return "";

            StringBuilder sb = new StringBuilder();
            foreach (TableCellDiagnosticInfo c in table.Cells)
            {
                if (c == null)
                    continue;
                string txt = CleanTableCellText(c.DisplayedText);
                if (!string.IsNullOrWhiteSpace(txt))
                    sb.Append(' ').Append(txt);
            }
            return NormalizeText(sb.ToString());
        }

        private static bool IsStandardDrawingTable(TableDiagnosticInfo table)
        {
            string norm = GetTableCombinedNormalizedText(table);
            if (string.IsNullOrWhiteSpace(norm))
                return false;

            return norm.Contains("合番") ||
                   norm.Contains("部品番号") ||
                   norm.Contains("承認") ||
                   norm.Contains("検品") ||
                   ((norm.Contains("重量") || norm.Contains("数量")) && table.RowCount >= 2 && table.ColumnCount >= 2);
        }

        private static string GetFriendlyTableLabel(TableDiagnosticInfo table)
        {
            if (table == null)
                return "Bảng";

            string norm = GetTableCombinedNormalizedText(table);
            if (norm.Contains("合番") || (norm.Contains("重量") && norm.Contains("数量")))
                return "Bảng 合番 / 重量 / 数量";
            if (norm.Contains("部品番号"))
                return "Bảng 部品番号 / 数量";
            if (norm.Contains("承認") || norm.Contains("検品"))
                return "Bảng 承認者 / 検品者";
            if (!string.IsNullOrWhiteSpace(table.Name))
                return "Bảng " + table.Name.Trim();
            return "Bảng Drawing";
        }

        private static void AddPartTableBoundaryChecks(
            DrawingCheckItemResult itemResult,
            List<TableDiagnosticInfo> insideTables,
            List<TableDiagnosticInfo> outsideSheetTables,
            SheetFrameBounds frameBounds)
        {
            if (itemResult == null || frameBounds == null || !frameBounds.IsValid)
                return;

            double sheetW = frameBounds.MaxX - frameBounds.MinX;
            double sheetH = frameBounds.MaxY - frameBounds.MinY;
            string sheetSizeText = $"{sheetW * 1000.0:0}×{sheetH * 1000.0:0}mm";

            if (insideTables != null)
            {
                foreach (TableDiagnosticInfo t in insideTables)
                {
                    if (t == null || !t.IsPartiallyOutsideSheet)
                        continue;

                    string label = GetFriendlyTableLabel(t);
                    string overflowDesc = t.HasFootprint
                        ? DescribeSheetOverflow(t.MinX, t.MaxX, t.MinY, t.MaxY, frameBounds.MinX, frameBounds.MinY, frameBounds.MaxX, frameBounds.MaxY)
                        : "";
                    string fieldName = string.IsNullOrWhiteSpace(label) ? "表枠外" : $"表枠外 [{label}]";
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = fieldName,
                        DrawingValue = $"Tràn khỏi mép khung ({(string.IsNullOrWhiteSpace(overflowDesc) ? "ngoài khổ giấy" : overflowDesc)})",
                        BomValue = $"Trong khổ giấy {sheetSizeText}",
                        Source = "DRAWING_TABLE_OUTSIDE_SHEET",
                        Status = DrawingBomCheckStatus.NG,
                        HasDrawingLocation = t.HasPosition,
                        DrawingX = t.X,
                        DrawingY = t.Y,
                        DrawingViewName = t.ViewName ?? "",
                        Message =
                            $"{label} bị tràn một phần ra ngoài phạm vi khung bản vẽ ({sheetSizeText}): {overflowDesc}. " +
                            "Cần kéo bảng vào hoàn toàn trong khung bản vẽ."
                    });
                }
            }

            if (outsideSheetTables != null)
            {
                foreach (TableDiagnosticInfo t in outsideSheetTables)
                {
                    if (t == null || !IsStandardDrawingTable(t))
                        continue;

                    string label = GetFriendlyTableLabel(t);
                    string posText = $"X={t.X * 1000.0:0.0}mm, Y={t.Y * 1000.0:0.0}mm";
                    itemResult.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = $"表枠外 [{label}]",
                        DrawingValue = $"Ngoài khung bản vẽ ({posText})",
                        BomValue = $"Trong khổ giấy {sheetSizeText}",
                        Source = "DRAWING_TABLE_OUTSIDE_SHEET",
                        Status = DrawingBomCheckStatus.NG,
                        HasDrawingLocation = t.HasPosition,
                        DrawingX = t.X,
                        DrawingY = t.Y,
                        DrawingViewName = t.ViewName ?? "",
                        Message =
                            $"{label} đang nằm hoàn toàn ngoài khung bản vẽ tại ({posText}; khổ giấy {sheetSizeText}). " +
                            "Cần đưa bảng vào trong khung bản vẽ."
                    });
                }
            }
        }

        private static void PopulateTableCells(
            ITableAnnotation table,
            TableDiagnosticInfo tableInfo,
            int rowCount,
            int colCount,
            double tableX,
            double tableY)
        {
            for (int r = 0; r < rowCount; r++)
            {
                for (int c = 0; c < colCount; c++)
                {
                    // Drawing evidence must come from the cell display, independently
                    // of the model property used for the expected value.
                    string apiDisplayedText = "";
                    string apiDisplayedTextWithHidden = "";
                    string rawText = "";
                    bool rawReadSucceeded = false;
                    try { apiDisplayedText = table.get_DisplayedText2(r, c, false) ?? ""; } catch { }
                    try { apiDisplayedTextWithHidden = table.get_DisplayedText2(r, c, true) ?? ""; } catch { }
                    try { rawText = table.get_Text(r, c) ?? ""; rawReadSucceeded = true; } catch { }

                    string valueSource;
                    string displayText = SelectDrawingTableText(
                        apiDisplayedText, apiDisplayedTextWithHidden, rawText, out valueSource);
                    if (valueSource == "DRAWING_DISPLAY_UNAVAILABLE")
                    {
                        // Older display accessor is a separate drawing-side fallback.
                        string legacyDisplay = "";
                        try { legacyDisplay = table.get_DisplayedText(r, c) ?? ""; } catch { }
                        if (!string.IsNullOrWhiteSpace(legacyDisplay)
                            && !ContainsTablePropertyExpression(legacyDisplay))
                        {
                            displayText = legacyDisplay;
                            valueSource = "DISPLAYED_TEXT_LEGACY";
                        }
                    }

                    // Không suy diễn vị trí cell từ table anchor.
                    // AnchorType của SolidWorks có thể là TopLeft/TopRight/BottomLeft/BottomRight;
                    // phép cộng/trừ width/height cũ làm sai tọa độ và loại nhầm toàn bộ table.
                    // Dùng anchor làm vị trí navigation ổn định cho mọi cell.
                    tableInfo.Cells.Add(new TableCellDiagnosticInfo
                    {
                        Row = r,
                        Column = c,
                        DisplayedText = displayText,
                        ApiDisplayedText = apiDisplayedText,
                        ApiDisplayedTextWithHidden = apiDisplayedTextWithHidden,
                        RawText = rawText,
                        RawTextReadSucceeded = rawReadSucceeded,
                        ValueSource = valueSource,
                        X = tableX,
                        Y = tableY
                    });
                }
            }
        }

        private TableDiagnosticInfo ExtractTableInfo(
            ITableAnnotation table,
            string viewName,
            string sheetName,
            int index,
            ModelDoc2 drawingModel,
            SheetFrameBounds frameBounds,
            List<TableDiagnosticInfo> outsideSheetTables = null)
        {
            if (table == null)
                return null;

            try
            {
                Annotation ann = table.GetAnnotation() as Annotation;
                string annName = ann != null ? (ann.GetName() ?? "") : "";
                int rowCount = table.RowCount;
                int colCount = table.ColumnCount;

                double tableX = 0.0;
                double tableY = 0.0;
                bool tableHasPosition = false;

                try
                {
                    object posObj = ann != null ? ann.GetPosition() : null;
                    double[] pos = posObj as double[];

                    if (pos != null && pos.Length >= 2)
                    {
                        tableX = pos[0];
                        tableY = pos[1];
                        tableHasPosition = true;
                    }
                }
                catch
                {
                }

                bool isSplitTable = false;
                try
                {
                    int splitIdx = 0, splitCount = 0, splitStart = 0, splitEnd = 0;
                    int splitStatus = table.GetSplitInformation(ref splitIdx, ref splitCount, ref splitStart, ref splitEnd);
                    isSplitTable = splitStatus != (int)swTableSplitDirection_e.swTableSplit_None || splitCount > 1;
                }
                catch { }

                int totalRowCount = rowCount;
                try
                {
                    int trc = table.TotalRowCount;
                    if (trc > totalRowCount)
                        totalRowCount = trc;
                }
                catch { }

                List<int> hiddenRowIndices = new List<int>();
                if (totalRowCount > 0 && totalRowCount <= 500)
                {
                    for (int r = 0; r < totalRowCount; r++)
                    {
                        try
                        {
                            if (table.get_RowHidden(r))
                                hiddenRowIndices.Add(r);
                        }
                        catch { }
                    }
                }
                int hiddenRowCount = Math.Max(hiddenRowIndices.Count, Math.Max(0, totalRowCount - rowCount));

                double minX = 0.0, maxX = 0.0, minY = 0.0, maxY = 0.0;
                bool hasFootprint = false;
                string footprintDetails = "";
                if (tableHasPosition)
                {
                    hasFootprint = ComputeTableFootprintRect(
                        table, tableX, tableY, rowCount, colCount,
                        out minX, out maxX, out minY, out maxY, out footprintDetails);
                }

                bool isPartiallyOutside = false;

                // IMPORTANT — FRAME FILTER FOR TABLES:
                // Annotation.GetPosition() là ANCHOR của bảng, không bảo đảm là góc trái-trên.
                // Kiểm tra phạm vi Sheet bằng hình chữ nhật thực tế của bảng (footprint) khi đọc được,
                // giữ bảng đang cắt một phần vào khung để parser đọc và báo lỗi tràn khung rõ ràng.
                if (frameBounds != null && frameBounds.IsValid)
                {
                    if (tableHasPosition)
                    {
                        bool tableAnchorInside =
                            frameBounds.Contains(tableX, tableY);

                        bool intersectsSheet = tableAnchorInside;
                        if (hasFootprint)
                        {
                            EvaluateTableSheetBoundary(
                                minX, maxX, minY, maxY,
                                frameBounds,
                                out intersectsSheet,
                                out isPartiallyOutside);
                        }

                        LogDebug(
                            $"[TABLE FRAME] table={index} " +
                            $"anchorX={tableX:F6} anchorY={tableY:F6} " +
                            $"anchorInside={tableAnchorInside} intersects={intersectsSheet} partial={isPartiallyOutside} " +
                            $"split={isSplitTable} hiddenRows={hiddenRowCount} totalRows={totalRowCount} rows={rowCount} cols={colCount} {footprintDetails}");

                        if (!intersectsSheet)
                        {
                            LogDebug(
                                $"[TABLE FRAME FILTER] table={index} " +
                                "SKIP_TABLE reason=FOOTPRINT_OUTSIDE_SHEET");
                            if (outsideSheetTables != null && rowCount >= 1 && colCount >= 1)
                            {
                                var outsideInfo = new TableDiagnosticInfo
                                {
                                    Index = index,
                                    Name = annName,
                                    ViewName = viewName,
                                    SheetName = sheetName,
                                    RowCount = rowCount,
                                    ColumnCount = colCount,
                                    HasPosition = tableHasPosition,
                                    X = tableX,
                                    Y = tableY,
                                    HasFootprint = hasFootprint,
                                    MinX = minX,
                                    MaxX = maxX,
                                    MinY = minY,
                                    MaxY = maxY,
                                    IsOutsideSheet = true,
                                    IsPartiallyOutsideSheet = false,
                                    IsSplitTable = isSplitTable,
                                    HiddenRowCount = hiddenRowCount
                                };
                                outsideInfo.HiddenRowIndices.AddRange(hiddenRowIndices);
                                PopulateTableCells(table, outsideInfo, rowCount, colCount, tableX, tableY);
                                outsideSheetTables.Add(outsideInfo);
                            }
                            return null;
                        }

                        if (!tableAnchorInside)
                        {
                            LogDebug(
                                $"[TABLE FRAME RECOVER] table={index} " +
                                "anchor outside but table footprint intersects sheet");
                        }
                    }
                    else
                    {
                        // Không có position thì không được tự loại bảng, tránh false NG.
                        LogDebug(
                            $"[TABLE FRAME WARNING] table={index} " +
                            "không đọc được anchor; giữ bảng để tránh false NG.");
                    }
                }

                TableDiagnosticInfo tableInfo = new TableDiagnosticInfo
                {
                    Index = index,
                    Name = annName,
                    ViewName = viewName,
                    SheetName = sheetName,
                    RowCount = rowCount,
                    ColumnCount = colCount,
                    HasPosition = tableHasPosition,
                    X = tableX,
                    Y = tableY,
                    HasFootprint = hasFootprint,
                    MinX = minX,
                    MaxX = maxX,
                    MinY = minY,
                    MaxY = maxY,
                    IsOutsideSheet = false,
                    IsPartiallyOutsideSheet = isPartiallyOutside,
                    IsSplitTable = isSplitTable,
                    HiddenRowCount = hiddenRowCount
                };
                tableInfo.HiddenRowIndices.AddRange(hiddenRowIndices);

                PopulateTableCells(table, tableInfo, rowCount, colCount, tableX, tableY);

                if (frameBounds != null && frameBounds.IsValid)
                {
                    LogDebug(
                        $"[TABLE FRAME RESULT] table={index} " +
                        $"keptCells={tableInfo.Cells.Count} " +
                        $"anchorX={tableX:F6} anchorY={tableY:F6}");
                }

                if (strictHiddenBatch)
                    ProbeExportedGobanTableText(table, tableInfo);

                return tableInfo;
            }
            catch
            {
                return null;
            }
        }

        // A/B diagnostic ONLY. Save the Drawing's *own* table to a temporary
        // text file to check whether SOLIDWORKS exposes its rendered cell text
        // through a second API while the Drawing is invisible. This does not
        // read custom properties and NEVER sets a value or status.
        private void ProbeExportedGobanTableText(
            ITableAnnotation table, TableDiagnosticInfo info)
        {
            if (gobanTableExportProbeDone || table == null || info == null)
                return;

            bool hasUnresolvedGobanCell = false;
            foreach (TableCellDiagnosticInfo label in info.Cells)
            {
                if (label == null ||
                    !string.Equals(CleanTableCellText(label.DisplayedText),
                        "合番", StringComparison.Ordinal))
                    continue;
                TableCellDiagnosticInfo value =
                    FindTableCell(info, label.Row, label.Column + 1);
                if (value == null || !string.IsNullOrWhiteSpace(value.DisplayedText))
                    continue;
                string raw = value.RawText ?? "";
                if (Regex.IsMatch(raw,
                    @"^\s*\$PRPSHEET\s*:\s*[""“”]?合番[""“”]?\s*$",
                    RegexOptions.IgnoreCase))
                {
                    hasUnresolvedGobanCell = true;
                    break;
                }
            }
            if (!hasUnresolvedGobanCell)
                return;

            // Exactly one table probe, even if the COM export fails. The probe
            // is intentionally not invoked for every Drawing in a 12-row batch.
            gobanTableExportProbeDone = true;
            string tempFile = Path.Combine(Path.GetTempPath(),
                "TAI_GOBAN_TABLE_PROBE_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                bool exported = table.SaveAsText2(tempFile, "\t", false);
                if (!exported || !File.Exists(tempFile))
                {
                    LogDebug("[GOBAN TABLE EXPORT PROBE] success=False fileCreated=" +
                        File.Exists(tempFile));
                    return;
                }

                // Limit log content and read effort; Japanese Windows commonly
                // writes Shift-JIS. Detect BOM when present.
                FileInfo fi = new FileInfo(tempFile);
                if (fi.Length > 1024 * 1024)
                {
                    LogDebug("[GOBAN TABLE EXPORT PROBE] skipped=TOO_LARGE");
                    return;
                }
                string exportedText;
                using (var reader = new StreamReader(tempFile,
                    Encoding.GetEncoding(932), true))
                    exportedText = reader.ReadToEnd();
                string normalized = exportedText.Replace("\r", "\\r")
                    .Replace("\n", "\\n").Replace("\t", " | ");
                if (normalized.Length > 400)
                    normalized = normalized.Substring(0, 400) + "...";
                LogDebug("[GOBAN TABLE EXPORT PROBE] success=True table=" +
                    info.Index + " bytes=" + fi.Length +
                    " formulaPresent=" +
                    (exportedText.IndexOf("$PRPSHEET",
                        StringComparison.OrdinalIgnoreCase) >= 0) +
                    " preview=\"" + normalized + "\"");
                LogDebug("[GOBAN TABLE EXPORT PROBE] status=DIAGNOSTIC_ONLY " +
                    "neverPromoteExportToDrawing=True");
            }
            catch (Exception ex)
            {
                LogDebug("[GOBAN TABLE EXPORT PROBE] ERROR " +
                    ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); }
                catch (Exception ex)
                {
                    LogDebug("[GOBAN TABLE EXPORT PROBE] TEMP_DELETE_FAILED " +
                        ex.GetType().Name);
                }
            }
        }

        private static bool IsNoteInsideFrame(
            NoteDiagnosticInfo info,
            SheetFrameBounds frameBounds)
        {
            if (info == null)
                return false;

            if (frameBounds == null || !frameBounds.IsValid)
                return true;

            if (!info.HasPosition)
                return false;

            return frameBounds.Contains(info.X, info.Y);
        }

        private static SheetFrameBounds ResolveSheetFrameBounds(Sheet sheet)
        {
            SheetFrameBounds bounds = new SheetFrameBounds();
            if (sheet == null)
                return bounds;

            double width = 0.0;
            double height = 0.0;

            try
            {
                double w = 0.0;
                double h = 0.0;
                ((ISheet)sheet).GetSize(ref w, ref h);

                if (w > 0.0 && h > 0.0)
                {
                    width = w;
                    height = h;
                    bounds.Source = "ISheet.GetSize";
                }
            }
            catch
            {
            }

            if (width <= 0.0 || height <= 0.0)
            {
                object propsObj = null;
                try
                {
                    dynamic dynSheet = sheet;
                    propsObj = dynSheet.GetProperties2();
                    bounds.Source = "ISheet.GetProperties2";
                }
                catch
                {
                    try
                    {
                        dynamic dynSheet = sheet;
                        propsObj = dynSheet.GetProperties();
                        bounds.Source = "ISheet.GetProperties";
                    }
                    catch
                    {
                        propsObj = null;
                    }
                }

                try
                {
                    if (propsObj is double[] d && d.Length >= 7)
                    {
                        width = d[5];
                        height = d[6];
                    }
                    else if (propsObj is object[] o && o.Length >= 7)
                    {
                        width = Convert.ToDouble(o[5], CultureInfo.InvariantCulture);
                        height = Convert.ToDouble(o[6], CultureInfo.InvariantCulture);
                    }
                }
                catch
                {
                    width = 0.0;
                    height = 0.0;
                }
            }

            if (width > 0.0 && height > 0.0)
            {
                bounds.IsValid = true;
                bounds.MinX = 0.0;
                bounds.MinY = 0.0;
                bounds.MaxX = width;
                bounds.MaxY = height;
            }

            return bounds;
        }

        private static void LogSheetFrameBounds(
            string sheetName,
            SheetFrameBounds bounds)
        {
            if (bounds != null && bounds.IsValid)
            {
                LogDebug(
                    $"[SHEET FRAME] sheet=\"{sheetName}\" " +
                    $"X=[{bounds.MinX:F6},{bounds.MaxX:F6}] " +
                    $"Y=[{bounds.MinY:F6},{bounds.MaxY:F6}] " +
                    $"source={bounds.Source}");
            }
            else
            {
                LogDebug(
                    $"[SHEET FRAME WARNING] sheet=\"{sheetName}\" " +
                    "không đọc được kích thước Sheet; frame filter được bỏ qua để tránh false NG.");
            }
        }

        private static string ResolveCurrentSheetName(
            DrawingDoc drawing,
            Sheet activeSheet)
        {
            string name = "";

            try
            {
                if (activeSheet != null)
                    name = (activeSheet.GetName() ?? "").Trim();
            }
            catch
            {
                name = "";
            }

            if (!string.IsNullOrWhiteSpace(name))
                return name;

            // Fallback 1: first Drawing View is normally the sheet view.
            try
            {
                SolidWorks.Interop.sldworks.View firstView =
                    drawing != null
                        ? drawing.GetFirstView() as SolidWorks.Interop.sldworks.View
                        : null;

                if (firstView != null)
                {
                    string viewName = (firstView.Name ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(viewName))
                        return viewName;
                }
            }
            catch
            {
            }

            // Fallback 2: DrawingDoc.GetSheetNames().
            try
            {
                object namesObj =
                    drawing != null
                        ? drawing.GetSheetNames()
                        : null;

                Array names = namesObj as Array;

                if (names != null && names.Length > 0)
                {
                    string first =
                        Convert.ToString(
                            names.GetValue(0) ?? "")
                        .Trim();

                    if (!string.IsNullOrWhiteSpace(first))
                        return first;
                }
            }
            catch
            {
            }

            // Empty is intentional:
            // IsViewOnSheet() treats it as "scan all views".
            return "";
        }

        private static bool IsViewOnSheet(
            SolidWorks.Interop.sldworks.View view,
            string targetSheetName)
        {
            if (view == null)
                return false;

            // Important for silent-open Assembly Drawings:
            // SolidWorks can return a blank/space current-sheet name.
            // In that case never reject every view.
            if (string.IsNullOrWhiteSpace(targetSheetName))
                return true;

            string target = targetSheetName.Trim();

            try
            {
                if (view.Type ==
                    (int)swDrawingViewTypes_e.swDrawingSheet)
                {
                    return string.Equals(
                        (view.Name ?? "").Trim(),
                        target,
                        StringComparison.OrdinalIgnoreCase);
                }

                Sheet sheet = view.Sheet as Sheet;

                if (sheet != null)
                {
                    string viewSheetName =
                        (sheet.GetName() ?? "").Trim();

                    return string.Equals(
                        viewSheetName,
                        target,
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                // If SolidWorks cannot report ownership, do not discard
                // a potentially valid note/table.
                return true;
            }

            return true;
        }

        private static string NormalizeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";

            string s = text.Replace('\u3000', ' ').Trim();
            s = Regex.Replace(s, @"\s+", " ");
            return s;
        }

        /// <summary>
        /// 数量 nguồn chuẩn cho cả COMPONENT và UNIT:
        /// lấy trực tiếp từ đúng dòng DataGridView đã được SolidWorks BOM list ra.
        /// Ưu tiên nhận diện cột bằng HeaderText; fallback index 4 để tương thích
        /// layout grid hiện tại: [0]=select, [1]=部品番号, [2]=材質,
        /// [3]=板厚, [4]=数量, [5]=file name.
        /// </summary>
        private static string GetBomQuantityFromRow(DataGridViewRow row)
        {
            if (row == null)
                return "";

            try
            {
                DataGridView grid = row.DataGridView;
                if (grid != null)
                {
                    foreach (DataGridViewColumn column in grid.Columns)
                    {
                        if (column == null)
                            continue;

                        string header =
                            NormalizeText(column.HeaderText ?? "")
                            .Replace(" ", "")
                            .Trim();

                        if (string.Equals(header, "数量", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(header, "Qty", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(header, "QTY", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(header, "Quantity", StringComparison.OrdinalIgnoreCase))
                        {
                            return GetCellText(row, column.Index);
                        }
                    }
                }
            }
            catch
            {
            }

            // Fallback cho layout BOM grid hiện tại.
            if (row.Cells != null && row.Cells.Count > 4)
                return GetCellText(row, 4);

            return "";
        }

        private static bool IsBomQuantityPropertyName(string propertyName)
        {
            string n =
                NormalizeText(propertyName ?? "")
                .Replace(" ", "")
                .Trim();

            return string.Equals(n, "数量", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(n, "Qty", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(n, "QTY", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(n, "Quantity", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetCellText(DataGridViewRow row, int colIndex)
        {
            if (row == null || colIndex < 0 || colIndex >= row.Cells.Count)
                return "";

            return Convert.ToString(row.Cells[colIndex].Value ?? "").Trim();
        }

        #endregion

        #region Dialogs & Notifications

        private void ShowBatchSummaryDialog(DrawingBatchCheckResult result)
        {
            StringBuilder sb = new StringBuilder();

            if (result.Canceled)
            {
                sb.AppendLine("⚠️ CHECK DRAWING đã hủy.");
                sb.AppendLine();
                sb.AppendLine($"• Đã xử lý : {result.ProcessedCount} / {result.TotalSelected}");
                sb.AppendLine($"• OK        : {result.OkCount}");
                sb.AppendLine($"• NG        : {result.NgCount}");
                sb.AppendLine($"• Warning   : {result.WarningCount}");
                sb.AppendLine();
                sb.AppendLine("Excel chứa kết quả của các Drawing đã được xử lý.");
            }
            else
            {
                sb.AppendLine("=== CHECK DRAWING HOÀN TẤT ===");
                sb.AppendLine();
                sb.AppendLine($"• Tổng số chi tiết chọn : {result.TotalSelected}");
                sb.AppendLine($"• ✅ OK                 : {result.OkCount}");
                sb.AppendLine($"• ❌ NG                 : {result.NgCount}");
                sb.AppendLine($"• ⚠️ Warning            : {result.WarningCount}");
                sb.AppendLine();
                sb.AppendLine("📋 Kết quả đã sẵn sàng. Bấm 'Xuất Excel' trên bảng kết quả khi cần tạo báo cáo.");
            }

            MessageBoxIcon icon = result.NgCount > 0
                ? MessageBoxIcon.Warning
                : (result.WarningCount > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Information);

            MessageBox.Show(
                sb.ToString(),
                "CHECK DRAWING BOM",
                MessageBoxButtons.OK,
                icon);
        }

        private void NavigateThroughNgErrors(
            DrawingBatchCheckResult result)
        {
            if (result == null || swApp == null)
                return;

            List<NgNavigationTarget> targets =
                new List<NgNavigationTarget>();

            int totalNgFields = 0;

            foreach (DrawingCheckItemResult item in result.Items)
            {
                if (item == null ||
                    item.Status != DrawingBomCheckStatus.NG ||
                    string.IsNullOrWhiteSpace(item.DrawingPath))
                {
                    continue;
                }

                foreach (DrawingBomFieldResult field in item.Fields)
                {
                    if (field == null ||
                        field.Status != DrawingBomCheckStatus.NG)
                    {
                        continue;
                    }

                    totalNgFields++;

                    if (!field.HasDrawingLocation)
                        continue;

                    targets.Add(
                        new NgNavigationTarget
                        {
                            Item = item,
                            Field = field
                        });
                }
            }

            if (targets.Count == 0)
            {
                ShowWarning(
                    "Có kết quả NG nhưng không tìm thấy tọa độ Drawing để điều hướng.");
                return;
            }

            LogDebug(
                $"[NAVIGATE NG START] targets={targets.Count} " +
                $"totalNgFields={totalNgFields}");

            for (int i = 0; i < targets.Count; i++)
            {
                NgNavigationTarget target = targets[i];

                if (target == null ||
                    target.Item == null ||
                    target.Field == null)
                {
                    continue;
                }

                try { NavigateToDrawingField(target.Item.DrawingPath, target.Field); }
                catch (Exception ex)
                {
                    ShowWarning(ex.Message);
                    continue;
                }

                LogDebug(
                    $"[NAVIGATE NG INDEX] {i + 1}/{targets.Count} " +
                    $"drawing=\"{Path.GetFileName(target.Item.DrawingPath)}\" " +
                    $"field=\"{target.Field.FieldName}\"");

                if (i >= targets.Count - 1)
                {
                    MessageBox.Show(
                        BuildNgNavigationMessage(
                            target,
                            i + 1,
                            targets.Count,
                            false) +
                        "\n\nĐã xem hết lỗi NG có tọa độ.",
                        "CHECK DRAWING BOM - NG",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);

                    LogDebug(
                        $"[NAVIGATE NG COMPLETE] viewed={targets.Count}");
                    break;
                }

                DialogResult next = MessageBox.Show(
                    BuildNgNavigationMessage(
                        target,
                        i + 1,
                        targets.Count,
                        true),
                    "CHECK DRAWING BOM - NG",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (next != DialogResult.Yes)
                {
                    LogDebug(
                        $"[NAVIGATE NG STOP] viewed={i + 1}/{targets.Count}");
                    break;
                }
            }
        }

        private static string BuildNgNavigationMessage(
            NgNavigationTarget target,
            int currentIndex,
            int totalCount,
            bool askNext)
        {
            if (target == null ||
                target.Item == null ||
                target.Field == null)
            {
                return "";
            }

            DrawingBomFieldResult field = target.Field;

            StringBuilder sb = new StringBuilder();

            sb.AppendLine(
                $"Lỗi NG {currentIndex} / {totalCount}");
            sb.AppendLine();
            sb.AppendLine(
                $"Drawing : {Path.GetFileName(target.Item.DrawingPath)}");
            sb.AppendLine(
                $"Field   : {field.FieldName}");
            sb.AppendLine(
                $"Drawing : {field.DrawingValue}");
            sb.AppendLine(
                $"Assembly: {field.BomValue}");

            if (askNext)
            {
                sb.AppendLine();
                sb.Append("Mở lỗi NG tiếp theo?");
            }

            return sb.ToString();
        }

        internal SharedUnitMergeExecutionSummary ExecuteSharedUnitMerges(
            IList<SharedUnitMergeRequest> requests,
            DrawingBatchCheckResult batchResult)
        {
            return SharedUnitDrawingMerger.Execute(swApp, requests, batchResult);
        }

        internal DrawingAibanTableSnapshot ReadCurrentAibanTableSnapshot(
            string drawingPath,
            IList<SharedUnitMergeMember> bomUnitCatalog = null)
        {
            SharedUnitDrawingMerger.RefreshMissingOrStaleCatalogProperties(swApp, bomUnitCatalog);
            return SharedUnitDrawingMerger.ReadCurrentAibanRows(swApp, drawingPath);
        }

        internal DirectAibanTableEditOutcome ExecuteDirectAibanTableEdit(
            DirectAibanTableEditRequest request,
            DrawingBatchCheckResult batchResult)
        {
            return SharedUnitDrawingMerger.ExecuteDirectTableEdit(swApp, request, batchResult);
        }

        internal void OpenModelOrDrawingForInspection(string drawingPath, string assemblyPath)
        {
            if (!string.IsNullOrWhiteSpace(drawingPath) && File.Exists(drawingPath))
            {
                OpenDrawingForReview(drawingPath).ViewZoomtofit2();
                return;
            }

            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
                throw new FileNotFoundException("Không tìm thấy file bản vẽ hoặc Assembly để mở xem.");

            string fullAsmPath = Path.GetFullPath(assemblyPath);
            ModelDoc2 asmDoc = swApp.GetOpenDocumentByName(fullAsmPath) as ModelDoc2;
            if (asmDoc == null)
            {
                int errors = 0, warnings = 0;
                asmDoc = swApp.OpenDoc6(
                    fullAsmPath,
                    (int)swDocumentTypes_e.swDocASSEMBLY,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    "",
                    ref errors,
                    ref warnings) as ModelDoc2;
                if (asmDoc == null)
                    throw new InvalidOperationException("Không mở được Assembly (" + errors + ").");
            }

            int actErr = 0;
            swApp.ActivateDoc3(
                asmDoc.GetTitle(),
                false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                ref actErr);
            ModelDoc2 active = swApp.ActiveDoc as ModelDoc2;
            active?.ViewZoomtofit2();
        }

        internal ModelDoc2 OpenDrawingForReview(string drawingPath)
        {
            if (string.IsNullOrWhiteSpace(drawingPath) || !File.Exists(drawingPath))
                throw new FileNotFoundException("Không tìm thấy bản vẽ đã kiểm tra.");

            string fullPath = Path.GetFullPath(drawingPath);
            ModelDoc2 drawingModel = FindOpenDrawingByExactPath(fullPath);
            if (drawingModel == null)
            {
                int errors = 0, warnings = 0;
                drawingModel = swApp.OpenDoc6(fullPath, (int)swDocumentTypes_e.swDocDRAWING,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings) as ModelDoc2;
                if (drawingModel == null)
                    throw new InvalidOperationException("Không mở được bản vẽ. Mã lỗi " + errors + ".");
            }

            if (!CdExactPath(drawingModel.GetPathName(), fullPath))
                throw new InvalidOperationException("SOLIDWORKS trả về bản vẽ khác với tệp đã chọn.");

            int activationErrors = 0;
            swApp.ActivateDoc3(drawingModel.GetTitle(), false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationErrors);
            drawingModel = swApp.ActiveDoc as ModelDoc2;
            if (drawingModel == null || !CdExactPath(drawingModel.GetPathName(), fullPath))
                throw new InvalidOperationException("Không kích hoạt được đúng bản vẽ đã chọn.");

            if (drawingModel.IsOpenedViewOnly())
                throw new InvalidOperationException("Bản vẽ đang ở chế độ chỉ xem. Hãy mở lại bản vẽ để chỉnh sửa.");
            if (drawingModel.IsOpenedReadOnly() &&
                (!drawingModel.SetReadOnlyState(false) || drawingModel.IsOpenedReadOnly()))
                throw new InvalidOperationException("SOLIDWORKS chưa cấp quyền ghi cho bản vẽ. Kiểm tra quyền tệp và phiên đang mở tệp.");

            return drawingModel;
        }

        internal void NavigateToDrawingField(
            string drawingPath,
            DrawingBomFieldResult field)
        {
            if (string.IsNullOrWhiteSpace(drawingPath) ||
                field == null)
            {
                return;
            }

            ModelDoc2 drawingModel = OpenDrawingForReview(drawingPath);

            try
            {
                drawingModel.ClearSelection2(true);

                DrawingDoc drawDoc = drawingModel as DrawingDoc;
                SolidWorks.Interop.sldworks.View targetView = null;
                Annotation selectedAnnotation = null;
                bool selected = false;

                bool isFlatSideCheck = string.Equals(field.Source, "DRAWING_FLAT_SIDE", StringComparison.OrdinalIgnoreCase) ||
                                       (field.FieldName != null && (field.FieldName.Contains("表/ウラ") || field.FieldName.Contains("展開")));

                bool isGobanCheck = (field.FieldName != null && field.FieldName.Contains("合番")) ||
                                    (field.Source != null && field.Source.Contains("合番"));

                // =========================================================================
                // CASE 1: KIỂM TRA 表/ウラ ↔ 展開 (VIEW 展開 & STAMP 表/ウラ)
                // =========================================================================
                if (isFlatSideCheck && drawDoc != null)
                {
                    // 1a. Tìm View 展開 theo DrawingViewName (linh hoạt font nửa/toàn giác) hoặc theo IsFlatDrawingView
                    SolidWorks.Interop.sldworks.View v = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                    while (v != null)
                    {
                        if (v.Type != (int)swDrawingViewTypes_e.swDrawingSheet)
                        {
                            if (!string.IsNullOrWhiteSpace(field.DrawingViewName) && IsMatchingViewName(v.Name, field.DrawingViewName))
                            {
                                targetView = v;
                                break;
                            }
                        }
                        v = v.GetNextView() as SolidWorks.Interop.sldworks.View;
                    }

                    if (targetView == null)
                    {
                        v = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                        while (v != null)
                        {
                            if (v.Type != (int)swDrawingViewTypes_e.swDrawingSheet && UraOmoteChecker.IsFlatDrawingView(v))
                            {
                                targetView = v;
                                break;
                            }
                            v = v.GetNextView() as SolidWorks.Interop.sldworks.View;
                        }
                    }

                    // 1b. Kích hoạt Sheet và View 展開
                    if (targetView != null)
                    {
                        try
                        {
                            SolidWorks.Interop.sldworks.Sheet s = targetView.Sheet as SolidWorks.Interop.sldworks.Sheet;
                            if (s != null) drawDoc.ActivateSheet(s.GetName());
                        }
                        catch { }
                        try { drawDoc.ActivateView(targetView.GetName2()); } catch { }
                    }

                    // 1c. Tìm và chọn Note hoặc Sketch Block "表" / "ウラ"
                    if (targetView != null)
                    {
                        // Quét notes trên view
                        try
                        {
                            Note n = targetView.GetFirstNote() as Note;
                            while (n != null)
                            {
                                string t = n.GetText() ?? "";
                                if (NormalizeFlatSideMarker(t) != "" || t.Contains("ウラ") || t.Contains("ｳﾗ") || t.Contains("表"))
                                {
                                    selectedAnnotation = n.GetAnnotation() as Annotation;
                                    if (selectedAnnotation != null)
                                    {
                                        try { selected = selectedAnnotation.Select3(false, null); } catch { }
                                        break;
                                    }
                                }
                                n = n.GetNext() as Note;
                            }
                        }
                        catch { }

                        // Quét block instances trên view
                        if (!selected)
                        {
                            try
                            {
                                Sketch sk = targetView.GetSketch() as Sketch;
                                Array blockInsts = sk?.GetSketchBlockInstances() as Array;
                                if (blockInsts != null)
                                {
                                    foreach (object bObj in blockInsts)
                                    {
                                        SketchBlockInstance bi = bObj as SketchBlockInstance;
                                        if (bi == null) continue;
                                        Array bNotes = bi.Definition?.GetNotes() as Array;
                                        if (bNotes != null)
                                        {
                                            foreach (object bnObj in bNotes)
                                            {
                                                Note bn = bnObj as Note;
                                                string t = bn?.GetText() ?? "";
                                                if (NormalizeFlatSideMarker(t) != "" || t.Contains("ウラ") || t.Contains("ｳﾗ") || t.Contains("表"))
                                                {
                                                    try { selected = drawingModel.Extension.SelectByID2(bi.Name, "SKETCHBLOCKINSTANCE", 0, 0, 0, false, 0, null, 0); } catch { }
                                                    if (!selected)
                                                    {
                                                        try { (bi as dynamic).Select4(false, null); selected = true; } catch { }
                                                    }
                                                    break;
                                                }
                                            }
                                        }
                                        if (selected) break;
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    // Quét toàn bộ sheet nếu chưa chọn được
                    if (!selected)
                    {
                        try
                        {
                            SolidWorks.Interop.sldworks.View scanV = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                            while (scanV != null && !selected)
                            {
                                Note n = scanV.GetFirstNote() as Note;
                                while (n != null)
                                {
                                    string t = n.GetText() ?? "";
                                    if (NormalizeFlatSideMarker(t) != "" || t.Contains("ウラ") || t.Contains("ｳﾗ") || t.Contains("表"))
                                    {
                                        selectedAnnotation = n.GetAnnotation() as Annotation;
                                        if (selectedAnnotation != null)
                                        {
                                            try { selected = selectedAnnotation.Select3(false, null); } catch { }
                                            break;
                                        }
                                    }
                                    n = n.GetNext() as Note;
                                }
                                scanV = scanV.GetNextView() as SolidWorks.Interop.sldworks.View;
                            }
                        }
                        catch { }
                    }

                    // 1d. Zoom bao trọn View 展開 với margin 15%
                    if (targetView != null)
                    {
                        try
                        {
                            double[] outline = targetView.GetOutline() as double[];
                            if (outline != null && outline.Length >= 4)
                            {
                                double spanX = outline[2] - outline[0];
                                double spanY = outline[3] - outline[1];
                                double marginX = Math.Max(spanX * 0.15, 0.035);
                                double marginY = Math.Max(spanY * 0.15, 0.035);
                                drawingModel.ViewZoomTo2(
                                    outline[0] - marginX, outline[1] - marginY, 0,
                                    outline[2] + marginX, outline[3] + marginY, 0);
                            }
                            else
                            {
                                drawingModel.ViewZoomtofit2();
                            }
                        }
                        catch
                        {
                            try { drawingModel.ViewZoomtofit2(); } catch { }
                        }

                        LogDebug(
                            $"[NAVIGATE NG] field=\"{field.FieldName}\" " +
                            $"drawing=\"{Path.GetFileName(drawingPath)}\" " +
                            $"view=\"{targetView.GetName2()}\" selected={selected} (ZoomedToFlatPatternView)");
                        return;
                    }
                }

                // =========================================================================
                // CASE 2: KIỂM TRA BẢNG 合番 / 合番合計
                // =========================================================================
                if (isGobanCheck && drawDoc != null)
                {
                    TableAnnotation gobanTable = null;
                    SolidWorks.Interop.sldworks.View gobanView = null;
                    try
                    {
                        SolidWorks.Interop.sldworks.View scanV = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                        while (scanV != null && gobanTable == null)
                        {
                            object[] tables = scanV.GetTableAnnotations() as object[];
                            if (tables != null)
                            {
                                foreach (object tObj in tables)
                                {
                                    TableAnnotation ta = tObj as TableAnnotation;
                                    if (ta == null) continue;
                                    for (int r = 0; r < Math.Min(ta.RowCount, 6); r++)
                                    {
                                        for (int c = 0; c < ta.ColumnCount; c++)
                                        {
                                            string txt = ta.get_DisplayedText2(r, c, false) ?? "";
                                            if (txt.Contains("合番"))
                                            {
                                                gobanTable = ta;
                                                gobanView = scanV;
                                                break;
                                            }
                                        }
                                        if (gobanTable != null) break;
                                    }
                                    if (gobanTable != null) break;
                                }
                            }
                            scanV = scanV.GetNextView() as SolidWorks.Interop.sldworks.View;
                        }
                    }
                    catch { }

                    if (gobanTable != null)
                    {
                        if (gobanView != null)
                        {
                            try
                            {
                                SolidWorks.Interop.sldworks.Sheet s = gobanView.Sheet as SolidWorks.Interop.sldworks.Sheet;
                                if (s != null) drawDoc.ActivateSheet(s.GetName());
                            }
                            catch { }
                            try { drawDoc.ActivateView(gobanView.GetName2()); } catch { }
                        }

                        Annotation tblAnn = gobanTable.GetAnnotation() as Annotation;
                        if (tblAnn != null)
                        {
                            try { selected = tblAnn.Select3(false, null); } catch { }
                        }

                        double tblW = 0, tblH = 0;
                        try
                        {
                            for (int c = 0; c < gobanTable.ColumnCount; c++) tblW += gobanTable.GetColumnWidth(c);
                            for (int r = 0; r < gobanTable.RowCount; r++) tblH += gobanTable.GetRowHeight(r);
                        }
                        catch { }
                        if (tblW <= 0) tblW = 0.080;
                        if (tblH <= 0) tblH = 0.050;

                        double[] tblPos = tblAnn?.GetPosition() as double[];
                        if (tblPos != null && tblPos.Length >= 2)
                        {
                            double tX = tblPos[0];
                            double tY = tblPos[1];
                            double spanX = Math.Max(tblW * 0.75, 0.055);
                            double spanY = Math.Max(tblH * 0.75, 0.045);
                            try
                            {
                                drawingModel.ViewZoomTo2(
                                    tX - spanX, tY - spanY, 0,
                                    tX + spanX, tY + spanY, 0);
                            }
                            catch
                            {
                                if (selected) try { drawingModel.ViewZoomToSelection(); } catch { }
                            }
                        }
                        else if (selected)
                        {
                            try { drawingModel.ViewZoomToSelection(); } catch { }
                        }

                        LogDebug(
                            $"[NAVIGATE NG] field=\"{field.FieldName}\" " +
                            $"drawing=\"{Path.GetFileName(drawingPath)}\" " +
                            $"table=\"{tblAnn?.GetName()}\" selected={selected} (ZoomedToGobanTable)");
                        return;
                    }

                    // Nếu không có bảng Goban, quét note "合番"
                    try
                    {
                        SolidWorks.Interop.sldworks.View scanV2 = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                        while (scanV2 != null && !selected)
                        {
                            Note n = scanV2.GetFirstNote() as Note;
                            while (n != null)
                            {
                                string t = n.GetText() ?? "";
                                if (t.Contains("合番"))
                                {
                                    selectedAnnotation = n.GetAnnotation() as Annotation;
                                    if (selectedAnnotation != null)
                                    {
                                        try { selected = selectedAnnotation.Select3(false, null); } catch { }
                                        double[] pos = selectedAnnotation.GetPosition() as double[];
                                        if (pos != null && pos.Length >= 2)
                                        {
                                            try
                                            {
                                                drawingModel.ViewZoomTo2(
                                                    pos[0] - 0.050, pos[1] - 0.035, 0,
                                                    pos[0] + 0.050, pos[1] + 0.035, 0);
                                            }
                                            catch
                                            {
                                                if (selected) try { drawingModel.ViewZoomToSelection(); } catch { }
                                            }
                                        }
                                        break;
                                    }
                                }
                                n = n.GetNext() as Note;
                            }
                            scanV2 = scanV2.GetNextView() as SolidWorks.Interop.sldworks.View;
                        }
                    }
                    catch { }

                    if (selected)
                    {
                        LogDebug(
                            $"[NAVIGATE NG] field=\"{field.FieldName}\" " +
                            $"drawing=\"{Path.GetFileName(drawingPath)}\" " +
                            $"selected={selected} (ZoomedToGobanNote)");
                        return;
                    }
                }

                // =========================================================================
                // CASE 3: CÁC TRƯỜNG KHUNG TÊN (部品番号, 板厚, 数量, 材質, W, L, ...)
                // =========================================================================
                double targetX = field.DrawingX;
                double targetY = field.DrawingY;
                bool hasTargetCoord = field.HasDrawingLocation && (Math.Abs(targetX) > 1e-5 || Math.Abs(targetY) > 1e-5);

                // Fallback tìm note mang nhãn field trong khung tên nếu chưa có tọa độ trực tiếp
                if (!hasTargetCoord && drawDoc != null)
                {
                    string labelNameToFind = null;
                    if (field.FieldName != null)
                    {
                        if (field.FieldName.Contains("板厚")) labelNameToFind = "板厚";
                        else if (field.FieldName.Contains("部品番号")) labelNameToFind = "部品番号";
                        else if (field.FieldName.Contains("数量")) labelNameToFind = "数量";
                        else if (field.FieldName.Contains("材質")) labelNameToFind = "材質";
                        else if (field.FieldName.Contains("品名")) labelNameToFind = "品名";
                        else if (field.FieldName.Contains("現場名")) labelNameToFind = "現場名";
                        else if (field.FieldName.Contains("工事番号")) labelNameToFind = "工事番号";
                        else if (field.FieldName.Contains("手配番号")) labelNameToFind = "手配番号";
                        else if (field.FieldName.Contains("仕上げ")) labelNameToFind = "仕上げ";
                    }

                    if (labelNameToFind != null)
                    {
                        try
                        {
                            SolidWorks.Interop.sldworks.View v = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                            while (v != null && !hasTargetCoord)
                            {
                                Note n = v.GetFirstNote() as Note;
                                while (n != null)
                                {
                                    string txt = (n.GetText() ?? "").Trim();
                                    if (string.Equals(txt, labelNameToFind, StringComparison.OrdinalIgnoreCase) ||
                                        txt.IndexOf(labelNameToFind, StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        Annotation ann = n.GetAnnotation() as Annotation;
                                        if (ann != null)
                                        {
                                            double[] pos = ann.GetPosition() as double[];
                                            if (pos != null && pos.Length >= 2)
                                            {
                                                targetX = pos[0];
                                                targetY = pos[1];
                                                hasTargetCoord = true;
                                                selectedAnnotation = ann;
                                                break;
                                            }
                                        }
                                    }
                                    n = n.GetNext() as Note;
                                }
                                v = v.GetNextView() as SolidWorks.Interop.sldworks.View;
                            }
                        }
                        catch { }
                    }
                }

                // Tìm Annotation chính xác theo tọa độ trong bán kính an toàn tối đa 40mm
                if (selectedAnnotation == null && hasTargetCoord && drawDoc != null)
                {
                    Annotation nearestAnn = null;
                    double nearestDist2 = 0.035 * 0.035; // Bán kính 35mm
                    Annotation textMatchAnn = null;
                    double textMatchDist2 = 0.040 * 0.040; // Bán kính 40mm nếu khớp giá trị
                    string expectedVal = (field.DrawingValue ?? "").Trim();
                    bool checkVal = !string.IsNullOrWhiteSpace(expectedVal) && expectedVal != "###" && expectedVal != "(Trống)" && expectedVal != "(Not Found)";

                    try
                    {
                        SolidWorks.Interop.sldworks.View v = drawDoc.GetFirstView() as SolidWorks.Interop.sldworks.View;
                        while (v != null)
                        {
                            Note n = v.GetFirstNote() as Note;
                            while (n != null)
                            {
                                Annotation ann = n.GetAnnotation() as Annotation;
                                if (ann != null)
                                {
                                    double[] pos = ann.GetPosition() as double[];
                                    if (pos != null && pos.Length >= 2)
                                    {
                                        double dx = pos[0] - targetX;
                                        double dy = pos[1] - targetY;
                                        double d2 = (dx * dx) + (dy * dy);
                                        string nText = (n.GetText() ?? "").Trim();

                                        if (checkVal && (string.Equals(nText, expectedVal, StringComparison.OrdinalIgnoreCase) ||
                                                         (expectedVal.Length > 2 && nText.IndexOf(expectedVal, StringComparison.OrdinalIgnoreCase) >= 0)))
                                        {
                                            if (d2 < textMatchDist2)
                                            {
                                                textMatchDist2 = d2;
                                                textMatchAnn = ann;
                                            }
                                        }

                                        if (d2 < nearestDist2)
                                        {
                                            nearestDist2 = d2;
                                            nearestAnn = ann;
                                        }
                                    }
                                }
                                n = n.GetNext() as Note;
                            }
                            v = v.GetNextView() as SolidWorks.Interop.sldworks.View;
                        }
                    }
                    catch { }

                    selectedAnnotation = textMatchAnn ?? nearestAnn;
                }

                // Chọn Annotation (Select3)
                if (selectedAnnotation != null)
                {
                    try { selected = selectedAnnotation.Select3(false, null); }
                    catch { selected = false; }
                }

                // Fallback Sheet-format title-block notes nếu chưa select
                bool enteredSheetFormat = false;
                if (!selected && hasTargetCoord &&
                    (string.Equals(field.Source, "ASSEMBLY_TITLEBLOCK_NO", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(field.Source, "ASSEMBLY_DRAWING_TYPE_LABEL", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(field.Source, "MANUAL_OR_STATIC", StringComparison.OrdinalIgnoreCase)))
                {
                    if (drawDoc != null)
                    {
                        try
                        {
                            drawDoc.EditTemplate();
                            enteredSheetFormat = true;
                            drawingModel.ClearSelection2(true);
                            selectedAnnotation = FindNearestNoteAnnotationAllViews(drawDoc, drawingModel, targetX, targetY);
                            if (selectedAnnotation != null)
                            {
                                try { selected = selectedAnnotation.Select3(false, null); } catch { selected = false; }
                            }
                        }
                        catch { selected = false; }
                        finally
                        {
                            if (enteredSheetFormat)
                            {
                                try { drawDoc.EditSheet(); } catch { }
                            }
                        }
                    }
                }

                // Fallback chọn trực tiếp theo tọa độ targetX, targetY qua SelectByID2
                if (!selected && hasTargetCoord)
                {
                    try
                    {
                        selected = drawingModel.Extension.SelectByID2("", "NOTE", targetX, targetY, 0, false, 0, null, 0);
                        if (!selected) selected = drawingModel.Extension.SelectByID2("", "ANNOTATIONTABLES", targetX, targetY, 0, false, 0, null, 0);
                        if (!selected) selected = drawingModel.Extension.SelectByID2("", "SKETCHBLOCKINSTANCE", targetX, targetY, 0, false, 0, null, 0);
                        if (!selected) selected = drawingModel.Extension.SelectByID2("", "", targetX, targetY, 0, false, 0, null, 0);
                    }
                    catch { selected = false; }
                }

                // Thực hiện Zoom và Lia (Pan) chính xác khung tên
                if (hasTargetCoord)
                {
                    try
                    {
                        double halfW = 0.040; // 40mm
                        double halfH = 0.025; // 25mm
                        drawingModel.ViewZoomTo2(
                            targetX - halfW, targetY - halfH, 0,
                            targetX + halfW, targetY + halfH, 0);
                    }
                    catch
                    {
                        if (selected) try { drawingModel.ViewZoomToSelection(); } catch { }
                    }

                    LogDebug(
                        $"[NAVIGATE NG] field=\"{field.FieldName}\" " +
                        $"targetX={targetX:F6} targetY={targetY:F6} " +
                        $"drawing=\"{Path.GetFileName(drawingPath)}\" " +
                        $"source=\"{field.Source}\" selected={selected} (ZoomedToCoord)");
                }
                else if (selected)
                {
                    try { drawingModel.ViewZoomToSelection(); }
                    catch { try { drawingModel.ViewZoomtofit2(); } catch { } }

                    LogDebug(
                        $"[NAVIGATE NG] field=\"{field.FieldName}\" " +
                        $"drawing=\"{Path.GetFileName(drawingPath)}\" " +
                        $"source=\"{field.Source}\" selected=True (ZoomedToSelection)");
                }
                else
                {
                    try { drawingModel.ViewZoomtofit2(); } catch { }

                    LogDebug(
                        $"[NAVIGATE NG] field=\"{field.FieldName}\" " +
                        $"drawing=\"{Path.GetFileName(drawingPath)}\" " +
                        $"source=\"{field.Source}\" selected=False (ZoomFit)");
                }
            }
            catch (Exception ex)
            {
                LogDebug(
                    $"[NAVIGATE NG ERROR] {ex.Message}");
                throw;
            }
        }

        private static bool IsMatchingViewName(string name1, string name2)
        {
            if (string.IsNullOrWhiteSpace(name1) || string.IsNullOrWhiteSpace(name2))
                return false;
            if (string.Equals(name1.Trim(), name2.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
            try
            {
                string n1 = name1.Normalize(NormalizationForm.FormKC).Replace(" ", "");
                string n2 = name2.Normalize(NormalizationForm.FormKC).Replace(" ", "");
                if (string.Equals(n1, n2, StringComparison.OrdinalIgnoreCase))
                    return true;
                string d1 = Regex.Match(name1, @"\d+").Value;
                string d2 = Regex.Match(name2, @"\d+").Value;
                if (!string.IsNullOrEmpty(d1) && d1 == d2 &&
                    (n1.Contains("ビュー") || n1.Contains("ﾋﾞｭｰ") || n1.Contains("view")) &&
                    (n2.Contains("ビュー") || n2.Contains("ﾋﾞｭｰ") || n2.Contains("view")))
                {
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static Annotation FindNearestNoteAnnotationAllViews(
            DrawingDoc drawing,
            ModelDoc2 drawingModel,
            double targetX,
            double targetY)
        {
            Annotation best = null;
            double bestDistance2 = 0.040 * 0.040; // Giới hạn bán kính tối đa 40mm để không bắt nhầm note ở xa

            if (drawing != null)
            {
                try
                {
                    SolidWorks.Interop.sldworks.View view =
                        drawing.GetFirstView()
                        as SolidWorks.Interop.sldworks.View;

                    while (view != null)
                    {
                        try
                        {
                            Note note =
                                view.GetFirstNote()
                                as Note;

                            while (note != null)
                            {
                                try
                                {
                                    Annotation ann =
                                        note.GetAnnotation()
                                        as Annotation;

                                    if (ann != null)
                                    {
                                        object posObj =
                                            ann.GetPosition();

                                        double[] pos =
                                            posObj as double[];

                                        if (pos != null &&
                                            pos.Length >= 2)
                                        {
                                            double dx =
                                                pos[0] - targetX;

                                            double dy =
                                                pos[1] - targetY;

                                            double distance2 =
                                                (dx * dx) +
                                                (dy * dy);

                                            if (distance2 < bestDistance2)
                                            {
                                                bestDistance2 =
                                                    distance2;

                                                best = ann;
                                            }
                                        }
                                    }
                                }
                                catch
                                {
                                }

                                note =
                                    note.GetNext()
                                    as Note;
                            }
                        }
                        catch
                        {
                        }

                        view =
                            view.GetNextView()
                            as SolidWorks.Interop.sldworks.View;
                    }
                }
                catch
                {
                }
            }

            // Also include the document annotation chain because some
            // title-block notes are exposed only through this route.
            Annotation chainBest =
                FindNearestNoteAnnotation(
                    drawingModel,
                    targetX,
                    targetY);

            if (chainBest != null)
            {
                try
                {
                    double[] pos =
                        chainBest.GetPosition()
                        as double[];

                    if (pos != null &&
                        pos.Length >= 2)
                    {
                        double dx =
                            pos[0] - targetX;

                        double dy =
                            pos[1] - targetY;

                        double distance2 =
                            (dx * dx) +
                            (dy * dy);

                        if (distance2 < bestDistance2)
                        {
                            best = chainBest;
                        }
                    }
                }
                catch
                {
                }
            }

            return best;
        }

        private static Annotation FindNearestNoteAnnotation(
            ModelDoc2 drawingModel,
            double targetX,
            double targetY)
        {
            if (drawingModel == null)
                return null;

            Annotation best = null;
            double bestDistance2 = 0.040 * 0.040; // Giới hạn bán kính tối đa 40mm

            try
            {
                Annotation ann =
                    drawingModel.GetFirstAnnotation2()
                    as Annotation;

                while (ann != null)
                {
                    try
                    {
                        Note note =
                            ann.GetSpecificAnnotation()
                            as Note;

                        if (note != null)
                        {
                            object posObj =
                                ann.GetPosition();

                            double[] pos =
                                posObj as double[];

                            if (pos != null &&
                                pos.Length >= 2)
                            {
                                double dx =
                                    pos[0] - targetX;

                                double dy =
                                    pos[1] - targetY;

                                double distance2 =
                                    (dx * dx) +
                                    (dy * dy);

                                if (distance2 < bestDistance2)
                                {
                                    bestDistance2 =
                                        distance2;

                                    best = ann;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }

                    ann =
                        ann.GetNext3()
                        as Annotation;
                }
            }
            catch
            {
            }

            return best;
        }

        private static Annotation FindNearestTableAnnotation(
            DrawingDoc drawing,
            double targetX,
            double targetY)
        {
            if (drawing == null)
                return null;

            Annotation best = null;
            double bestDistance2 = double.MaxValue;

            try
            {
                SolidWorks.Interop.sldworks.View view =
                    drawing.GetFirstView()
                    as SolidWorks.Interop.sldworks.View;

                while (view != null)
                {
                    object[] tableObjects = null;

                    try
                    {
                        tableObjects =
                            view.GetTableAnnotations()
                            as object[];
                    }
                    catch
                    {
                    }

                    if (tableObjects != null)
                    {
                        foreach (object obj in tableObjects)
                        {
                            ITableAnnotation table =
                                obj as ITableAnnotation;

                            if (table == null)
                                continue;

                            Annotation ann = null;

                            try
                            {
                                ann =
                                    table.GetAnnotation()
                                    as Annotation;
                            }
                            catch
                            {
                            }

                            if (ann == null)
                                continue;

                            double distance2 =
                                GetNearestTableCellDistance2(
                                    table,
                                    ann,
                                    targetX,
                                    targetY);

                            if (distance2 < bestDistance2)
                            {
                                bestDistance2 =
                                    distance2;

                                best = ann;
                            }
                        }
                    }

                    view =
                        view.GetNextView()
                        as SolidWorks.Interop.sldworks.View;
                }
            }
            catch
            {
            }

            return best;
        }

        private static double GetNearestTableCellDistance2(
            ITableAnnotation table,
            Annotation ann,
            double targetX,
            double targetY)
        {
            double tableX = 0.0;
            double tableY = 0.0;

            try
            {
                object posObj =
                    ann.GetPosition();

                double[] pos =
                    posObj as double[];

                if (pos != null &&
                    pos.Length >= 2)
                {
                    tableX = pos[0];
                    tableY = pos[1];
                }
            }
            catch
            {
            }

            double bestDistance2 =
                ((tableX - targetX) *
                 (tableX - targetX)) +
                ((tableY - targetY) *
                 (tableY - targetY));

            try
            {
                dynamic dynTable = table;

                int rowCount =
                    table.RowCount;

                int columnCount =
                    table.ColumnCount;

                double yOffset = 0.0;

                for (int r = 0; r < rowCount; r++)
                {
                    double rowHeight =
                        Convert.ToDouble(
                            dynTable.GetRowHeight(r),
                            CultureInfo.InvariantCulture);

                    double xOffset = 0.0;

                    for (int c = 0; c < columnCount; c++)
                    {
                        double columnWidth =
                            Convert.ToDouble(
                                dynTable.GetColumnWidth(c),
                                CultureInfo.InvariantCulture);

                        double cellX =
                            tableX +
                            xOffset +
                            (columnWidth / 2.0);

                        double cellY =
                            tableY -
                            yOffset -
                            (rowHeight / 2.0);

                        double dx =
                            cellX - targetX;

                        double dy =
                            cellY - targetY;

                        double distance2 =
                            (dx * dx) +
                            (dy * dy);

                        if (distance2 < bestDistance2)
                        {
                            bestDistance2 =
                                distance2;
                        }

                        xOffset +=
                            columnWidth;
                    }

                    yOffset +=
                        rowHeight;
                }
            }
            catch
            {
            }

            return bestDistance2;
        }

        private static void LogDebug(string message)
        {
            Debug.WriteLine($"[CHECK DRAWING BOM] {message}");
        }

        private static void ShowWarning(string message)
        {
            LogDebug($"[WARNING] {message}");
            MessageBox.Show(
                message,
                "CHECK DRAWING",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        #endregion

        #region Internal Scan Models

        private sealed class NoteDiagnosticInfo
        {
            public int Index { get; set; }
            public string Name { get; set; }
            public string ViewName { get; set; }
            public string SheetName { get; set; }
            public string Type { get; set; }
            public string DisplayedText { get; set; }
            public string RawText { get; set; }
            public string Source { get; set; }
            public bool HasPosition { get; set; }
            public bool IsHidden { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
        }

        private sealed class TableDiagnosticInfo
        {
            public int Index { get; set; }
            public string Name { get; set; }
            public string ViewName { get; set; }
            public string SheetName { get; set; }
            public int RowCount { get; set; }
            public int ColumnCount { get; set; }
            public bool HasPosition { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
            public bool HasFootprint { get; set; }
            public double MinX { get; set; }
            public double MaxX { get; set; }
            public double MinY { get; set; }
            public double MaxY { get; set; }
            public bool IsOutsideSheet { get; set; }
            public bool IsPartiallyOutsideSheet { get; set; }
            public bool IsSplitTable { get; set; }
            public int HiddenRowCount { get; set; }
            public List<int> HiddenRowIndices { get; } = new List<int>();
            public List<TableCellDiagnosticInfo> Cells { get; } = new List<TableCellDiagnosticInfo>();
        }

        private sealed class TableCellDiagnosticInfo
        {
            public int Row { get; set; }
            public int Column { get; set; }

            // Effective value used by the checker.
            public string DisplayedText { get; set; }

            // Diagnostic values returned directly by the SOLIDWORKS table API.
            public string ApiDisplayedText { get; set; }
            public string ApiDisplayedTextWithHidden { get; set; }
            public string RawText { get; set; }
            public bool RawTextReadSucceeded { get; set; }
            public string ValueSource { get; set; }

            public double X { get; set; }
            public double Y { get; set; }
        }

        #endregion
    }
}
