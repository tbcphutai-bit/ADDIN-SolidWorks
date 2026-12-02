using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;

namespace ADDIN.UI
{
    // Write the completed snapshot directly, without opening Excel or SolidWorks.
    internal static class CompletedCheckExcelExporter
    {
        private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        internal static void Prompt(CompletedCheckReviewData data, IWin32Window owner)
        {
            using (var dialog = new SaveFileDialog { Filter = "Excel (*.xlsx)|*.xlsx", AddExtension = true,
                DefaultExt = "xlsx", OverwritePrompt = true,
                FileName = data.Title.Replace(" / ", "_").Replace(" ", "_") + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx" })
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                Write(data, dialog.FileName);
                data.ReportPath = dialog.FileName;
            }
        }
        internal static void Write(CompletedCheckReviewData data, string path)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            string target = Path.GetFullPath(path);
            if (!string.Equals(Path.GetExtension(target), ".xlsx", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Báo cáo cần có đuôi .xlsx.");
            string temp = Path.Combine(Path.GetDirectoryName(target), ".check_" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    Put(zip, "[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/><Override PartName='/xl/worksheets/sheet2.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>");
                    Put(zip, "_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='xl/workbook.xml'/></Relationships>");
                    Put(zip, "xl/workbook.xml", "<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='TỔNG HỢP' sheetId='1' r:id='rId1'/><sheet name='CHI TIẾT KIỂM TRA' sheetId='2' r:id='rId2'/></sheets></workbook>");
                    Put(zip, "xl/_rels/workbook.xml.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet' Target='worksheets/sheet1.xml'/><Relationship Id='rId2' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet' Target='worksheets/sheet2.xml'/><Relationship Id='rId3' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles' Target='styles.xml'/></Relationships>");
                    Put(zip, "xl/styles.xml", Styles());
                    var summary = data.Items.Select(i => new object[] { i.BomItemNumber, i.PartNumber, i.Component, i.Status.ToString(), i.Fields.Count, i.Note, i.Path }).ToList();
                    var details = data.Items.SelectMany(i => i.Fields.Select(f => {
                        var values = new List<object> { i.BomItemNumber, i.PartNumber, i.Component,
                            f.Status.ToString(), f.Name, f.ActualValue, f.ExpectedValue, f.Source, f.Message, i.Path };
                        if (data.ShowBendColumns) values.AddRange(new object[] { f.DefaultBendTable, f.CurrentBendTable,
                            f.BendSettingMode, f.Material, f.AngleDeg, f.RadiusMm, f.ThicknessMm });
                        return values.ToArray();
                    })).ToList();
                    Put(zip, "xl/worksheets/sheet1.xml", Sheet(data,
                        new[] { "BOM", "Số chi tiết", "Component", "Kết quả", "Số nội dung", "Ghi chú", "Tệp chi tiết" },
                        summary, new double[] { 9, 28, 38, 13, 14, 85, 60 }));
                    var detailHeaders = new List<string> { "BOM", "Số chi tiết", "Component", "Kết quả", "Nội dung kiểm tra", data.ActualColumn, data.ExpectedColumn, "Thông số / Nguồn", "Ghi chú", "Tệp chi tiết" };
                    var detailWidths = new List<double> { 9, 28, 38, 13, 32, 23, 23, 60, 85, 60 };
                    if (data.ShowBendColumns)
                    {
                        detailHeaders.AddRange(new[] { "Bend Table mặc định", "Bảng đang dùng ở cạnh", "Cách gán", "Vật liệu", "Góc (°)", "R (mm)", "Dày (mm)" });
                        detailWidths.AddRange(new double[] { 36, 36, 20, 18, 14, 14, 14 });
                    }
                    Put(zip, "xl/worksheets/sheet2.xml", Sheet(data, detailHeaders.ToArray(), details, detailWidths.ToArray()));
                }
                if (File.Exists(target)) File.Replace(temp, target, null);
                else File.Move(temp, target);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private static string Sheet(CompletedCheckReviewData data, string[] headers, List<object[]> values, double[] widths)
        {
            var rows = new XElement(S + "sheetData");
            rows.Add(Row(1, new object[] { data.Title }, true));
            rows.Add(Row(2, new object[] { data.Message }, false));
            rows.Add(Row(3, headers.Cast<object>().ToArray(), true));
            for (int i = 0; i < values.Count; i++) rows.Add(Row(i + 4, values[i], false));
            var columns = new XElement(S + "cols", widths.Select((w, i) => new XElement(S + "col",
                new XAttribute("min", i + 1), new XAttribute("max", i + 1), new XAttribute("width", w), new XAttribute("customWidth", 1))));
            return new XElement(S + "worksheet", new XElement(S + "sheetViews", new XElement(S + "sheetView", new XAttribute("workbookViewId", 0),
                    new XElement(S + "pane", new XAttribute("ySplit", 3), new XAttribute("topLeftCell", "A4"), new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))),
                columns, rows, new XElement(S + "autoFilter", new XAttribute("ref", "A3:" + Column(headers.Length - 1) + Math.Max(3, values.Count + 3))))
                .ToString(SaveOptions.DisableFormatting);
        }
        private static XElement Row(int row, object[] values, bool header)
        {
            var result = new XElement(S + "row", new XAttribute("r", row));
            if (header) { result.Add(new XAttribute("ht", 28)); result.Add(new XAttribute("customHeight", 1)); }
            for (int col = 0; col < values.Length; col++)
            {
                object value = values[col]; if (value == null) continue;
                bool number = value is double || value is int || value is long || value is decimal;
                if (value is double && (double.IsNaN((double)value) || double.IsInfinity((double)value))) continue;
                string text = Convert.ToString(value, CultureInfo.InvariantCulture);
                int style = header ? 1 : col == 3 && row > 3 ? text == "NG" ? 3 : text == "CHECK" || text == "Warning" ? 4 : text == "SKIP" ? 5 : 2 : number ? 6 : 0;
                var cell = new XElement(S + "c", new XAttribute("r", Column(col) + row), new XAttribute("s", style));
                if (number) cell.Add(new XElement(S + "v", text));
                else
                {
                    text = new string(text.Where(XmlConvert.IsXmlChar).ToArray());
                    if (text.Length > 32767) text = text.Substring(0, 32767);
                    cell.Add(new XAttribute("t", "inlineStr"), new XElement(S + "is", new XElement(S + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
                }
                result.Add(cell);
            }
            return result;
        }
        private static string Column(int n)
        { string text = ""; do { text = (char)('A' + n % 26) + text; n = n / 26 - 1; } while (n >= 0); return text; }
        private static void Put(ZipArchive zip, string name, string xml)
        { using (var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false))) writer.Write(xml); }
        private static string Styles()
        {
            var fonts = new XElement(S + "fonts", new XAttribute("count", 2),
                new XElement(S + "font", new XElement(S + "sz", new XAttribute("val", 11)), new XElement(S + "name", new XAttribute("val", "Segoe UI"))),
                new XElement(S + "font", new XElement(S + "b"), new XElement(S + "color", new XAttribute("rgb", "FFFFFFFF")), new XElement(S + "sz", new XAttribute("val", 11)), new XElement(S + "name", new XAttribute("val", "Segoe UI"))));
            var fills = new XElement(S + "fills", new XAttribute("count", 7),
                new XElement(S + "fill", new XElement(S + "patternFill", new XAttribute("patternType", "none"))),
                new XElement(S + "fill", new XElement(S + "patternFill", new XAttribute("patternType", "gray125"))));
            foreach (string c in new[] { "FF1E293B", "FFDCFCE7", "FFFEE2E2", "FFFEF3C7", "FFF1F5F9" })
                fills.Add(new XElement(S + "fill", new XElement(S + "patternFill", new XAttribute("patternType", "solid"), new XElement(S + "fgColor", new XAttribute("rgb", c)), new XElement(S + "bgColor", new XAttribute("indexed", 64)))));
            var xfs = new XElement(S + "cellXfs", new XAttribute("count", 7));
            for (int i = 0; i < 7; i++)
                xfs.Add(new XElement(S + "xf", new XAttribute("fontId", i == 1 ? 1 : 0), new XAttribute("fillId", i >= 1 && i <= 5 ? i + 1 : 0),
                    new XAttribute("borderId", 0), new XAttribute("numFmtId", i == 6 ? 164 : 0), new XAttribute("xfId", 0),
                    new XAttribute("applyAlignment", 1), new XElement(S + "alignment", new XAttribute("vertical", "top"), new XAttribute("wrapText", 1))));
            return new XElement(S + "styleSheet", new XElement(S + "numFmts", new XAttribute("count", 1), new XElement(S + "numFmt", new XAttribute("numFmtId", 164), new XAttribute("formatCode", "0.####"))),
                fonts, fills, new XElement(S + "borders", new XAttribute("count", 1), new XElement(S + "border")),
                new XElement(S + "cellStyleXfs", new XAttribute("count", 1), new XElement(S + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0))), xfs,
                new XElement(S + "cellStyles", new XAttribute("count", 1), new XElement(S + "cellStyle", new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0))))
                .ToString(SaveOptions.DisableFormatting);
        }
    }
}
