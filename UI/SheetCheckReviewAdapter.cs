using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ADDIN.Commands;

namespace ADDIN.UI
{
    internal static class SheetCheckReviewAdapter
    {
        internal static CompletedCheckReviewData Create(UraOmoteCheckResult ura, KegakiCheckResult kegaki)
        {
            bool combined = ura != null && kegaki != null;
            var data = new CompletedCheckReviewData {
                Title = combined ? "CHECK URA / KEGAKI" : kegaki != null ? "CHECK KEGAKI" : "CHECK URA OMOTE",
                Subtitle = combined ? "Kết quả mặt hồng và hệ số từng cạnh" : kegaki != null ? "Đối chiếu hệ số thực và bảng chuẩn" : "Đối chiếu mặt hồng giữa hai cấu hình",
                ItemTitle = "CHI TIẾT ĐÃ KIỂM TRA", ItemNoun = "chi tiết", NavigationNoun = "chi tiết",
                FileColumn = "Tệp chi tiết", ActualColumn = combined ? "Đang dùng ở cạnh (Thực tế)" : kegaki != null ? "Đang dùng ở cạnh" : "Default",
                ExpectedColumn = combined ? "Quy chuẩn đối chiếu" : kegaki != null ? "Quy chuẩn đối chiếu" : "Flat-Pattern",
                OpenLabel = "Mở chi tiết", LocationLabel = "Đến cạnh uốn", ShowSkip = true, ShowBendColumns = kegaki != null,
                Hint = "Chọn dòng để xem ghi chú; double-click để mở chi tiết.",
                TotalSelected = Math.Max(ura?.CheckedCount ?? 0, kegaki?.CheckedCount ?? 0),
                ProcessedCount = Math.Max(ura?.ProcessedCount ?? 0, kegaki?.ProcessedCount ?? 0),
                Canceled = (ura?.Canceled ?? false) || (kegaki?.Canceled ?? false)
            };
            var items = new Dictionary<string, CompletedCheckReviewItem>(StringComparer.OrdinalIgnoreCase);
            if (ura != null) foreach (UraOmoteRowResult row in ura.Results.Where(r => r != null))
            {
                var item = Find(items, data, row.BuhinNo, row.BomFileName, row.Component, row.PartPath);
                CompletedCheckStatus status = Status(row.Status);
                item.Fields.Add(new CompletedCheckReviewField { Name = "URA OMOTE · Mặt hồng", Status = status, CanNavigate = false,
                    ActualValue = row.HasSheetMetal ? (object)row.DefaultPinkFaceCount : null,
                    ExpectedValue = row.HasFlatConfig ? (object)row.FlatPinkFaceCount : null,
                    Message = row.Note, Source = "Số mặt hồng · Default / Flat-Pattern",
                    Target = new SheetCheckNavigation { PartPath = row.PartPath } });
                item.Fields.Add(new CompletedCheckReviewField { Name = "URA OMOTE · Diện tích (mm²)", Status = status, CanNavigate = false,
                    ActualValue = row.HasSheetMetal ? (object)row.DefaultPinkAreaMm2 : null,
                    ExpectedValue = row.HasFlatConfig ? (object)row.FlatPinkAreaMm2 : null,
                    Message = row.Note, Source = "Diện tích mặt hồng đã kiểm tra",
                    Target = new SheetCheckNavigation { PartPath = row.PartPath } });
                item.Status = Merge(item.Status, status);
            }
            if (kegaki != null) foreach (KegakiBendResult row in kegaki.Results.Where(r => r != null))
            {
                var item = Find(items, data, row.BuhinNo, row.BomFileName, row.Component, row.PartPath);
                string defaultTable = TableLabel(row.DefaultSetting);
                string currentTable = CurrentTable(row);
                if (string.IsNullOrEmpty(item.Material) && !string.IsNullOrWhiteSpace(row.MaterialName))
                    item.Material = row.MaterialName;
                if (!item.ThicknessMm.HasValue && row.SheetThicknessMm > 0)
                    item.ThicknessMm = row.SheetThicknessMm;
                if (string.IsNullOrEmpty(item.DefaultBendTable) && !string.IsNullOrWhiteSpace(defaultTable))
                    item.DefaultBendTable = defaultTable;

                CompletedCheckStatus status = Status(row.Status);
                string source = row.MaterialName + " · t=" + Number(row.SheetThicknessMm) + " mm";
                if (row.HasBendGeometry) source += " · Góc " + Number(row.AngleDeg) + "° · R=" + Number(row.RadiusMm) + " mm";
                string message = row.Note ?? "";
                if (!string.IsNullOrWhiteSpace(row.BendValueStatus)) message += "\r\nĐối chiếu hệ số: " + row.BendValueStatus + ". " + (row.BendValueNote ?? "");
                if (!string.IsNullOrWhiteSpace(row.BendValueSource)) message += "\r\nCách lấy hệ số: " + row.BendValueSource;
                string standardTable = !string.IsNullOrWhiteSpace(row.BendValueStandardTable)
                    ? row.BendValueStandardTable : row.StandardBendTableName;
                object actual = row.ActualEdgeCoefficientMm ?? row.BendCoefficientMm;
                object expected = row.StandardEdgeCoefficientMm ?? row.StandardBendCoefficientMm;
                if (status == CompletedCheckStatus.SKIP)
                { actual = null; expected = null; }
                else if (row.IsLargeRadiusBend)
                { actual = row.EffectiveBendSetting; expected = "K-factor = 0.5"; }
                else
                {
                    if (actual == null && currentTable != "Chưa đọc được")
                        actual = currentTable;
                    else if (actual == null && row.HasBendGeometry && row.BendValueStatus == "CHECK")
                        actual = "Chưa xác minh";
                    if (!string.IsNullOrWhiteSpace(standardTable))
                    {
                        if (expected == null) expected = standardTable;
                        else message += "\r\nBảng chuẩn: " + standardTable;
                    }
                    else if (expected == null && row.HasBendGeometry && row.BendValueStatus == "CHECK")
                        expected = "Chưa xác định";
                }

                item.Fields.Add(new CompletedCheckReviewField { Name = "KEGAKI · " + (string.IsNullOrWhiteSpace(row.BendName) ? "Tấm / vật liệu" : row.BendName),
                    ActualValue = actual, ExpectedValue = expected, Status = status, Source = source,
                    DefaultBendTable = defaultTable, CurrentBendTable = currentTable,
                    BendSettingMode = row.IsLargeRadiusBend ? "K-factor" : !row.HasBendGeometry ? "Mặc định tấm" : row.IsOverride ? "Riêng cạnh" : "Theo mặc định",
                    Material = row.MaterialName, ThicknessMm = row.SheetThicknessMm > 0 ? (double?)row.SheetThicknessMm : null,
                    AngleDeg = row.HasBendGeometry ? (double?)row.AngleDeg : null,
                    RadiusMm = row.HasBendGeometry ? (double?)row.RadiusMm : null,
                    CanNavigate = !string.IsNullOrWhiteSpace(row.BendName) && row.HasBendGeometry,
                    Message = message, LocationHint = !row.HasBendGeometry || string.IsNullOrWhiteSpace(row.BendName) ? "" : "Cạnh uốn: " + row.BendName,
                    Target = new SheetCheckNavigation { PartPath = row.PartPath, BendName = row.BendName } });
                item.Status = Merge(item.Status, status);
            }
            foreach (var item in data.Items)
            {
                item.Note = string.Join("\r\n", item.Fields.Select(f => f.Message).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            }
            data.Items.Sort((a, b) => {
                int order = CompareBom(a.BomItemNumber, b.BomItemNumber);
                if (order == 0) order = StringComparer.CurrentCultureIgnoreCase.Compare(a.PartNumber, b.PartNumber);
                return order == 0 ? StringComparer.CurrentCultureIgnoreCase.Compare(a.Component, b.Component) : order;
            });
            data.Message = (data.Canceled ? "Đã dừng; đang hiển thị phần đã kiểm tra. " : "Đã kiểm tra xong. ")
                + data.Items.Count + " chi tiết · OK: " + data.OkCount + " · NG: " + data.NgCount
                + " · CHECK: " + data.WarningCount + " · SKIP: " + data.SkipCount
                + ". Bấm Xuất Excel để lưu toàn bộ kết quả.";
            return data;
        }
        private static CompletedCheckReviewItem Find(Dictionary<string, CompletedCheckReviewItem> items,
            CompletedCheckReviewData data, string bom, string file, string component, string path)
        {
            string key = (path ?? "") + "\u001f" + (component ?? "") + "\u001f" + (bom ?? "");
            if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(component)) key += "\u001f" + (file ?? "");
            CompletedCheckReviewItem item;
            if (!items.TryGetValue(key, out item))
            {
                string part = string.IsNullOrWhiteSpace(file) ? Path.GetFileNameWithoutExtension(path ?? "") : file;
                item = new CompletedCheckReviewItem { BomItemNumber = bom ?? "", PartNumber = part ?? "",
                    Component = component ?? "", Path = path ?? "", Status = CompletedCheckStatus.SKIP,
                    Target = new SheetCheckNavigation { PartPath = path } };
                items.Add(key, item); data.Items.Add(item);
            }
            return item;
        }
        private static string TableLabel(string setting)
        {
            if (string.IsNullOrWhiteSpace(setting)) return null;
            return setting.Replace("Bảng hệ số: ", "").Replace("BendTable: ", "").Trim();
        }
        private static string CurrentTable(KegakiBendResult row)
        {
            // Read the effective per-bend setting, never the material's default
            // identity or the expected standard table selected for comparison.
            if (row.EffectiveAllowance != null && row.EffectiveAllowance.HasBendTableFile())
                return row.EffectiveAllowance.GetBendTableFileName();
            if (row.IsOverride && !string.IsNullOrWhiteSpace(row.OverrideBendTablePath))
                return Path.GetFileName(row.OverrideBendTablePath);
            if (!string.IsNullOrWhiteSpace(row.EffectiveBendSetting) && row.EffectiveBendSetting != "Khong xac dinh")
                return TableLabel(row.EffectiveBendSetting);
            if (!row.HasBendGeometry && !string.IsNullOrWhiteSpace(row.BendSetting)) return TableLabel(row.BendSetting);
            return "Chưa đọc được";
        }
        private static string Number(double n) => n.ToString("0.###", CultureInfo.CurrentCulture);
        private static int CompareBom(string a, string b)
        {
            int x, y; return int.TryParse(a, out x) && int.TryParse(b, out y) ? x.CompareTo(y) : StringComparer.CurrentCultureIgnoreCase.Compare(a, b);
        }
        internal static CompletedCheckStatus Status(string value)
        {
            switch ((value ?? "").Trim().ToUpperInvariant())
            { case "OK": return CompletedCheckStatus.OK; case "NG": return CompletedCheckStatus.NG;
              case "SKIP": return CompletedCheckStatus.SKIP; default: return CompletedCheckStatus.CHECK; }
        }
        private static CompletedCheckStatus Merge(CompletedCheckStatus a, CompletedCheckStatus b)
        {
            if (a == CompletedCheckStatus.NG || b == CompletedCheckStatus.NG) return CompletedCheckStatus.NG;
            if (CompletedCheckReviewData.IsWarning(a) || CompletedCheckReviewData.IsWarning(b)) return CompletedCheckStatus.CHECK;
            return a == CompletedCheckStatus.OK || b == CompletedCheckStatus.OK ? CompletedCheckStatus.OK : CompletedCheckStatus.SKIP;
        }
    }
    internal sealed class SheetCheckNavigation
    {
        internal string PartPath, BendName;
    }
}
