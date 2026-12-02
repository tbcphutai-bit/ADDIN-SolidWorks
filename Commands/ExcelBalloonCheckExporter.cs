using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ADDIN.Commands
{
    /// <summary>
    /// Compact Excel exporter for CHECK BALLOON.
    ///
    /// Layout:
    /// 1) TỔNG HỢP:
    ///    - Tóm tắt kết quả theo từng UNIT
    ///    - KPI cards: Tổng Unit, Đạt (OK), Không đạt (NG), Cảnh báo (Warning)
    ///    - Đánh giá tổng thể của từng Unit
    ///
    /// 2) CHI TIẾT BALLOON:
    ///    - Gom nhóm từng Unit (Grouped blocks)
    ///    - Từng linh kiện: 部品番号, SL BOM, SL Balloon, Chênh lệch, Đánh giá (OK/NG), Drawing View, Ghi chú
    ///    - Bôi đỏ nổi bật các dòng NG thiếu balloon
    ///
    /// 3) BALLOON DANGLING:
    ///    - Danh sách balloon mất gốc (nếu có)
    /// </summary>
    internal static class ExcelBalloonCheckExporter
    {
        private const int XlCenter = -4108;
        private const int XlTop = -4160;
        private const int XlContinuous = 1;

        public static void Export(BalloonCheckResult result)
        {
            ExportReport(result, null, false);
        }

        public static void ExportToFile(BalloonCheckResult result, string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("Chưa có đường dẫn file Excel.", nameof(outputPath));

            string fullPath = Path.GetFullPath(outputPath);
            if (!string.Equals(Path.GetExtension(fullPath), ".xlsx", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("File báo cáo phải có đuôi .xlsx.", nameof(outputPath));

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            ExportReport(result, fullPath, true);
        }

        private static void ExportReport(BalloonCheckResult result, string outputPath, bool silent)
        {
            if (result == null || (result.UnitResults.Count == 0 && result.ErrorRows.Count == 0 && result.DanglingRows.Count == 0))
            {
                if (!silent)
                {
                    MessageBox.Show("Không có dữ liệu để xuất Excel.", "CHECK BALLOON — XUẤT EXCEL",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }

            dynamic excel = null;
            dynamic workbook = null;
            dynamic summarySheet = null;
            dynamic detailSheet = null;
            dynamic danglingSheet = null;
            bool eventsEnabled = true;

            try
            {
                Type excelType = Type.GetTypeFromProgID("Excel.Application");
                if (excelType == null)
                {
                    if (silent)
                        throw new InvalidOperationException("Không tìm thấy Microsoft Excel trên máy tính.");

                    MessageBox.Show("Không tìm thấy Microsoft Excel trên máy tính.",
                        "CHECK BALLOON — XUẤT EXCEL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                excel = Activator.CreateInstance(excelType);
                excel.ScreenUpdating = false;
                excel.DisplayAlerts = false;
                eventsEnabled = excel.EnableEvents;
                excel.EnableEvents = false;

                workbook = excel.Workbooks.Add();

                bool hasDangling = result.DanglingCount > 0 || result.DanglingRows.Count > 0;
                int sheetCountNeeded = hasDangling ? 3 : 2;
                PrepareSheetCount(excel, workbook, sheetCountNeeded);

                summarySheet = workbook.Sheets[1];
                summarySheet.Name = "TỔNG HỢP";

                detailSheet = workbook.Sheets[2];
                detailSheet.Name = "CHI TIẾT BALLOON";

                if (hasDangling)
                {
                    danglingSheet = workbook.Sheets[3];
                    danglingSheet.Name = "BALLOON DANGLING";
                }

                // 1. Write Summary Sheet
                WriteSummarySheet(summarySheet, result);
                FreezeTopRow(summarySheet, 4);

                // 2. Write Grouped Detail Sheet
                WriteDetailSheet(detailSheet, result);
                FreezeTopRow(detailSheet, 2);

                // 3. Write Dangling Sheet if applicable
                if (hasDangling && danglingSheet != null)
                {
                    WriteDanglingSheet(danglingSheet, result);
                    FreezeTopRow(danglingSheet, 4);
                }

                summarySheet.Activate();
                summarySheet.Range["A5"].Select();

                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    workbook.SaveAs(outputPath, 51); // xlOpenXMLWorkbook (.xlsx)
                    result.ReportPath = outputPath;
                }

                if (!silent)
                {
                    excel.ScreenUpdating = true;
                    excel.DisplayAlerts = true;
                    excel.EnableEvents = eventsEnabled;
                    excel.Visible = true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK BALLOON EXCEL] ERROR: " + ex);
                if (silent)
                    throw;

                try
                {
                    if (excel != null)
                    {
                        excel.ScreenUpdating = true;
                        excel.DisplayAlerts = true;
                        excel.EnableEvents = eventsEnabled;
                        excel.Visible = true;
                    }
                }
                catch { }

                MessageBox.Show("Đã hoàn tất CHECK BALLOON nhưng xảy ra lỗi khi xuất Excel:\n" + ex.Message,
                    "CHECK BALLOON — LỖI XUẤT EXCEL", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (silent)
                {
                    if (workbook != null)
                    {
                        try { workbook.Close(false); } catch { }
                    }
                    if (excel != null)
                    {
                        try { excel.Quit(); } catch { }
                    }
                    ReleaseExcelObject((object)danglingSheet);
                    ReleaseExcelObject((object)detailSheet);
                    ReleaseExcelObject((object)summarySheet);
                    ReleaseExcelObject((object)workbook);
                    ReleaseExcelObject((object)excel);
                }
            }
        }

        // ================================================================
        // 1. SHEET TỔNG HỢP (SUMMARY)
        // ================================================================

        private static void WriteSummarySheet(dynamic sheet, BalloonCheckResult result)
        {
            const string lastCol = "J";

            // Row 1: Title
            sheet.Range["A1:" + lastCol + "1"].Merge();
            sheet.Cells[1, 1].Value = "BÁO CÁO TỔNG HỢP KIỂM TRA BALLOON (CHECK BALLOON)";
            sheet.Range["A1:" + lastCol + "1"].Font.Bold = true;
            sheet.Range["A1:" + lastCol + "1"].Font.Size = 14;
            sheet.Range["A1:" + lastCol + "1"].Font.Color = Rgb(255, 255, 255);
            sheet.Range["A1:" + lastCol + "1"].Interior.Color = Rgb(31, 78, 120); // Dark Navy
            sheet.Range["A1:" + lastCol + "1"].HorizontalAlignment = XlCenter;
            sheet.Range["A1:" + lastCol + "1"].VerticalAlignment = XlCenter;
            sheet.Rows[1].RowHeight = 28.0;

            // Row 2: Subtitle
            sheet.Range["A2:" + lastCol + "2"].Merge();
            string subtitle = "Thời gian: " + DateTime.Now.ToString("dd/MM/yyyy HH:mm")
                + "   |   Tổng số Unit: " + result.TotalUnits
                + "   |   Đạt (OK): " + result.OkCount
                + "   |   Không đạt (NG): " + result.NgCount
                + (result.WarningCount > 0 ? ("   |   Cảnh báo (Warning): " + result.WarningCount) : "")
                + "   |   Đánh giá: " + (result.IsOk ? "OK (TẤT CẢ UNIT ĐẠT)" : "NG (CÓ UNIT THIẾU BALLOON)");
            sheet.Cells[2, 1].Value = subtitle;
            sheet.Range["A2:" + lastCol + "2"].Font.Size = 10;
            sheet.Range["A2:" + lastCol + "2"].Font.Bold = true;
            sheet.Range["A2:" + lastCol + "2"].HorizontalAlignment = XlCenter;
            sheet.Range["A2:" + lastCol + "2"].VerticalAlignment = XlCenter;
            if (result.IsOk)
            {
                sheet.Range["A2:" + lastCol + "2"].Interior.Color = Rgb(226, 239, 218);
                sheet.Range["A2:" + lastCol + "2"].Font.Color = Rgb(55, 86, 35);
            }
            else
            {
                sheet.Range["A2:" + lastCol + "2"].Interior.Color = Rgb(255, 230, 230);
                sheet.Range["A2:" + lastCol + "2"].Font.Color = Rgb(156, 0, 6);
            }
            sheet.Rows[2].RowHeight = 24.0;

            // Row 4: Column Headers
            string[] headers =
            {
                "STT",
                "Tên Unit",
                "File Drawing",
                "Tổng Chi Tiết (BOM)",
                "Chi Tiết Đủ Balloon",
                "Chi Tiết Thiếu (NG)",
                "Tổng Balloon Thiếu",
                "Balloon Dangling",
                "Đánh Giá",
                "Ghi Chú"
            };

            for (int c = 0; c < headers.Length; c++)
                sheet.Cells[4, c + 1].Value = headers[c];

            dynamic headerRange = sheet.Range["A4:" + lastCol + "4"];
            headerRange.Font.Bold = true;
            headerRange.Font.Color = Rgb(255, 255, 255);
            headerRange.Interior.Color = Rgb(91, 155, 213); // Soft Blue
            headerRange.HorizontalAlignment = XlCenter;
            headerRange.VerticalAlignment = XlCenter;
            sheet.Rows[4].RowHeight = 26.0;

            // Data rows
            List<UnitBalloonCheckResult> units = result.UnitResults.Count > 0
                ? result.UnitResults
                : BuildFallbackUnits(result);

            int startRow = 5;
            int currentRow = startRow;
            int stt = 1;

            foreach (UnitBalloonCheckResult unit in units)
            {
                sheet.Cells[currentRow, 1].Value = stt++;
                sheet.Cells[currentRow, 2].Value = unit.UnitName ?? "";
                sheet.Cells[currentRow, 3].Value = Path.GetFileName(unit.DrawingPath ?? "");
                sheet.Cells[currentRow, 4].Value = unit.BomRowCount;
                sheet.Cells[currentRow, 5].Value = unit.OkItemCount;
                sheet.Cells[currentRow, 6].Value = unit.MissingItemCount;
                sheet.Cells[currentRow, 7].Value = unit.MissingCount;
                sheet.Cells[currentRow, 8].Value = unit.DanglingCount;
                sheet.Cells[currentRow, 9].Value = unit.Status.ToString();
                sheet.Cells[currentRow, 10].Value = unit.Note ?? "";

                // Alignments
                sheet.Range["A" + currentRow].HorizontalAlignment = XlCenter;
                sheet.Range["C" + currentRow].HorizontalAlignment = XlCenter;
                sheet.Range["D" + currentRow + ":I" + currentRow].HorizontalAlignment = XlCenter;

                // Color code by Unit Status
                if (unit.Status == DrawingBomCheckStatus.NG)
                {
                    sheet.Range["A" + currentRow + ":" + lastCol + currentRow].Interior.Color = Rgb(252, 232, 230);
                    sheet.Cells[currentRow, 9].Interior.Color = Rgb(255, 199, 206);
                    sheet.Cells[currentRow, 9].Font.Color = Rgb(156, 0, 6);
                    sheet.Cells[currentRow, 9].Font.Bold = true;

                    sheet.Cells[currentRow, 6].Font.Color = Rgb(192, 0, 0);
                    sheet.Cells[currentRow, 6].Font.Bold = true;

                    sheet.Cells[currentRow, 7].Font.Color = Rgb(192, 0, 0);
                    sheet.Cells[currentRow, 7].Font.Bold = true;
                }
                else if (unit.Status == DrawingBomCheckStatus.Warning)
                {
                    sheet.Range["A" + currentRow + ":" + lastCol + currentRow].Interior.Color = Rgb(255, 245, 219);
                    sheet.Cells[currentRow, 9].Interior.Color = Rgb(255, 235, 156);
                    sheet.Cells[currentRow, 9].Font.Color = Rgb(127, 96, 0);
                    sheet.Cells[currentRow, 9].Font.Bold = true;

                    sheet.Cells[currentRow, 8].Font.Color = Rgb(160, 95, 0);
                    sheet.Cells[currentRow, 8].Font.Bold = true;
                }
                else
                {
                    sheet.Cells[currentRow, 9].Interior.Color = Rgb(226, 239, 218);
                    sheet.Cells[currentRow, 9].Font.Color = Rgb(55, 86, 35);
                    sheet.Cells[currentRow, 9].Font.Bold = true;
                }

                currentRow++;
            }

            int lastRow = Math.Max(5, currentRow - 1);
            dynamic dataRange = sheet.Range["A4:" + lastCol + lastRow];
            dataRange.Borders.LineStyle = XlContinuous;
            dataRange.AutoFilter();

            sheet.Columns.AutoFit();
            sheet.Columns[1].ColumnWidth = 6.0;
            sheet.Columns[2].ColumnWidth = 22.0;
            sheet.Columns[3].ColumnWidth = 26.0;
            sheet.Columns[4].ColumnWidth = 14.0;
            sheet.Columns[5].ColumnWidth = 14.0;
            sheet.Columns[6].ColumnWidth = 14.0;
            sheet.Columns[7].ColumnWidth = 14.0;
            sheet.Columns[8].ColumnWidth = 14.0;
            sheet.Columns[9].ColumnWidth = 12.0;
            sheet.Columns[10].ColumnWidth = 40.0;
        }

        // ================================================================
        // 2. SHEET CHI TIẾT BALLOON (GROUPED DETAIL)
        // ================================================================

        private static void WriteDetailSheet(dynamic sheet, BalloonCheckResult result)
        {
            const string lastCol = "H";
            const int colCount = 8;

            // Main Title
            sheet.Range["A1:" + lastCol + "1"].Merge();
            sheet.Cells[1, 1].Value = "CHI TIẾT KIỂM TRA BALLOON THEO TỪNG UNIT";
            sheet.Range["A1:" + lastCol + "1"].Font.Bold = true;
            sheet.Range["A1:" + lastCol + "1"].Font.Size = 14;
            sheet.Range["A1:" + lastCol + "1"].Font.Color = Rgb(255, 255, 255);
            sheet.Range["A1:" + lastCol + "1"].Interior.Color = Rgb(31, 78, 120); // Dark Navy
            sheet.Range["A1:" + lastCol + "1"].HorizontalAlignment = XlCenter;
            sheet.Range["A1:" + lastCol + "1"].VerticalAlignment = XlCenter;
            sheet.Rows[1].RowHeight = 28.0;

            List<UnitBalloonCheckResult> units = result.UnitResults.Count > 0
                ? result.UnitResults
                : BuildFallbackUnits(result);

            int currentRow = 3;

            foreach (UnitBalloonCheckResult unit in units)
            {
                // Unit Banner Header
                dynamic banner = sheet.Range["A" + currentRow + ":" + lastCol + currentRow];
                banner.Merge();
                string bannerText = "UNIT: " + (unit.UnitName ?? "DRAWING")
                    + "   |   Drawing: " + Path.GetFileName(unit.DrawingPath ?? "")
                    + "   |   Kết quả: " + unit.Status
                    + "   |   Tổng chi tiết: " + unit.BomRowCount
                    + "   |   Đủ (OK): " + unit.OkItemCount
                    + "   |   Thiếu (NG): " + unit.MissingItemCount + " chi tiết (" + unit.MissingCount + " balloon)";

                sheet.Cells[currentRow, 1].Value = bannerText;
                banner.Font.Bold = true;
                banner.Font.Size = 10.5;
                banner.Font.Color = Rgb(255, 255, 255);
                banner.HorizontalAlignment = -4131; // Left
                banner.VerticalAlignment = XlCenter;
                sheet.Rows[currentRow].RowHeight = 26.0;

                if (unit.Status == DrawingBomCheckStatus.NG)
                    banner.Interior.Color = Rgb(192, 80, 77); // Red
                else if (unit.Status == DrawingBomCheckStatus.Warning)
                    banner.Interior.Color = Rgb(191, 144, 0); // Amber
                else
                    banner.Interior.Color = Rgb(84, 130, 53); // Green

                currentRow++;

                // Table Header
                string[] headers =
                {
                    "STT",
                    "部品番号 (Mã chi tiết)",
                    "SL BOM (Yêu Cầu)",
                    "SL Balloon (Thực Tế)",
                    "Chênh Lệch",
                    "Đánh Giá",
                    "Drawing View có Balloon",
                    "Ghi Chú"
                };

                for (int c = 0; c < headers.Length; c++)
                    sheet.Cells[currentRow, c + 1].Value = headers[c];

                dynamic fieldHeader = sheet.Range["A" + currentRow + ":" + lastCol + currentRow];
                fieldHeader.Font.Bold = true;
                fieldHeader.Font.Color = Rgb(255, 255, 255);
                fieldHeader.Interior.Color = Rgb(91, 155, 213);
                fieldHeader.HorizontalAlignment = XlCenter;
                fieldHeader.VerticalAlignment = XlCenter;
                sheet.Rows[currentRow].RowHeight = 26.0;

                int blockStartRow = currentRow;
                currentRow++;

                int itemIndex = 1;
                List<BalloonCheckErrorRow> rows = unit.Rows;
                if (rows.Count == 0)
                {
                    sheet.Cells[currentRow, 1].Value = "-";
                    sheet.Cells[currentRow, 2].Value = "(Không có chi tiết)";
                    sheet.Cells[currentRow, 6].Value = unit.Status.ToString();
                    sheet.Cells[currentRow, 8].Value = unit.Note ?? "";
                    currentRow++;
                }
                else
                {
                    foreach (BalloonCheckErrorRow row in rows)
                    {
                        sheet.Cells[currentRow, 1].Value = itemIndex++;
                        sheet.Cells[currentRow, 2].Value = row.BoPhanSo ?? "";
                        sheet.Cells[currentRow, 3].Value = row.SoLuongBom;
                        sheet.Cells[currentRow, 4].Value = row.TongBalloon;

                        int diff = row.TongBalloon - row.SoLuongBom;
                        sheet.Cells[currentRow, 5].Value = (diff > 0 ? "+" : "") + diff;
                        sheet.Cells[currentRow, 6].Value = row.KetQua ?? "";
                        sheet.Cells[currentRow, 7].Value = string.IsNullOrWhiteSpace(row.DrawingView) ? "(Chưa có)" : row.DrawingView;
                        sheet.Cells[currentRow, 8].Value = row.ChiTiet ?? "";

                        // Alignments
                        sheet.Range["A" + currentRow].HorizontalAlignment = XlCenter;
                        sheet.Range["C" + currentRow + ":F" + currentRow].HorizontalAlignment = XlCenter;

                        bool isNg = string.Equals(row.KetQua, "NG", StringComparison.OrdinalIgnoreCase);
                        if (isNg)
                        {
                            sheet.Range["A" + currentRow + ":" + lastCol + currentRow].Interior.Color = Rgb(252, 232, 230);
                            sheet.Cells[currentRow, 6].Interior.Color = Rgb(255, 199, 206);
                            sheet.Cells[currentRow, 6].Font.Color = Rgb(156, 0, 6);
                            sheet.Cells[currentRow, 6].Font.Bold = true;

                            sheet.Cells[currentRow, 5].Font.Color = Rgb(192, 0, 0);
                            sheet.Cells[currentRow, 5].Font.Bold = true;
                        }
                        else
                        {
                            sheet.Cells[currentRow, 6].Interior.Color = Rgb(226, 239, 218);
                            sheet.Cells[currentRow, 6].Font.Color = Rgb(55, 86, 35);
                            sheet.Cells[currentRow, 6].Font.Bold = true;

                            if (diff > 0)
                            {
                                sheet.Cells[currentRow, 5].Font.Color = Rgb(0, 112, 192);
                            }
                        }

                        currentRow++;
                    }
                }

                // Border for the unit block
                int blockLastRow = currentRow - 1;
                dynamic blockRange = sheet.Range["A" + (blockStartRow - 1) + ":" + lastCol + blockLastRow];
                blockRange.Borders.LineStyle = XlContinuous;

                // Blank separator row
                sheet.Rows[currentRow].RowHeight = 8.0;
                currentRow++;
            }

            sheet.Columns.AutoFit();
            sheet.Columns[1].ColumnWidth = 6.0;
            sheet.Columns[2].ColumnWidth = 24.0;
            sheet.Columns[3].ColumnWidth = 14.0;
            sheet.Columns[4].ColumnWidth = 14.0;
            sheet.Columns[5].ColumnWidth = 13.0;
            sheet.Columns[6].ColumnWidth = 12.0;
            sheet.Columns[7].ColumnWidth = 30.0;
            sheet.Columns[8].ColumnWidth = 45.0;
        }

        // ================================================================
        // 3. SHEET BALLOON DANGLING
        // ================================================================

        private static void WriteDanglingSheet(dynamic sheet, BalloonCheckResult result)
        {
            const string lastCol = "F";

            sheet.Range["A1:" + lastCol + "1"].Merge();
            sheet.Cells[1, 1].Value = "DANH SÁCH BALLOON MẤT GỐC (DANGLING) CẦN XỬ LÝ";
            sheet.Range["A1:" + lastCol + "1"].Font.Bold = true;
            sheet.Range["A1:" + lastCol + "1"].Font.Size = 13;
            sheet.Range["A1:" + lastCol + "1"].Font.Color = Rgb(255, 255, 255);
            sheet.Range["A1:" + lastCol + "1"].Interior.Color = Rgb(192, 0, 0); // Dark Red
            sheet.Range["A1:" + lastCol + "1"].HorizontalAlignment = XlCenter;
            sheet.Range["A1:" + lastCol + "1"].VerticalAlignment = XlCenter;
            sheet.Rows[1].RowHeight = 26.0;

            sheet.Range["A2:" + lastCol + "2"].Merge();
            sheet.Cells[2, 1].Value = "Các Balloon này có mũi tên không trỏ vào linh kiện nào. Hãy dùng nút 'Xóa Balloon màu vàng' trên TaskPane hoặc gắn lại.";
            sheet.Range["A2:" + lastCol + "2"].Interior.Color = Rgb(255, 235, 156);
            sheet.Range["A2:" + lastCol + "2"].Font.Size = 10;
            sheet.Range["A2:" + lastCol + "2"].HorizontalAlignment = XlCenter;
            sheet.Range["A2:" + lastCol + "2"].VerticalAlignment = XlCenter;
            sheet.Rows[2].RowHeight = 22.0;

            string[] headers = { "STT", "UNIT Drawing", "Sheet", "Drawing View", "Balloon Text", "Ghi Chú" };
            for (int col = 0; col < headers.Length; col++)
                sheet.Cells[4, col + 1].Value = headers[col];

            dynamic headerRange = sheet.Range["A4:" + lastCol + "4"];
            headerRange.Font.Bold = true;
            headerRange.Font.Color = Rgb(255, 255, 255);
            headerRange.Interior.Color = Rgb(237, 125, 49); // Orange
            headerRange.HorizontalAlignment = XlCenter;
            headerRange.VerticalAlignment = XlCenter;
            sheet.Rows[4].RowHeight = 24.0;

            int dRow = 5;
            int dIndex = 1;
            foreach (BalloonDanglingRow row in result.DanglingRows)
            {
                sheet.Cells[dRow, 1].Value = dIndex++;
                sheet.Cells[dRow, 2].Value = row.UnitDrawing ?? "";
                sheet.Cells[dRow, 3].Value = row.Sheet ?? "";
                sheet.Cells[dRow, 4].Value = row.DrawingView ?? "";
                sheet.Cells[dRow, 5].Value = row.BalloonText ?? "";
                sheet.Cells[dRow, 6].Value = row.ChiTiet ?? "";

                sheet.Range["A" + dRow].HorizontalAlignment = XlCenter;
                sheet.Range["C" + dRow + ":E" + dRow].HorizontalAlignment = XlCenter;
                dRow++;
            }

            int lastDRow = Math.Max(5, dRow - 1);
            dynamic dRange = sheet.Range["A4:" + lastCol + lastDRow];
            dRange.Borders.LineStyle = XlContinuous;
            dRange.AutoFilter();

            sheet.Columns.AutoFit();
            sheet.Columns[1].ColumnWidth = 6.0;
            sheet.Columns[2].ColumnWidth = 24.0;
            sheet.Columns[3].ColumnWidth = 14.0;
            sheet.Columns[4].ColumnWidth = 20.0;
            sheet.Columns[5].ColumnWidth = 16.0;
            sheet.Columns[6].ColumnWidth = 45.0;
        }

        // ================================================================
        // HELPERS
        // ================================================================

        private static List<UnitBalloonCheckResult> BuildFallbackUnits(BalloonCheckResult result)
        {
            var list = new List<UnitBalloonCheckResult>();
            if (result == null) return list;

            var unit = new UnitBalloonCheckResult
            {
                UnitName = result.UnitName ?? "DRAWING",
                DrawingPath = result.DrawingPath ?? "",
                Status = result.IsOk ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.NG,
                BomRowCount = result.BomRowCount,
                ExpectedCount = result.ExpectedCount,
                ValidCount = result.ValidCount,
                MissingCount = result.MissingCount,
                MissingItemCount = result.MissingItemCount,
                ExcessCount = result.ExcessCount,
                DuplicateCount = result.DuplicateCount,
                DanglingCount = result.DanglingCount,
                Note = result.BuildMessage()
            };
            unit.Rows.AddRange(result.ErrorRows);
            unit.DanglingRows.AddRange(result.DanglingRows);
            list.Add(unit);
            return list;
        }

        private static void PrepareSheetCount(dynamic excel, dynamic workbook, int requiredSheetCount)
        {
            requiredSheetCount = Math.Max(1, requiredSheetCount);
            while (workbook.Sheets.Count < requiredSheetCount)
            {
                workbook.Sheets.Add(After: workbook.Sheets[workbook.Sheets.Count]);
            }
            if (workbook.Sheets.Count <= requiredSheetCount) return;

            bool oldDisplayAlerts = excel.DisplayAlerts;
            try
            {
                excel.DisplayAlerts = false;
                while (workbook.Sheets.Count > requiredSheetCount)
                {
                    workbook.Sheets[workbook.Sheets.Count].Delete();
                }
            }
            finally
            {
                excel.DisplayAlerts = oldDisplayAlerts;
            }
        }

        private static void FreezeTopRow(dynamic sheet, int splitRow)
        {
            try
            {
                sheet.Activate();
                sheet.Range["A" + (splitRow + 1)].Select();
                dynamic window = sheet.Application.ActiveWindow;
                window.FreezePanes = false;
                window.SplitRow = splitRow;
                window.FreezePanes = true;
            }
            catch { }
        }

        private static int Rgb(int red, int green, int blue)
        {
            return red + (green << 8) + (blue << 16);
        }

        private static void ReleaseExcelObject(object value)
        {
            if (value == null || !Marshal.IsComObject(value))
                return;
            try { Marshal.ReleaseComObject(value); } catch { }
        }
    }
}
