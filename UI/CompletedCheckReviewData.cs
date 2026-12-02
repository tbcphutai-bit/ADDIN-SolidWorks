using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ADDIN.Commands;

namespace ADDIN.UI
{
    internal enum CompletedCheckStatus { OK, NG, Warning, CHECK, SKIP }

    // A presentation snapshot. Reviewing or exporting never invokes a checker.
    internal sealed class CompletedCheckReviewField
    {
        public string Name = "", Source = "", Message = "", LocationHint = "";
        public object ActualValue, ExpectedValue, Target;
        public string DefaultBendTable, CurrentBendTable, BendSettingMode, Material;
        public double? AngleDeg, RadiusMm, ThicknessMm;
        public CompletedCheckStatus Status;
        public bool CanNavigate = true;
    }
    internal sealed class CompletedCheckReviewItem
    {
        public string BomItemNumber = "", PartNumber = "", Component = "", Path = "", Note = "";
        public string Material = "", DefaultBendTable = "";
        public double? ThicknessMm;
        public object Target;
        public DfTkFlatComparison FlatComparison;
        public CompletedCheckStatus Status;
        public readonly List<CompletedCheckReviewField> Fields = new List<CompletedCheckReviewField>();
    }
    internal sealed class CompletedCheckReviewData
    {
        public readonly List<CompletedCheckReviewItem> Items = new List<CompletedCheckReviewItem>();
        public string Title = "CHECK DRAWING", Subtitle = "Kết quả đối chiếu BOM & Bản vẽ kỹ thuật";
        public string ItemTitle = "DRAWING ĐÃ KIỂM TRA", ItemNoun = "bản vẽ", NavigationNoun = "Drawing";
        public string FileColumn = "Drawing", FieldColumn = "Nội dung kiểm tra", ActualColumn = "BOM / Model", ExpectedColumn = "Drawing";
        public string OpenLabel = "Mở Drawing", LocationLabel = "Đến vị trí";
        public string Hint = "Double-click vào dòng để nhảy đến vị trí trên bản vẽ";
        public string Message = "", ReportPath = "";
        public int TotalSelected, ProcessedCount;
        public bool Canceled, ShowSkip, ShowBendColumns, ShowFlatPreview;
        public Action ExportReport;
        public int OkCount => Items.Count(i => i.Status == CompletedCheckStatus.OK);
        public int NgCount => Items.Count(i => i.Status == CompletedCheckStatus.NG);
        public int WarningCount => Items.Count(i => IsWarning(i.Status));
        public int SkipCount => Items.Count(i => i.Status == CompletedCheckStatus.SKIP);
        public static bool IsWarning(CompletedCheckStatus status)
        { return status == CompletedCheckStatus.Warning || status == CompletedCheckStatus.CHECK; }
        public static string ValueText(object value)
        {
            if (value == null) return "—";
            if (value is double) return ((double)value).ToString("0.####", CultureInfo.CurrentCulture);
            return Convert.ToString(value, CultureInfo.CurrentCulture);
        }
    }
}
