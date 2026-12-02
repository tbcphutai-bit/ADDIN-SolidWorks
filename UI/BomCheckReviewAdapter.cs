using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ADDIN.Commands;

namespace ADDIN.UI
{
    // Completed, managed snapshots only. Filtering/exporting never reruns CAD.
    internal static class BomCheckReviewAdapter
    {
        internal static CompletedCheckReviewData FromDfTk(KetQuaSoSanhDfTk result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            var data = PartData("CHECK DF / TK", "Đối chiếu hình gập và tấm trải đã kiểm tra",
                "DF", "TK / Flat-Pattern", result.CheckedCount, result.ProcessedCount, result.Canceled);
            data.LocationLabel = "Mở tấm trải";
            data.ShowFlatPreview = true;
            var represented = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in result.CheckedItems.Where(r => r != null))
            {
                var snapshot = record.Result;
                if (snapshot != null) represented.Add(DfTkKey(snapshot));
                var item = Item(record.BuhinNo, record.BomFileName, record.Component, record.PartPath);
                item.Target = new BomCheckNavigation { Configuration = snapshot?.Configuration };
                item.FlatComparison = snapshot?.FlatComparison;
                if (snapshot == null)
                {
                    bool notSheetMetal = string.Equals(record.Reason, "Khong tim thay FlatPattern", StringComparison.OrdinalIgnoreCase);
                    Add(item, "Dữ liệu DF/TK", null, "Có dữ liệu hai cấu hình",
                        notSheetMetal ? CompletedCheckStatus.SKIP : CompletedCheckStatus.CHECK,
                        record.Reason, "DF_TK_SNAPSHOT", null);
                }
                else AddDfTkFields(item, snapshot);
                data.Items.Add(item);
            }
            // Preserve mismatches found in the assembly scan even if no grid
            // record captured the same measurement/configuration.
            foreach (var diff in result.DiffResults.Where(r => r != null))
            {
                if (!represented.Add(DfTkKey(diff))) continue;
                var item = Item(diff.BuhinNo, "", diff.Component, diff.PartPath);
                item.Target = new BomCheckNavigation { Configuration = diff.Configuration };
                item.FlatComparison = diff.FlatComparison;
                AddDfTkFields(item, diff); data.Items.Add(item);
            }
            Finish(data); return data;
        }

        private static void AddDfTkFields(CompletedCheckReviewItem item, DfTkResult row)
        {
            var target = string.IsNullOrWhiteSpace(row.FlatConfiguration) ? null
                : new BomCheckNavigation { Configuration = row.FlatConfiguration };
            Add(item, "外側 · Biên ngoài", row.OuterDf, row.OuterTk,
                DfTkValueStatus(row.DiffOuter, row.OuterDf, row.OuterTk), row.DiffText, "DF_TK_SNAPSHOT", target);
            Add(item, "内側 · Biên trong", row.InnerDf, row.InnerTk,
                DfTkValueStatus(row.DiffInner, row.InnerDf, row.InnerTk), row.DiffText, "DF_TK_SNAPSHOT", target);
            Add(item, "表面積 · Diện tích (mm²)", row.AreaDf, row.AreaTk,
                row.DiffArea ? CompletedCheckStatus.NG : CompletedCheckStatus.OK,
                row.DiffText, "DF_TK_SNAPSHOT", target);
            Add(item, "Hình học", row.GeometryDfSummary, row.GeometryTkSummary,
                !row.GeometryCompared ? CompletedCheckStatus.CHECK : row.DiffGeometry ? CompletedCheckStatus.NG : CompletedCheckStatus.OK,
                row.GeometryNote, "DF_TK_SNAPSHOT", target);
        }

        private static CompletedCheckStatus DfTkValueStatus(bool differs, string first, string second)
        {
            if (differs) return CompletedCheckStatus.NG;
            return string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)
                ? CompletedCheckStatus.CHECK : CompletedCheckStatus.OK;
        }

        private static string DfTkKey(DfTkResult row)
        {
            return string.Join("\u001f", row.PartPath, row.Configuration, row.BuhinNo,
                row.OuterDf, row.OuterTk, row.InnerDf, row.InnerTk,
                row.AreaDf.ToString("R", CultureInfo.InvariantCulture), row.AreaTk.ToString("R", CultureInfo.InvariantCulture),
                row.DiffOuter, row.DiffInner, row.DiffArea, row.DiffGeometry, row.GeometryCompared);
        }

        private static CompletedCheckReviewData PartData(string title, string subtitle, string actual, string expected,
            int selected, int processed, bool canceled)
        {
            return new CompletedCheckReviewData
            {
                Title = title,
                Subtitle = subtitle,
                ItemTitle = "CHI TIẾT ĐÃ KIỂM TRA",
                ItemNoun = "chi tiết",
                NavigationNoun = "chi tiết",
                FileColumn = "Tệp chi tiết",
                OpenLabel = "Mở chi tiết",
                LocationLabel = "Đến vị trí",
                ActualColumn = actual,
                ExpectedColumn = expected,
                ShowSkip = true,
                Hint = "Chọn dòng để xem chi tiết; double-click để mở đúng cấu hình đã kiểm tra.",
                TotalSelected = selected,
                ProcessedCount = processed,
                Canceled = canceled
            };
        }

        private static CompletedCheckReviewItem Item(string bom, string number, string component, string path)
        {
            return new CompletedCheckReviewItem
            {
                BomItemNumber = bom ?? "",
                PartNumber = string.IsNullOrWhiteSpace(number)
                    ? Path.GetFileNameWithoutExtension(path ?? "") : number,
                Component = component ?? "",
                Path = path ?? "",
                Status = CompletedCheckStatus.SKIP
            };
        }

        private static void Add(CompletedCheckReviewItem item, string name, object actual, object expected,
            CompletedCheckStatus status, string message, string source, BomCheckNavigation target)
        {
            item.Fields.Add(new CompletedCheckReviewField
            {
                Name = name,
                ActualValue = actual,
                ExpectedValue = expected,
                Status = status,
                Message = message ?? "",
                Source = source,
                Target = target,
                CanNavigate = target != null && !string.IsNullOrWhiteSpace(item.Path)
            });
            if (item.Status != CompletedCheckStatus.NG)
                item.Status = status == CompletedCheckStatus.NG ? status
                    : CompletedCheckReviewData.IsWarning(item.Status) || CompletedCheckReviewData.IsWarning(status) ? CompletedCheckStatus.CHECK
                    : item.Status == CompletedCheckStatus.OK || status == CompletedCheckStatus.OK ? CompletedCheckStatus.OK : status;
        }

        private static void Finish(CompletedCheckReviewData data)
        {
            foreach (var item in data.Items)
                item.Note = string.Join("\r\n", item.Fields.Select(f => f.Message).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            data.Message = (data.Canceled ? "Đã dừng; chỉ hiển thị phần đã kiểm tra. " : "Đã kiểm tra xong. ")
                + data.ProcessedCount + "/" + data.TotalSelected + " dòng đã xử lý · " + data.Items.Count + " " + data.ItemNoun
                + " · OK: " + data.OkCount + " · NG: " + data.NgCount + " · Warning: " + data.WarningCount
                + " · SKIP: " + data.SkipCount + ". Bấm Xuất Excel để lưu kết quả.";
        }
    }

    internal sealed class BomCheckNavigation
    {
        internal bool IsDrawing;
        internal string Configuration, Sheet, View, Annotation;
    }
}
