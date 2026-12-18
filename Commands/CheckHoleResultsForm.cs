using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using ADDIN.UI;

namespace ADDIN.Commands
{
    internal sealed class CheckHoleReportRow
    {
        public int Id { get; set; }
        public string Status { get; set; }
        public string Kind { get; set; }
        public string ReferenceComponent { get; set; }
        public string ActualComponent { get; set; }
        public double? OffsetMm { get; set; }
        public double? AngleDeg { get; set; }
        public string Reason { get; set; }
        public double[] ReferenceCenter { get; set; }
        public double[] ActualCenter { get; set; }
        public double[] ViewAxis { get; set; }
        public bool OrientFromReferenceSide { get; set; }
        public double ViewRadiusM { get; set; }
        public bool CanMark { get; set; }
        internal bool IsReview => Status == "Xem lại" || MissingIntent?.Verdict == MissingHoleVerdict.REVIEW_REQUIRED;
        internal bool NeedsAttention => Status == "NG" || IsReview;
        internal bool CanChangeReviewMemory => MissingIntent?.Evidence.ReviewScope != null &&
            (IsReview || MissingIntent.Verdict == MissingHoleVerdict.REVIEW_ACCEPTED);
        internal string ReviewGroupKey { get; set; }
        internal bool IsReviewGroup => ReviewGroupKey != null && MissingIntent == null;
        internal bool UsesPositionOnlyLocate => IsReview || MissingIntent?.Verdict == MissingHoleVerdict.UNVERIFIED;
        public int? MarkNumber { get; set; }
        public double? DiameterMm { get { return MissingIntent?.Evidence.DiameterMm; } }
        public string PositionMm { get { return MissingIntent?.Evidence.Position.Mm ?? new MissingHolePoint(ActualCenter).Mm; } }
        public string DisplayStatus { get { return MissingIntent?.Verdict == MissingHoleVerdict.ONE_SIDED_OK ? "Một phía OK" : Status == "Xem lại" ? "Cần xem" : Status; } }
        public string DisplayKind
        {
            get
            {
                string kind = Kind;
                if (MissingIntent?.Verdict == MissingHoleVerdict.REVIEW_REQUIRED)
                {
                    if (MissingIntent.Evidence.LocalInterferenceMm3.HasValue) kind = "Giao thoa trụ/lỗ";
                    else if (MissingIntent.Evidence.AdjacentOpeningDetected) kind = "Nghi lệch lỗ/rãnh";
                    else if (MissingIntent.Evidence.Geometry == MissingHoleGeometry.VerifiedBlocked) kind = "Nghi thiếu lỗ";
                }
                return DiameterMm.HasValue && DiameterMm.Value > 0
                    ? kind + " Ø" + DiameterMm.Value.ToString("0.##", CultureInfo.InvariantCulture) : kind;
            }
        }
        internal MissingHoleResult MissingIntent { get; set; }
    }

    internal sealed class CheckHoleReport
    {
        public string AssemblyTitle;
        internal string AssemblyPath;
        public string Configuration;
        public int LogicalHoles;
        public int GroupedHoles;
        public int UnmatchedHoles;
        public int StackCount;
        public int NgStacks;
        public int PatternNg;
        public int MissingHoles;
        public double EngineSeconds;
        public CheckHoleConnectionCoverage ConnectionCoverage;
        public CheckHoleCg2Report PartRelations;
        public MissingHoleSnapshot MissingIntent { get; private set; }
        public string MarkerStatus;
        public string IntentPreviewStatus;
        public string IntentRuleNotice;
        public readonly List<CheckHoleReportRow> Rows = new List<CheckHoleReportRow>();
        internal int ReviewCount => Rows.Count(row => row.IsReview);

        public void SetMissingIntent(MissingHoleSnapshot value)
        {
            MissingIntent = value;
            MissingHoles = value.Confirmed;
            IntentPreviewStatus = null;
            Rows.RemoveAll(r => r.MissingIntent != null);
            int number = 0;
            foreach (var row in Rows.Where(r => r.CanMark)) row.MarkNumber = ++number;
            foreach (var result in value.Rows)
            {
                var e = result.Evidence;
                string status = result.Verdict == MissingHoleVerdict.MISSING_HOLE_NG ? "NG"
                    : result.Verdict == MissingHoleVerdict.ONE_SIDED_OK ? "OK"
                    : result.Verdict == MissingHoleVerdict.REVIEW_ACCEPTED ? "Đã duyệt"
                    : result.Verdict == MissingHoleVerdict.EXISTING_NG_HANDLED ? "NG đã có"
                    : result.Verdict == MissingHoleVerdict.UNVERIFIED ? "Chưa xác minh" : "Xem lại";
                Rows.Add(new CheckHoleReportRow { Id = Rows.Count, Status = status,
                    Kind = e.LocalInterferenceMm3.HasValue ? "Giao thoa trụ/lỗ" : e.AdjacentLayerOffsetMm.HasValue ? "Nghi lệch lỗ/rãnh" : e.MatingPathGroupKey == null ? "Lỗ đối ứng" : "Cản đường lắp",
                    OffsetMm = e.AdjacentLayerOffsetMm,
                    ReviewGroupKey = e.InterferenceGroupKey ?? e.MatingPathGroupKey ?? e.ContactGroupKey,
                    ReferenceComponent = e.Source, ActualComponent = e.Target, ActualCenter = e.Position.Array(),
                    ReferenceCenter = e.Entry.Array(), ViewRadiusM = e.DiameterMm / 2000.0,
                    ViewAxis = e.Entry.Valid && e.Exit.Valid
                        ? new[] { e.Entry.X - e.Exit.X, e.Entry.Y - e.Exit.Y, e.Entry.Z - e.Exit.Z } : e.Axis.Array(),
                    OrientFromReferenceSide = e.Entry.Valid && e.Exit.Valid,
                    CanMark = result.Verdict == MissingHoleVerdict.MISSING_HOLE_NG, MissingIntent = result,
                    MarkNumber = result.Verdict == MissingHoleVerdict.EXISTING_NG_HANDLED ? (int?)null : number + e.Id,
                    Reason = result.Reason + " | " + e.Reference + (string.IsNullOrEmpty(result.Provenance) ? "" : " | Nguồn: " + result.Provenance) });
            }
        }

        public string Summary
        {
            get
            {
                var sb = new StringBuilder();
                if (!string.IsNullOrEmpty(AssemblyTitle))
                    sb.Append(AssemblyTitle).Append(" | ").Append(Configuration ?? "").AppendLine();
                sb.Append("Lỗ: ").Append(LogicalHoles)
                  .Append(" | Đã ghép: ").Append(GroupedHoles)
                  .Append(" | Chưa ghép: ").Append(UnmatchedHoles).AppendLine();
                sb.Append("Cụm: ").Append(StackCount)
                  .Append(" | OK: ").Append(StackCount - NgStacks)
                  .Append(" | NG: ").Append(NgStacks);
                if (PatternNg > 0 || MissingHoles > 0)
                {
                    sb.AppendLine();
                    sb.Append("NG pattern: ").Append(PatternNg)
                      .Append(" | Thiếu lỗ: ").Append(MissingHoles);
                }
                else
                {
                    sb.Append(" | Thiếu lỗ: ").Append(MissingHoles);
                }
                if (EngineSeconds > 0)
                    sb.Append(" | Xử lý: ").Append(EngineSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append(" s");
                if (MissingIntent != null)
                {
                    sb.AppendLine().Append("Xem lại: ").Append(MissingIntent.Review)
                      .Append(" | Chưa xác minh: ").Append(MissingIntent.Unverified)
                      .Append(" | Một phía OK: ").Append(MissingIntent.OneSided)
                      .Append(" | NG đã có: ").Append(MissingIntent.Existing);
                    if (MissingIntent.Accepted > 0) sb.Append(" | Đã duyệt: ").Append(MissingIntent.Accepted);
                    if (MissingIntent.NotEnumerated > 0) sb.AppendLine().Append("Ngoài giới hạn quét: ").Append(MissingIntent.NotEnumerated);
                    if (PartRelations?.IsPartial == true) sb.AppendLine().Append("Phạm vi quét chưa đầy đủ.");
                    if (!string.IsNullOrEmpty(MissingIntent.StoreError)) sb.AppendLine().Append("Không đọc được quy tắc. Giữ kết quả ở mức Xem lại.");
                }
                if (MissingIntent == null && ConnectionCoverage != null)
                    sb.AppendLine().Append("Nhóm lỗ đã ghép (chẩn đoán): ").Append(ConnectionCoverage.GroupCount)
                      .Append(" | NG chưa rõ Master: ").Append(ConnectionCoverage.NgGroupsWithoutMaster)
                      .Append(" | Lỗ chưa ghép: ").Append(ConnectionCoverage.UnmatchedHoleCount)
                      .Append(" | ").Append(ConnectionCoverage.CoverageStatus);
                if (MissingIntent == null && PartRelations != null)
                    sb.AppendLine().Append("CG2 / Quan hệ Part (AABB chẩn đoán): ")
                      .Append(PartRelations.RecordedNearbyPairs)
                      .Append(" cặp gần | Ứng viên cần xem: ")
                      .Append(PartRelations.CandidateCount)
                      .Append(" | Part không phát hiện lỗ: ")
                      .Append(PartRelations.ComponentsWithoutDetectedHoles)
                      .Append(" | BREP có vật liệu: ")
                      .Append(PartRelations.BrepSolidEvidenceCount)
                      .Append(" | BREP không giao trục: ")
                      .Append(PartRelations.BrepNoAxisHitCount)
                      .Append(" | Mặt cắt sát biên: ").Append(PartRelations.BrepLocalEdgeCount)
                      .Append(" | Chưa xác minh: ")
                      .Append(PartRelations.BrepUnknownCount + PartRelations.BrepNotTestedCount)
                      .Append(" | ").Append(PartRelations.CoverageStatus)
                      .Append(" | Container Subassembly: ").Append(PartRelations.SubassemblyContainerCount)
                      .Append(" | Part chưa resolve: ").Append(PartRelations.UnresolvedLeafOccurrenceCount);
                if (!string.IsNullOrEmpty(MarkerStatus))
                    sb.AppendLine().Append(MarkerStatus);
                if (!string.IsNullOrEmpty(IntentPreviewStatus)) sb.AppendLine().Append(IntentPreviewStatus);
                return sb.ToString();
            }
        }
    }

    internal static class CheckHoleCsv
    {
        private static string Cell(string value)
        {
            value = value ?? "";
            string start = value.TrimStart();
            if (start.Length > 0 && "=+-@".IndexOf(start[0]) >= 0) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        public static void Write(string path, CheckHoleReport report)
        {
            WriteRows(path, report, report.Rows);
        }

        internal static void WriteRows(string path, CheckHoleReport report, IEnumerable<CheckHoleReportRow> rows)
        {
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                writer.WriteLine("Assembly,Configuration,Status,Type,Reference component,Actual component,Offset (mm),Angle (deg),Reason,Verdict,Geometry,Design intent,Reason code,Evidence,Coverage,Review priority,Diameter (mm),World X (mm),World Y (mm),World Z (mm),Target local X (mm),Target local Y (mm),Target local Z (mm),Existing NG,Rule id,Rule revision,Rule source,Approved by,Approved UTC,Valid until UTC");
                foreach (CheckHoleReportRow row in rows)
                    writer.WriteLine(string.Join(",", new[] {
                        Cell(report.AssemblyTitle), Cell(report.Configuration), Cell(row.Status), Cell(row.Kind),
                        Cell(row.ReferenceComponent), Cell(row.ActualComponent),
                        row.OffsetMm.HasValue ? row.OffsetMm.Value.ToString("R", CultureInfo.InvariantCulture) : "",
                        row.AngleDeg.HasValue ? row.AngleDeg.Value.ToString("R", CultureInfo.InvariantCulture) : "",
                        Cell(row.Reason) }.Concat(IntentCells(row.MissingIntent))));
            }
        }

        private static IEnumerable<string> IntentCells(MissingHoleResult result)
        {
            if (result == null) return Enumerable.Repeat("", 20);
            var e = result.Evidence;
            return new[] { Cell(result.Verdict.ToString()), Cell(e.Geometry.ToString()), Cell(result.Intent.ToString()), Cell(result.ReasonCode),
                Cell(e.Reference), Cell(e.Coverage), e.ReviewPriority.ToString(CultureInfo.InvariantCulture), Number(e.DiameterMm),
                Coordinate(e.Position, e.Position.X), Coordinate(e.Position, e.Position.Y), Coordinate(e.Position, e.Position.Z),
                Coordinate(e.TargetLocal, e.TargetLocal.X), Coordinate(e.TargetLocal, e.TargetLocal.Y), Coordinate(e.TargetLocal, e.TargetLocal.Z),
                Cell(e.ExistingReference), Cell(result.RuleId), result.RuleVersion == 0 ? "" : result.RuleVersion.ToString(CultureInfo.InvariantCulture),
                Cell(result.Provenance), Cell(result.ApprovedBy), Cell(result.ApprovedUtc), Cell(result.ValidUntilUtc) };
        }
        private static string Number(double v) { return MissingHolePoint.Finite(v) ? v.ToString("R", CultureInfo.InvariantCulture) : ""; }
        private static string Coordinate(MissingHolePoint point, double value) { return point.Valid ? Number(value * 1000.0) : ""; }
    }

    internal sealed class CheckHoleResultsForm : Form
    {
        private readonly CheckHoleProductionHeader productionHeader = new CheckHoleProductionHeader();
        private readonly Panel advancedPane = new Panel
        {
            Dock = DockStyle.Fill, AutoScroll = true, BackColor = TaiTheme.Surface, Visible = false
        };
        private readonly Label advancedSummary = new Label
        {
            AutoSize = true, ForeColor = TaiTheme.TextMuted, Margin = new Padding(0, 0, 0, 8)
        };
        private readonly FlowLayoutPanel advancedTools = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4)
        };
        private readonly Label footer = new Label();
        private readonly Label rowDetails = new Label { AutoSize = true, Dock = DockStyle.Top };
        private readonly ToolTip tips = new ToolTip();
        private readonly DataGridView grid = new DataGridView();
        private readonly ComboBox filter = new ComboBox();
        private readonly TextBox componentSearch = new TextBox
        {
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            AccessibleName = "Tìm theo tên chi tiết"
        };
        private readonly CheckBox diagnostic = new CheckBox();
        private readonly CheckBox autoMarkers = new CheckBox();
        private readonly ModernButton find = new ModernButton();
        private readonly ModernButton selectedMarkers = new ModernButton();
        private readonly ModernButton allMarkers = new ModernButton();
        private readonly ModernButton removeLegacy = new ModernButton();
        private readonly ModernButton connectionGroups = new ModernButton();
        private readonly ModernButton partRelations = new ModernButton();
        private readonly ModernButton exportReport = new ModernButton();
        private readonly ModernButton diagnosticRows = new ModernButton();
        private readonly ModernButton intentRules = new ModernButton(), editRule = new ModernButton(),
            openMissing = new ModernButton(), hidePreview = new ModernButton();
        private readonly ModernButton restoreView = new ModernButton();
        private readonly FlowLayoutPanel reviewControls = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4), Visible = false
        };
        private readonly ComboBox reviewRegionPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 232 };
        private readonly Label reviewProgress = new Label { AutoSize = true, Margin = new Padding(3, 6, 5, 4) };
        private readonly Label reviewPointLabel = new Label { AutoSize = true, Margin = new Padding(3, 6, 5, 4) };
        private readonly ModernButton reviewOverviewButton = new ModernButton(), reviewNextButton = new ModernButton(),
            reviewSeenButton = new ModernButton();
        private bool reviewCanMark, reviewCanNavigate, hasReviewProgress;
        private readonly Panel gridHost = new Panel { Dock = DockStyle.Fill };
        private Control intentEditor;
        private string sortProperty;
        private bool sortDescending;
        // CG2.5 FIX1: retained modeless candidate window.
        private Form cg25RelationsDialog;
        private readonly TableLayoutPanel detailLayout;
        private readonly TableLayoutPanel compactLayout = new TableLayoutPanel();
        private readonly Label compactSummary = new Label();
        private readonly Label currentIssue = new Label();
        private readonly ModernButton previousIssue = new ModernButton();
        private readonly ModernButton nextIssue = new ModernButton();
        private readonly ModernButton compactCancel = new ModernButton();
        private readonly ModernButton details = new ModernButton();
        private int issueIndex = -1;
        private bool compactMode;
        private Size resultsWindowMinimumSize;
        private Size detailedWindowSize;
        private readonly Action<bool, bool> runAction;
        private readonly Action cancelAction;
        private readonly Action<CheckHoleReportRow> findAction;
        private readonly Action<IList<int>> markAction;
        private CheckHoleReport report;
        private MissingHoleSnapshot visibleIntent;
        private bool busy;
        private bool advancedOpen;
        private bool advancedTogglePosted;
        private bool bindingFilter;
        private bool showDiagnosticRows;
        private readonly HashSet<string> expandedReviewGroups = new HashSet<string>(StringComparer.Ordinal);
        private bool restoreViewAvailable, searchChangedFilter;
        private CheckHoleReportRow focusedRow;
        private CheckHoleReportRow pendingReviewLocate;
        private bool reviewLocatePosted;

        public bool DiagnosticEnabled { get { return diagnostic.Checked; } }
        public bool AutoMarkersEnabled { get { return autoMarkers.Checked; } }
        public bool PreviewVisible { get { return productionHeader.PreviewVisible; } }
        public Action<string> PublishNotice { get; set; }
        // CG2.5 temporary viewport preview. Wired by CheckAssemblyHole.Run.
        internal Func<int, string> Cg25PreviewAction { get; set; }
        internal Action Cg25ClearPreviewAction { get; set; }
        internal Action ClearHolePreviewAction { get; set; }
        internal Action<bool> PreviewVisibilityAction { get; set; }
        internal Action<CheckHoleReportRow> PreviewSelectionAction { get; set; }
        internal Action RestoreViewAction { get; set; }
        internal Action RemoveLegacyMarkersAction { get; set; }
        internal Action<int> OpenReviewRegionAction { get; set; }
        internal Action<bool> ReviewStepAction { get; set; }
        internal Func<IList<int>, MissingHoleDecision, string, string, string> IntentDecisionAction { get; set; }
        internal Func<CheckHoleReportRow, string> ReviewMemoryAction { get; set; }
        private readonly ModernButton rememberReview = new ModernButton();

        public void SetOptions(bool diagnosticEnabled, bool autoMarkersEnabled)
        {
            diagnostic.Checked = diagnosticEnabled;
            autoMarkers.Checked = autoMarkersEnabled;
        }

        public void SetPreviewVisibleSilently(bool visible) { productionHeader.SetPreviewVisibleSilently(visible); }

        public CheckHoleResultsForm(Action<bool, bool> run, Action requestCancel,
            Action<CheckHoleReportRow> locate, Action<IList<int>> mark)
        {
            runAction = run; cancelAction = requestCancel; findAction = locate; markAction = mark;
            Text = "CHECK HOLE — Kết quả kiểm tra";
            Font = TaiTheme.Small;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1200, 720);
            MinimumSize = new Size(940, 560);
            BackColor = TaiTheme.Surface;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(2, 4, 2, 4),
                BackColor = TaiTheme.Surface
            };
            detailLayout = layout;
            layout.ColumnStyles.Clear();
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);

            productionHeader.RerunRequested += (s, e) => runAction(diagnostic.Checked, autoMarkers.Checked);
            productionHeader.AdvancedRequested += (s, e) => PostAdvancedToggle();
            productionHeader.CancelRequested += (s, e) => cancelAction();
            productionHeader.PreviewVisibilityRequested += visible => PreviewVisibilityAction?.Invoke(visible);
            layout.Controls.Add(productionHeader, 0, 0);

            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 4),
                Padding = Padding.Empty
            };

            filter.DropDownStyle = ComboBoxStyle.DropDownList;
            filter.Width = 142;
            filter.Font = TaiTheme.Small;
            filter.Margin = new Padding(0, 3, 8, 4);
            filter.ForeColor = TaiTheme.Text;
            filter.FlatStyle = FlatStyle.Flat;
            reviewRegionPicker.FlatStyle = FlatStyle.Flat;
            reviewRegionPicker.ForeColor = TaiTheme.Text;
            filter.Items.Add("Vấn đề");
            filter.SelectedIndex = 0;
            filter.SelectedIndexChanged += (s, e) => { if (!bindingFilter) ApplyFilter(true); };
            toolbar.Controls.Add(filter);
            AddButton(toolbar, find, "Định vị", LocateSelected);
            find.Kind = ModernButtonKind.Primary;
            componentSearch.Font = TaiTheme.Small;
            componentSearch.Margin = new Padding(8, 2, 2, 5);
            componentSearch.TextChanged += (s, e) => ApplyComponentSearch();
            componentSearch.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Escape || componentSearch.TextLength == 0) return;
                componentSearch.Clear();
                e.SuppressKeyPress = true;
            };
            AddButton(toolbar, intentRules, "Xác minh thiết kế…", OpenIntentEditor);
            AddButton(toolbar, rememberReview, "Ghi nhớ hợp lệ", () =>
            {
                var row = focusedRow;
                if (busy || row?.CanChangeReviewMemory != true || ReviewMemoryAction == null) return;
                pendingReviewLocate = null;
                footer.Text = ReviewMemoryAction(row);
            });
            tips.SetToolTip(rememberReview, "Chỉ áp dụng cho vị trí này, tối đa 1 năm hoặc đến khi mô hình thay đổi.");
            AddButton(toolbar, restoreView, "Trả lại góc nhìn", () => RestoreViewAction?.Invoke());
            var filterArea = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
            filterArea.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            filterArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            filterArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            filterArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            filterArea.Controls.Add(toolbar, 0, 0);
            filterArea.SetColumnSpan(toolbar, 2);
            filterArea.Controls.Add(new Label { Text = "Tìm chi tiết", AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Left,
                Margin = new Padding(0, 5, 0, 3) }, 0, 1);
            filterArea.Controls.Add(componentSearch, 1, 1);
            layout.Controls.Add(filterArea, 0, 1);

            reviewRegionPicker.SelectionChangeCommitted += (s, e) =>
                OpenReviewRegionAction?.Invoke(reviewRegionPicker.SelectedIndex - 1);
            reviewControls.Controls.Add(reviewRegionPicker);
            reviewControls.Controls.Add(reviewProgress);
            AddButton(reviewControls, reviewOverviewButton, "Toàn cụm", () => OpenReviewRegionAction?.Invoke(-1));
            reviewControls.SetFlowBreak(reviewOverviewButton, true);
            AddButton(reviewControls, reviewNextButton, "Điểm chưa xem", () => ReviewStepAction?.Invoke(false));
            AddButton(reviewControls, reviewSeenButton, "Đã xem · Tiếp", () => ReviewStepAction?.Invoke(true));
            reviewControls.Controls.Add(reviewPointLabel);
            layout.Controls.Add(reviewControls, 0, 2);

            AddButton(advancedTools, new ModernButton(), "Trở lại kết quả", () => SetAdvancedOpen(false));
            AddButton(advancedTools, exportReport, "Xuất CSV", ExportReport);
            AddButton(advancedTools, diagnosticRows, "Xem dữ liệu chẩn đoán", () => ShowDiagnosticRows(!showDiagnosticRows));
            AddButton(advancedTools, selectedMarkers, "Vẽ sketch dòng đã chọn",
                () => markAction(SelectedRows().Where(CanMarkSketch).Select(x => x.Id).ToList()));
            AddButton(advancedTools, allMarkers, "Vẽ sketch NG / Cần xem", () => markAction(null));
            selectedMarkers.Visible = allMarkers.Visible = false;
            AddButton(advancedTools, removeLegacy, "Dọn sketch Check Hole", () => RemoveLegacyMarkersAction?.Invoke());
            AddButton(advancedTools, editRule, "Quản lý quy tắc đã lưu…", OpenIntentEditor);
            AddButton(advancedTools, hidePreview, "Dọn dấu tạm", () => ClearHolePreviewAction?.Invoke());
            AddButton(advancedTools, connectionGroups, "Nhóm liên kết", ShowConnectionGroups);
            AddButton(advancedTools, partRelations, "Quan hệ Part (CG2)", ShowPartRelations);

            autoMarkers.Text = "Tự tạo sketch đỏ/cam";
            autoMarkers.Visible = false;
            autoMarkers.AutoSize = true;
            autoMarkers.Font = TaiTheme.Small;
            autoMarkers.Margin = new Padding(2, 4, 4, 2);

            diagnostic.Text = "Chẩn đoán";
            diagnostic.AutoSize = true;
            diagnostic.Font = TaiTheme.Small;
            diagnostic.Margin = new Padding(2, 4, 4, 2);

            var return3d = new ModernButton();
            AddButton(advancedTools, return3d, "Theo dõi 3D", Show3dControls);

            advancedTools.Controls.Add(autoMarkers);
            advancedTools.Controls.Add(diagnostic);
            var toolsLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(4)
            };
            toolsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            toolsLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            toolsLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            toolsLayout.Controls.Add(advancedSummary, 0, 0);
            toolsLayout.Controls.Add(advancedTools, 0, 1);
            advancedPane.Controls.Add(toolsLayout);

            tips.SetToolTip(autoMarkers, "Vẽ sketch 3D thật khi kiểm tra. Sketch sẽ đi theo Assembly khi bạn lưu file.");
            tips.SetToolTip(diagnostic, "Bật đối chiếu chẩn đoán bổ sung và ghi log để kiểm chứng. Không đổi ngưỡng OK/NG.");
            tips.SetToolTip(filter, "Lọc kết quả kiểm tra");
            tips.SetToolTip(find, "Đưa khung nhìn 3D đến dòng đang chọn. Có thể bấm đúp dòng hoặc nhấn Enter.");
            tips.SetToolTip(componentSearch, "Tìm trong chi tiết nguồn và đối ứng. Có thể nhập tên kèm số instance, ví dụ Z-Type-01<13>.");
            tips.SetToolTip(selectedMarkers, "Vẽ sketch đánh dấu các lỗ NG đang chọn trong bảng");
            tips.SetToolTip(allMarkers, "Vẽ sketch đánh dấu toàn bộ các vị trí NG phát hiện được");
            tips.SetToolTip(return3d, "Chuyển sang chế độ xem gọn điều khiển 3D");

            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AutoGenerateColumns = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = true;
            grid.RowHeadersVisible = false;
            grid.BackgroundColor = TaiTheme.Surface;
            grid.BorderStyle = BorderStyle.None;
            grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            grid.AllowUserToResizeRows = false;
            grid.ShowCellToolTips = false;
            grid.GridColor = TaiTheme.Divider;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersHeight = 31;
            grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = TaiTheme.SurfaceHover,
                ForeColor = TaiTheme.TextMuted,
                SelectionBackColor = TaiTheme.SurfaceHover,
                SelectionForeColor = TaiTheme.TextMuted,
                Font = TaiTheme.SmallStrong,
                Padding = new Padding(4, 0, 4, 0),
                WrapMode = DataGridViewTriState.False
            };
            grid.DefaultCellStyle = new DataGridViewCellStyle
            {
                ForeColor = TaiTheme.Text,
                BackColor = TaiTheme.Surface,
                SelectionBackColor = TaiTheme.AccentSoft,
                SelectionForeColor = TaiTheme.Text,
                Font = TaiTheme.Small,
                Padding = new Padding(4, 0, 4, 0)
            };
            grid.RowTemplate.Height = 28;
            grid.ScrollBars = ScrollBars.Both;
            UIHelper.EnableDoubleBuffer(grid);

            AddColumn("MarkNumber", "Số", 42, 38, DataGridViewContentAlignment.MiddleCenter);
            AddColumn("Status", "Kết quả", 110, 100, DataGridViewContentAlignment.MiddleCenter);
            AddColumn("Kind", "Vấn đề", 100, 72, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("OffsetMm", "Lệch mm", 92, 88, DataGridViewContentAlignment.MiddleRight);
            grid.Columns["OffsetMm"].DefaultCellStyle.Format = "0.###";
            grid.Columns["OffsetMm"].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.Columns["Status"].DataPropertyName = "DisplayStatus";
            grid.Columns["Kind"].DataPropertyName = "DisplayKind";
            grid.Columns["Kind"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            grid.ColumnHeaderMouseClick += (s, e) =>
            {
                if (busy || e.ColumnIndex < 0) return;
                string property = grid.Columns[e.ColumnIndex].DataPropertyName;
                sortDescending = property == sortProperty && !sortDescending;
                sortProperty = property;
                ApplyFilter();
            };

            grid.SelectionChanged += (s, e) => UpdateActions();
            grid.CellMouseClick += (s, e) =>
            {
                if (e.RowIndex >= 0 && e.Button == MouseButtons.Left)
                    ActivateRow(e.RowIndex, false, e.Clicks == 1);
            };
            grid.CellDoubleClick += (s, e) => ActivateRow(e.RowIndex, true);
            grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.Handled = true;
                e.SuppressKeyPress = true;
                ActivateRow(grid.CurrentRow?.Index ?? -1, true, toggleGroup: true);
            };
            grid.KeyUp += (s, e) =>
            {
                if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down || e.KeyCode == Keys.PageUp
                    || e.KeyCode == Keys.PageDown || e.KeyCode == Keys.Home || e.KeyCode == Keys.End)
                    ActivateRow(grid.CurrentRow?.Index ?? -1, false);
            };
            grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || grid.Columns[e.ColumnIndex].Name != "Status") return;
                var row = grid.Rows[e.RowIndex].DataBoundItem as CheckHoleReportRow;
                if (row == null) return;
                switch (row.IsReviewGroup ? CheckHoleUiVerdict.Review : CheckHoleUiPolicy.Verdict(row))
                {
                    case CheckHoleUiVerdict.Ng: e.CellStyle.ForeColor = TaiTheme.Danger; break;
                    case CheckHoleUiVerdict.OneSidedOk:
                    case CheckHoleUiVerdict.MatchedOk: e.CellStyle.ForeColor = TaiTheme.Success; break;
                    case CheckHoleUiVerdict.Review: e.CellStyle.ForeColor = TaiTheme.Warning; break;
                    default: e.CellStyle.ForeColor = TaiTheme.TextMuted; break;
                }
                e.CellStyle.SelectionForeColor = e.CellStyle.ForeColor;
            };
            gridHost.Controls.Add(grid);
            gridHost.Controls.Add(advancedPane);
            advancedPane.BringToFront();
            layout.Controls.Add(gridHost, 0, 3);

            footer.AutoSize = true;
            footer.AutoEllipsis = false;
            footer.Font = TaiTheme.Small;
            footer.ForeColor = TaiTheme.TextMuted;
            footer.Margin = new Padding(0, 6, 0, 0);
            footer.Text = "";
            footer.Visible = false;
            footer.TextChanged += (s, e) => footer.Visible = !string.IsNullOrWhiteSpace(footer.Text);
            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rowDetails.Visible = false;
            rowDetails.ForeColor = TaiTheme.TextMuted;
            bottom.Controls.Add(rowDetails, 0, 0);
            bottom.Controls.Add(footer, 0, 1);
            layout.Controls.Add(bottom, 0, 4);

            compactLayout.Dock = DockStyle.Fill;
            compactLayout.ColumnCount = 1;
            compactLayout.RowCount = 3;
            compactLayout.Padding = new Padding(8);
            compactLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            compactLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            compactLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            compactSummary.Dock = DockStyle.Fill;
            compactSummary.AutoSize = true;
            compactSummary.Font = TaiTheme.Title;
            compactSummary.ForeColor = TaiTheme.Text;
            compactLayout.Controls.Add(compactSummary, 0, 0);

            currentIssue.Dock = DockStyle.Fill;
            currentIssue.Font = TaiTheme.Small;
            currentIssue.ForeColor = TaiTheme.Text;
            currentIssue.Padding = new Padding(0, 6, 0, 0);
            compactLayout.Controls.Add(currentIssue, 0, 1);

            var navigation = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            AddButton(navigation, previousIssue, "← Lỗi trước", () => NavigateIssue(-1));
            AddButton(navigation, nextIssue, "Lỗi tiếp →", () => NavigateIssue(1));
            AddButton(navigation, details, "Chi tiết", ShowDetails);
            AddButton(navigation, openMissing, "Lỗ đối ứng", () => { ShowDetails(); ShowDiagnosticRows(true); });
            AddButton(navigation, compactCancel, "Hủy", () => cancelAction());
            compactLayout.Controls.Add(navigation, 0, 2);

            Controls.Add(compactLayout);
            compactLayout.Visible = false;

            FormClosing += (s, e) => { if (busy) { cancelAction(); e.Cancel = true; } };
            Disposed += (s, e) => tips.Dispose();

            Action updateWrapWidths = () =>
            {
                int w = Math.Max(80, (detailLayout?.ClientSize.Width ?? ClientSize.Width) - (detailLayout?.Padding.Horizontal ?? 4));
                footer.MaximumSize = new Size(w, 0);
                rowDetails.MaximumSize = new Size(w - 6, TaiTheme.Px(this, 108));
                toolbar.MaximumSize = new Size(w, 0);
                reviewControls.MaximumSize = new Size(w, 0);
                reviewRegionPicker.Width = Math.Min(193, Math.Max(105, w - 236));
                reviewRegionPicker.DropDownWidth = Math.Max(232, w - 12);
                advancedTools.MaximumSize = new Size(w, 0);
                advancedSummary.MaximumSize = new Size(Math.Max(80, w - 28), 0);
                productionHeader.MaximumSize = new Size(Math.Max(80, detailLayout?.ClientSize.Width ?? ClientSize.Width), 0);
                compactSummary.MaximumSize = new Size(Math.Max(80, (compactLayout?.ClientSize.Width ?? ClientSize.Width) - 12), 0);
                currentIssue.MaximumSize = new Size(Math.Max(80, (compactLayout?.ClientSize.Width ?? ClientSize.Width) - 12), 0);
            };
            SizeChanged += (s, e) => updateWrapWidths();
            updateWrapWidths();
            UpdateActions();
        }

        internal void PrepareForResultsWindow(Rectangle area)
        {
            if (resultsWindowMinimumSize.IsEmpty)
            {
                BackColor = TaiTheme.Page;
                Padding = new Padding(TaiTheme.Px(this, 8));
                var card = new ModernCard
                {
                    Text = "Kết quả kiểm tra",
                    Dock = DockStyle.Fill,
                    Padding = new Padding(TaiTheme.Px(this, 8), TaiTheme.Px(this, TaiTheme.CardHeader + 8),
                        TaiTheme.Px(this, 8), TaiTheme.Px(this, 8))
                };
                Controls.Add(card);
                card.Controls.Add(detailLayout);
                card.Controls.Add(compactLayout);
            }
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.SizableToolWindow;
            detailedWindowSize = new Size(Math.Min(500, Math.Max(1, area.Width - 24)),
                Math.Min(760, Math.Max(1, area.Height - 24)));
            resultsWindowMinimumSize = new Size(Math.Min(370, detailedWindowSize.Width),
                Math.Min(380, detailedWindowSize.Height));
            MinimumSize = resultsWindowMinimumSize;
            Size = detailedWindowSize;
            Location = new Point(Math.Max(area.Left, area.Right - Width - 12), area.Top + 12);
        }

        public void Show3dControls()
        {
            SetAdvancedOpen(false);
            CloseIntentEditor();
            bool wasCompact = compactMode;
            compactMode = true;
            detailLayout.Visible = false;
            compactLayout.Visible = true;
            if (!TopLevel) { MinimumSize = Size.Empty; return; }
            if (!resultsWindowMinimumSize.IsEmpty)
            {
                if (!wasCompact) detailedWindowSize = Size;
                MinimumSize = new Size(resultsWindowMinimumSize.Width, Math.Min(220, resultsWindowMinimumSize.Height));
                Size = new Size(Math.Min(detailedWindowSize.Width, 470), Math.Min(detailedWindowSize.Height, 300));
                UpdateActions();
                return;
            }
            MinimumSize = new Size(450, 280);
            Size = new Size(470, 310);
            if (!IsHandleCreated)
            {
                StartPosition = FormStartPosition.Manual;
                Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                Location = new Point(Math.Max(area.Left, area.Right - Width - 20), area.Top + 70);
            }
            UpdateActions();
        }

        private void ShowDetails()
        {
            bool wasCompact = compactMode;
            compactMode = false;
            compactLayout.Visible = false;
            detailLayout.Visible = true;
            if (!TopLevel) return;
            if (!resultsWindowMinimumSize.IsEmpty)
            {
                if (wasCompact)
                {
                    Rectangle screen = Screen.FromControl(this).WorkingArea;
                    MinimumSize = resultsWindowMinimumSize;
                    Size = new Size(Math.Min(detailedWindowSize.Width, screen.Width), Math.Min(detailedWindowSize.Height, screen.Height));
                    Location = new Point(Math.Max(screen.Left, Math.Min(Left, screen.Right - Width)),
                        Math.Max(screen.Top, Math.Min(Top, screen.Bottom - Height)));
                }
                return;
            }
            MinimumSize = new Size(940, 560);
            Size = new Size(1200, 720);
            Rectangle area = Screen.FromControl(this).WorkingArea;
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        }

        private void NavigateIssue(int step)
        {
            if (busy || report == null) return;
            var issues = report.Rows.Where(x => x.CanMark).ToList();
            if (issues.Count == 0) return;
            issueIndex = issueIndex < 0 ? (step < 0 ? issues.Count - 1 : 0)
                : (issueIndex + step + issues.Count) % issues.Count;
            CheckHoleReportRow row = issues[issueIndex];
            currentIssue.Text = "Lỗi " + (issueIndex + 1) + "/" + issues.Count + " | " + row.Kind + Environment.NewLine
                + row.ReferenceComponent + " ↔ " + row.ActualComponent + Environment.NewLine
                + (row.OffsetMm.HasValue ? "Lệch tâm: " + row.OffsetMm.Value.ToString("0.000", CultureInfo.InvariantCulture) + " mm. " : "")
                + row.Reason;
            findAction(row);
        }

        private static void AddButton(Control parent, Button button, string text, Action action)
        {
            button.Text = text;
            button.AutoSize = true;
            button.Font = TaiTheme.SmallStrong;
            button.MinimumSize = new Size(0, 29);
            button.Padding = new Padding(7, 2, 7, 2);
            button.Margin = new Padding(0, 0, 6, 4);
            if (button is ModernButton themed) themed.Kind = ModernButtonKind.Standard;
            button.Click += (s, e) => action();
            parent.Controls.Add(button);
        }

        private void AddColumn(string property, string title, int width, int minWidth, DataGridViewContentAlignment alignment)
        {
            var column = new DataGridViewTextBoxColumn
            {
                DataPropertyName = property,
                HeaderText = title,
                Name = property,
                Width = width,
                MinimumWidth = minWidth,
                FillWeight = width,
                SortMode = DataGridViewColumnSortMode.Programmatic
            };
            column.HeaderCell.Style.Alignment = alignment;
            column.DefaultCellStyle.Alignment = alignment;
            grid.Columns.Add(column);
        }

        public void SetBusy(bool value, string message)
        {
            busy = value;
            if (message != null)
            {
                compactSummary.Text = message;
                if (compactMode) compactSummary.Refresh();
                if (report == null) { productionHeader.SetNotice(message); productionHeader.Refresh(); }
                else if (message != report.Summary) footer.Text = message;
            }
            UpdateActions();
        }

        public void SetPreviewStatus(string message) { footer.Text = message ?? ""; }

        internal void SetRestoreViewAvailable(bool available)
        {
            restoreViewAvailable = available;
            UpdateActions();
        }

        public void BeginRun()
        {
            SetAdvancedOpen(false);
            CloseIntentEditor();
            report = null;
            visibleIntent = null;
            focusedRow = null;
            showDiagnosticRows = false;
            searchChangedFilter = false;
            componentSearch.Clear();
            expandedReviewGroups.Clear();
            issueIndex = -1;
            currentIssue.Text = "";
            footer.Text = "";
            productionHeader.SetCounts(null);
            advancedSummary.Text = "";
            SetReviewProgress(Array.Empty<string>(), -1, 0, 0, null, false, false);
            grid.DataSource = null;
            if (filter.Items.Count != 0) filter.SelectedIndex = 0;
            SetBusy(true, "Đang kiểm tra lỗ... Nhấn Hủy hoặc ESC để dừng.");
        }

        public void SetReport(CheckHoleReport value)
        {
            bool changedReport = !ReferenceEquals(report, value) || !ReferenceEquals(visibleIntent, value?.MissingIntent);
            if (!ReferenceEquals(report, value))
            {
                focusedRow = null;
                SetAdvancedOpen(false);
                CloseIntentEditor();
            }
            report = value;
            if (!resultsWindowMinimumSize.IsEmpty)
                Text = string.IsNullOrEmpty(value?.AssemblyTitle)
                    ? "CHECK HOLE — Kết quả kiểm tra"
                    : "Check Hole · " + value.AssemblyTitle;
            if (value == null) SetReviewProgress(Array.Empty<string>(), -1, 0, 0, null, false, false);
            visibleIntent = value?.MissingIntent;
            productionHeader.SetCounts(CheckHoleUiPolicy.FromReport(value), value?.EngineSeconds ?? 0,
                value?.Rows.Count(row => row.Status == "NG"));
            compactSummary.Text = value != null ? value.Summary : "";
            advancedSummary.Text = string.IsNullOrEmpty(value?.IntentRuleNotice) ? compactSummary.Text
                : compactSummary.Text + Environment.NewLine + value.IntentRuleNotice;
            footer.Text = value?.IntentPreviewStatus ?? "";
            if (changedReport)
            {
                issueIndex = -1;
                currentIssue.Text = "Bấm Lỗi tiếp để tới vị trí cần kiểm tra."
                    + (TopLevel ? " Có thể kéo cửa sổ này sang bên." : "");
            }
            UpdateFilterItems();
            ApplyFilter();
        }

        internal void SetReviewProgress(string[] groups, int currentIndex, int viewed, int total,
            string point, bool canMark, bool canNavigate)
        {
            reviewCanMark = canMark;
            reviewCanNavigate = canNavigate;
            hasReviewProgress = total > 0;
            reviewRegionPicker.BeginUpdate();
            try
            {
                reviewRegionPicker.Items.Clear();
                reviewRegionPicker.Items.Add("Cần xem theo vùng");
                reviewRegionPicker.Items.AddRange(groups);
                reviewRegionPicker.SelectedIndex = currentIndex + 1;
            }
            finally { reviewRegionPicker.EndUpdate(); }
            reviewProgress.Text = viewed + "/" + total + " đã xem";
            reviewPointLabel.Text = point?.Split('·')[0].Trim() ?? "";
            reviewPointLabel.Visible = canMark && reviewPointLabel.Text.Length <= 13;
            reviewOverviewButton.Visible = currentIndex >= 0;
            reviewControls.SetFlowBreak(reviewProgress, currentIndex < 0);
            reviewNextButton.Visible = canNavigate;
            reviewSeenButton.Visible = canMark;
            UpdateReviewActions();
        }

        // Stepping already moved the view. Bind the corresponding row without
        // posting another locate action or changing any design decision.
        internal void FollowReviewPoint(CheckHoleReportRow point)
        {
            if (busy || report == null || !string.IsNullOrWhiteSpace(componentSearch.Text)) return;
            pendingReviewLocate = null;
            focusedRow = point;
            if (point != null)
            {
                if (point.ReviewGroupKey != null) expandedReviewGroups.Add(point.ReviewGroupKey);
                if (FilterKey() != "Cần xem" && FilterKey() != "Vấn đề" && FilterKey() != "Tất cả")
                {
                    bindingFilter = true;
                    try { SelectFilter("Cần xem"); }
                    finally { bindingFilter = false; }
                }
            }
            else expandedReviewGroups.Clear();
            ApplyFilter();
        }

        private void UpdateReviewActions()
        {
            reviewControls.Visible = hasReviewProgress && string.IsNullOrWhiteSpace(componentSearch.Text);
            reviewRegionPicker.Enabled = !busy;
            reviewOverviewButton.Enabled = !busy;
            reviewNextButton.Enabled = !busy && reviewCanNavigate;
            reviewSeenButton.Enabled = !busy && reviewCanMark;
        }

        private void UpdateFilterItems()
        {
            if (report == null)
            {
                filter.Items.Clear();
                return;
            }

            int ng = report.Rows.Count(x => x.Status == "NG");
            int review = report.ReviewCount;
            var items = new List<string> { "Vấn đề", "NG (" + ng + ")", "Cần xem (" + review + ")",
                "Tất cả (" + report.Rows.Count + ")" };
            if (report.MissingIntent?.Accepted > 0)
                items.Insert(3, "Đã duyệt (" + report.MissingIntent.Accepted + ")");
            if (showDiagnosticRows)
            {
                if (report.MissingIntent?.Rows.Count > 0) items.Add("Lỗ đối ứng (" + report.MissingIntent.Rows.Count + ")");
                if (report.MissingIntent?.Unverified > 0) items.Add("Chưa xác minh (" + report.MissingIntent.Unverified + ")");
            }

            // Keep the selection in place when the corresponding report filter stays available.
            int common = 0;
            while (common < items.Count && common < filter.Items.Count && string.Equals(items[common], filter.Items[common] as string))
                common++;
            if (common == items.Count && common == filter.Items.Count && filter.SelectedIndex >= 0) return;

            string previous = FilterKey();
            bool keepSelection = filter.SelectedIndex >= 0 && filter.SelectedIndex < common;
            bindingFilter = true;
            filter.BeginUpdate();
            try
            {
                for (int i = filter.Items.Count - 1; i >= common; i--) filter.Items.RemoveAt(i);
                for (int i = common; i < items.Count; i++) filter.Items.Add(items[i]);
                if (!keepSelection && !SelectFilter(previous)) filter.SelectedIndex = 0;
            }
            finally
            {
                filter.EndUpdate();
                bindingFilter = false;
            }
            filter.Visible = filter.Items.Count > 1;
        }

        private void ShowDiagnosticRows(bool show)
        {
            if (busy || report == null) return;
            showDiagnosticRows = show;
            UpdateFilterItems();
            SetAdvancedOpen(false);
            bindingFilter = true;
            try
            {
                if (!SelectFilter(show ? "Lỗ đối ứng" : "Vấn đề") && show) SelectFilter("Tất cả");
            }
            finally { bindingFilter = false; }
            ApplyFilter(true);
        }

        private IEnumerable<CheckHoleReportRow> WithReviewGroups(IEnumerable<CheckHoleReportRow> ordered)
        {
            var rows = ordered.ToList();
            var groups = rows.Where(row => row.IsReview && row.ReviewGroupKey != null).ToLookup(row => row.ReviewGroupKey);
            var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (!row.IsReview || row.ReviewGroupKey == null)
                {
                    yield return row;
                    continue;
                }
                if (!added.Add(row.ReviewGroupKey)) continue;
                var group = groups[row.ReviewGroupKey];
                bool interference = row.MissingIntent.Evidence.LocalInterferenceMm3.HasValue;
                bool contact = row.MissingIntent.Evidence.ContactGroupKey != null;
                if ((contact || interference) && group.Count() == 1) { yield return row; continue; }
                bool expanded = expandedReviewGroups.Contains(row.ReviewGroupKey);
                string part = row.ActualComponent?.Split('/').LastOrDefault() ?? "Tấm đối ứng";
                yield return new CheckHoleReportRow
                {
                    Id = -1,
                    ReviewGroupKey = row.ReviewGroupKey,
                    ActualComponent = row.ActualComponent,
                    Status = "Cần xem",
                    Kind = (expanded ? "▾ " : "▸ ") + group.Count() + (interference ? " giao thoa · " : " vị trí · ") + part,
                    Reason = part + " · " + group.Count() + (interference ? " vị trí giao thoa trụ/lỗ"
                        : contact ? " trục lỗ gặp vật liệu trên tấm tiếp xúc" : " vị trí cản đường lắp")
                };
                if (expanded)
                    foreach (var member in group)
                        yield return member;
            }
        }

        private void ApplyFilter(bool refreshPreview = false)
        {
            if (report == null)
            {
                grid.DataSource = null;
                UpdateActions();
                return;
            }

            string selected = FilterKey();
            grid.Columns["Kind"].DefaultCellStyle.WrapMode = selected == "Cần xem" ? DataGridViewTriState.True : DataGridViewTriState.False;
            grid.RowTemplate.Height = selected == "Cần xem" ? 42 : 28;
            IEnumerable<CheckHoleReportRow> rows = report.Rows;
            if (string.IsNullOrEmpty(selected) || selected == "Vấn đề")
                rows = rows.Where(x => x.NeedsAttention);
            else if (selected == "Lỗ đối ứng") rows = rows.Where(x => x.MissingIntent != null);
            else if (selected == "Cần xem") rows = rows.Where(x => x.IsReview);
            else if (selected != "Tất cả") rows = rows.Where(x => x.Status == selected);
            string query = componentSearch.Text.Trim();
            if (query.Length > 0)
            {
                bool specificInstance = query.EndsWith(">", StringComparison.Ordinal);
                query = query.Replace('<', '-').Replace(">", "");
                rows = rows.Where(row => MatchesComponent(row.ReferenceComponent, query, specificInstance)
                    || MatchesComponent(row.ActualComponent, query, specificInstance));
            }
            var property = sortProperty == null ? null : typeof(CheckHoleReportRow).GetProperty(sortProperty);
            if (property == null) rows = rows.OrderBy(x => CheckHoleUiPolicy.Priority(CheckHoleUiPolicy.Verdict(x)));
            else rows = sortDescending ? rows.OrderByDescending(x => property.GetValue(x, null)) : rows.OrderBy(x => property.GetValue(x, null));
            var visible = (query.Length == 0 ? WithReviewGroups(rows) : rows).ToList();
            if (focusedRow?.IsReviewGroup == true)
                focusedRow = visible.FirstOrDefault(row => row.IsReviewGroup && row.ReviewGroupKey == focusedRow.ReviewGroupKey);
            bool lostFocus = focusedRow != null && !visible.Contains(focusedRow);
            if (lostFocus) focusedRow = null;
            grid.DataSource = visible;
            grid.ColumnHeadersVisible = visible.Count > 0;
            grid.CurrentCell = null;
            grid.ClearSelection();
            if (focusedRow != null)
            {
                int index = visible.IndexOf(focusedRow);
                grid.CurrentCell = grid.Rows[index].Cells["Status"];
                grid.Rows[index].Selected = true;
            }

            UpdateActions();
            if (lostFocus && refreshPreview && !busy && IsHandleCreated)
            {
                BeginInvoke((MethodInvoker)(() =>
                {
                    if (!busy && !IsDisposed && !Disposing && focusedRow == null)
                        PreviewSelectionAction?.Invoke(null);
                }));
            }
        }

        private static bool MatchesComponent(string path, string query, bool specificInstance)
        {
            if (string.IsNullOrEmpty(path) || query.Length == 0) return false;
            if (!specificInstance) return path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            return path.EndsWith(query, StringComparison.OrdinalIgnoreCase)
                || path.Split('/').Any(part => part.EndsWith(query, StringComparison.OrdinalIgnoreCase));
        }

        private void ApplyComponentSearch()
        {
            if (report == null) return;
            bool hasSearch = !string.IsNullOrWhiteSpace(componentSearch.Text);
            bindingFilter = true;
            try
            {
                if (hasSearch && FilterKey() == "Vấn đề") searchChangedFilter = SelectFilter("Tất cả");
                if (!hasSearch && searchChangedFilter)
                {
                    searchChangedFilter = false;
                    if (FilterKey() == "Tất cả") SelectFilter("Vấn đề");
                }
            }
            finally { bindingFilter = false; }
            ApplyFilter(true);
        }

        private List<CheckHoleReportRow> SelectedRows()
        {
            return grid.SelectedRows.Cast<DataGridViewRow>().OrderBy(x => x.Index)
                .Select(x => x.DataBoundItem as CheckHoleReportRow).Where(x => x != null).ToList();
        }

        private void UpdateActions()
        {
            UpdateReviewActions();
            var rows = SelectedRows();
            find.Enabled = !busy && rows.Any(r => r.ActualCenter != null);
            componentSearch.Enabled = !busy && report != null;
            selectedMarkers.Enabled = !busy && rows.Any(CanMarkSketch);
            allMarkers.Enabled = !busy && report != null && report.Rows.Any(CanMarkSketch);
            removeLegacy.Enabled = !busy && report != null && RemoveLegacyMarkersAction != null;
            connectionGroups.Enabled = !busy && report != null && report.ConnectionCoverage != null;
            partRelations.Enabled = !busy && report != null && report.PartRelations != null;
            exportReport.Enabled = !busy && report != null;
            diagnosticRows.Enabled = !busy && report != null;
            diagnosticRows.Text = showDiagnosticRows ? "Ẩn dữ liệu chẩn đoán" : "Xem dữ liệu chẩn đoán";
            intentRules.Visible = !busy && IntentDecisionAction != null && CanReviewRule(focusedRow);
            rememberReview.Visible = !busy && ReviewMemoryAction != null && focusedRow?.CanChangeReviewMemory == true;
            rememberReview.Text = focusedRow?.MissingIntent?.Verdict == MissingHoleVerdict.REVIEW_ACCEPTED
                ? "Bỏ ghi nhớ" : "Ghi nhớ hợp lệ";
            restoreView.Visible = !busy && restoreViewAvailable;
            editRule.Visible = !busy && IntentDecisionAction != null && CanManageSavedRule(focusedRow);
            string detail = null;
            if (focusedRow != null) detail = focusedRow.IsReviewGroup ? focusedRow.Reason : RowDetails(focusedRow);
            else if (report != null && grid.Rows.Count == 0)
            {
                detail = FilterKey() == "Cần xem" && string.IsNullOrWhiteSpace(componentSearch.Text)
                    ? "Lần kiểm tra này có 0 vị trí Cần xem. Có thể tìm chi tiết để đọc các kết quả còn lại."
                    : "Không có dòng khớp trong bộ lọc hiện tại.";
            }
            rowDetails.Text = detail ?? "";
            rowDetails.Visible = !busy && detail != null;
            tips.SetToolTip(rowDetails, focusedRow == null || focusedRow.IsReviewGroup ? "" : string.Join(Environment.NewLine,
                new[] { focusedRow.ReferenceComponent, focusedRow.ActualComponent }.Where(name => !string.IsNullOrEmpty(name))));
            openMissing.Enabled = !busy && report?.MissingIntent?.Rows.Count > 0;
            hidePreview.Enabled = !busy;
            productionHeader.SetBusy(busy);
            advancedPane.Enabled = !busy;
            filter.Visible = filter.Items.Count > 1;
            filter.Enabled = !busy;
            diagnostic.Enabled = !busy;
            autoMarkers.Enabled = !busy;
            grid.Enabled = !busy;
            bool canNavigate = !busy && report != null && report.Rows.Any(x => x.CanMark);
            previousIssue.Enabled = canNavigate; nextIssue.Enabled = canNavigate;
            compactCancel.Enabled = busy; details.Enabled = !busy;
        }

        private void PostAdvancedToggle()
        {
            if (busy || advancedTogglePosted || !IsHandleCreated || IsDisposed || Disposing) return;
            advancedTogglePosted = true;
            try
            {
                BeginInvoke((MethodInvoker)(() =>
                {
                    try
                    {
                        if (!busy && Visible && !IsDisposed && !Disposing) SetAdvancedOpen(!advancedOpen);
                    }
                    finally { advancedTogglePosted = false; }
                }));
            }
            catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated)
            {
                advancedTogglePosted = false;
            }
        }

        private void SetAdvancedOpen(bool open)
        {
            if (advancedOpen == open) return;
            Debug.WriteLine("[CH_UI] Advanced tools begin open=" + open);
            advancedOpen = open;
            advancedPane.Visible = open;
            grid.TabStop = !open;
            Debug.WriteLine("[CH_UI] Advanced tools end open=" + open);
        }

        private static bool CanMarkSketch(CheckHoleReportRow row)
        {
            var verdict = CheckHoleUiPolicy.Verdict(row);
            if (verdict != CheckHoleUiVerdict.Ng && verdict != CheckHoleUiVerdict.Review) return false;
            var evidence = row.MissingIntent?.Evidence;
            return evidence == null ? row.CanMark : evidence.Entry.Valid && evidence.Exit.Valid && evidence.FiniteDiameter;
        }

        private static bool CanReviewRule(CheckHoleReportRow row)
        {
            return row?.MissingIntent?.Evidence.CanApprove == true
                && CheckHoleUiPolicy.NeedsUserDecision(CheckHoleUiPolicy.Verdict(row));
        }

        private static bool CanManageSavedRule(CheckHoleReportRow row)
        {
            return row?.MissingIntent?.Evidence.CanApprove == true && !string.IsNullOrEmpty(row.MissingIntent.RuleId);
        }

        private static string RowDetails(CheckHoleReportRow row)
        {
            string source = string.IsNullOrEmpty(row.ReferenceComponent) ? null : "Tham chiếu · " + row.ReferenceComponent.Split('/').Last();
            string target = string.IsNullOrEmpty(row.ActualComponent) ? null : "Đối ứng · " + row.ActualComponent.Split('/').Last();
            var dimensions = new List<string>();
            if (row.DiameterMm is double diameter && diameter > 0)
                dimensions.Add("Ø" + diameter.ToString("0.###", CultureInfo.InvariantCulture) + " mm");
            if (row.OffsetMm is double offset)
                dimensions.Add("Lệch " + offset.ToString("0.000", CultureInfo.InvariantCulture) + " mm");
            if (row.AngleDeg is double angle)
                dimensions.Add("Góc " + angle.ToString("0.000", CultureInfo.InvariantCulture) + "°");
            if (row.ActualCenter != null)
                dimensions.Add("XYZ (mm) " + row.PositionMm);
            string reason = row.MissingIntent?.Reason ?? row.Reason;
            if (row.IsReview && row.MissingIntent?.Evidence.ReviewScope == null &&
                (row.MissingIntent?.Evidence.LocalInterferenceMm3 != null || row.MissingIntent?.Evidence.AdjacentLayerOffsetMm != null))
                reason += " Chưa xác minh được phiên bản lưu để ghi nhớ.";
            return string.Join(Environment.NewLine, new[] { source, target, string.Join(" · ", dimensions), reason }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private void ActivateRow(int index, bool locate, bool toggleGroup = false)
        {
            if (busy || index < 0 || index >= grid.Rows.Count) return;
            var row = grid.Rows[index].DataBoundItem as CheckHoleReportRow;
            if (row == null) return;
            focusedRow = row;
            if (row.IsReviewGroup)
            {
                if (toggleGroup)
                {
                    if (!expandedReviewGroups.Add(row.ReviewGroupKey)) expandedReviewGroups.Remove(row.ReviewGroupKey);
                    ApplyFilter();
                }
                else UpdateActions();
                PreviewSelectionAction?.Invoke(null);
                return;
            }
            UpdateActions();
            if (locate) LocateRow(row);
        }

        private void PostReviewLocate(CheckHoleReportRow row)
        {
            if (!IsHandleCreated || Disposing || IsDisposed) return;
            pendingReviewLocate = row;
            if (reviewLocatePosted) return;
            reviewLocatePosted = true;
            // Let the grid and the task pane finish processing the input first.
            BeginInvoke((MethodInvoker)(() =>
            {
                reviewLocatePosted = false;
                var pending = pendingReviewLocate;
                pendingReviewLocate = null;
                if (!busy && !Disposing && !IsDisposed && Visible && ReferenceEquals(focusedRow, pending)
                    && report != null && report.Rows.Contains(pending))
                {
                    Debug.WriteLine("[CH_UI] Locate review row=" + pending.Id);
                    findAction(pending);
                }
            }));
        }

        private void LocateSelected()
        {
            var rows = SelectedRows();
            LocateRow(rows.Contains(focusedRow) && focusedRow.ActualCenter != null
                ? focusedRow : rows.FirstOrDefault(row => row.ActualCenter != null));
        }

        private void LocateRow(CheckHoleReportRow row)
        {
            if (busy || row?.ActualCenter == null) return;
            SetAdvancedOpen(false);
            if (row.UsesPositionOnlyLocate)
            {
                focusedRow = row;
                PostReviewLocate(row);
            }
            else findAction(row);
        }

        private string FilterKey()
        {
            string text = Convert.ToString(filter.SelectedItem) ?? "";
            int end = text.LastIndexOf(" (", StringComparison.Ordinal);
            return end < 0 ? text : text.Substring(0, end);
        }

        private bool SelectFilter(string key)
        {
            for (int i = 0; i < filter.Items.Count; i++)
            {
                string label = Convert.ToString(filter.Items[i]);
                if (label == key || label.StartsWith(key + " (", StringComparison.Ordinal)) { filter.SelectedIndex = i; return true; }
            }
            return false;
        }

        private void CloseIntentEditor()
        {
            if (intentEditor != null) { gridHost.Controls.Remove(intentEditor); intentEditor.Dispose(); intentEditor = null; }
            grid.Visible = true;
        }

        private void OpenIntentEditor()
        {
            if (busy || IntentDecisionAction == null) return;
            bool review = CanReviewRule(focusedRow);
            if (!review && (!advancedOpen || !CanManageSavedRule(focusedRow))) return;
            var selected = SelectedRows();
            if (selected.Count > 100) return;
            if (!selected.Contains(focusedRow) || selected.Any(r => review ? !CanReviewRule(r) : !CanManageSavedRule(r)))
                selected = new List<CheckHoleReportRow> { focusedRow };
            SetAdvancedOpen(false);
            CloseIntentEditor();
            var ids = selected.Select(r => r.Id).ToArray();
            var editor = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, AutoScroll = true, Padding = new Padding(6), BackColor = TaiTheme.Surface };
            intentEditor = editor;
            int width = Math.Max(130, gridHost.ClientSize.Width - 30);
            Action<string> label = value => editor.Controls.Add(new Label { Text = value, AutoSize = true, MaximumSize = new Size(width, 0) });
            label("Duyệt yêu cầu thiết kế cho " + ids.Length + " vị trí đã chọn · " + report.Configuration);
            foreach (var row in selected)
                label(row.ReferenceComponent + " → " + row.ActualComponent + " · Ø" + row.DiameterMm?.ToString("0.###", CultureInfo.InvariantCulture) + " · " + row.PositionMm + " mm"
                    + (row.MissingIntent.RuleId == null ? "" : " · Quy tắc v" + row.MissingIntent.RuleVersion + ": " + row.MissingIntent.Provenance));
            var decision = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width };
            decision.Items.AddRange(new object[] { "Chưa quyết định", "Part đích bắt buộc có lỗ", "Cho phép lỗ một phía", "Hủy quy tắc đã lưu" });
            decision.SelectedIndex = 0; editor.Controls.Add(decision);
            label("Nguồn đã đối chiếu (bản vẽ / yêu cầu + phiên bản)");
            var source = new TextBox { Width = width, MaxLength = 300 }; editor.Controls.Add(source);
            label("Lý do áp dụng cho tất cả vị trí đã chọn");
            var reason = new TextBox { Width = width, MaxLength = 500 }; editor.Controls.Add(reason);
            var confirm = new CheckBox { Text = "Tôi đã đối chiếu nguồn cho vùng chọn", AutoSize = true, MaximumSize = new Size(width, 0) };
            editor.Controls.Add(confirm);
            label("Hiệu lực 1 năm, hoặc đến khi model/vị trí đổi. Quy tắc chỉ lưu cho người dùng Windows này.");
            var buttons = new FlowLayoutPanel { Width = width, AutoSize = true, WrapContents = true };
            editor.Controls.Add(buttons);
            var save = new Button { Enabled = false };
            var notice = new Label { AutoSize = true, MaximumSize = new Size(width, 0) };
            AddButton(buttons, save, "Lưu quyết định", () =>
            {
                if (!confirm.Checked || decision.SelectedIndex <= 0) return;
                string result = IntentDecisionAction(ids, (MissingHoleDecision)decision.SelectedIndex, source.Text, reason.Text);
                if (result.StartsWith("Đã", StringComparison.Ordinal)) { CloseIntentEditor(); footer.Text = result; }
                else notice.Text = result;
            });
            AddButton(buttons, new Button(), "Quay lại", CloseIntentEditor);
            editor.Controls.Add(notice);
            Action update = () => save.Enabled = !busy && confirm.Checked && decision.SelectedIndex > 0
                && !string.IsNullOrWhiteSpace(source.Text) && !string.IsNullOrWhiteSpace(reason.Text);
            confirm.CheckedChanged += (s, e) => update(); decision.SelectedIndexChanged += (s, e) => update();
            source.TextChanged += (s, e) => update(); reason.TextChanged += (s, e) => update();
            grid.Visible = false;
            gridHost.Controls.Add(editor);
            advancedPane.BringToFront();
        }

        // CG1 diagnostic-only. Display does not select Master, change any
        // production NG decision, or create model geometry.
        private void ShowConnectionGroups()
        {
            if (busy || report == null || report.ConnectionCoverage == null) return;
            CheckHoleConnectionCoverage c = report.ConnectionCoverage;
            using (var dialog = new Form())
            {
                dialog.Text = "CHECK HOLE - Nhóm liên kết (chẩn đoán)";
                dialog.Size = new Size(1150, 580);
                dialog.MinimumSize = new Size(850, 420);
                dialog.StartPosition = FormStartPosition.CenterScreen;
                dialog.Font = new Font("Segoe UI", 9F);
                var description = new Label
                {
                    Dock = DockStyle.Top,
                    Height = 72,
                    Padding = new Padding(10),
                    Text = "Nhóm lỗ đã ghép: " + c.GroupCount
                        + " | NG chưa rõ Master: " + c.NgGroupsWithoutMaster
                        + " | Lỗ chưa ghép: " + c.UnmatchedHoleCount
                        + Environment.NewLine
                        + "Hai đầu trục chỉ là ứng viên hình học, KHÔNG phải vật chủ được xác nhận."
                        + Environment.NewLine
                        + "CG1 chưa kiểm tra quan hệ đối với Part không có lỗ."
                };
                var table = new DataGridView
                {
                    Dock = DockStyle.Fill,
                    ReadOnly = true,
                    AutoGenerateColumns = true,
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    RowHeadersVisible = false,
                    SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                    AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells,
                    DataSource = c.Groups
                };
                dialog.Controls.Add(table);
                dialog.Controls.Add(description);
                dialog.ShowDialog();
            }
        }


        // CG2: diagnostic-only. AABB screening is NOT physical contact or
        // confirmation that a counterpart hole is required. No model edits.
        private void ShowPartRelations()
        {
            if (busy || report == null || report.PartRelations == null) return;
            if (cg25RelationsDialog != null && !cg25RelationsDialog.IsDisposed)
            {
                if (cg25RelationsDialog.WindowState == FormWindowState.Minimized)
                    cg25RelationsDialog.WindowState = FormWindowState.Normal;
                cg25RelationsDialog.Activate();
                return;
            }
            CheckHoleCg2Report c = report.PartRelations;
            var dialog = new Form();
            cg25RelationsDialog = dialog;
            {
                dialog.Text = "CHECK HOLE - Quan hệ Part / CG2 (chẩn đoán)";
                dialog.Size = new Size(1150, 630);
                dialog.MinimumSize = new Size(850, 460);
                dialog.StartPosition = FormStartPosition.CenterScreen;
                dialog.Font = new Font("Segoe UI", 9F);

                var header = new Label
                {
                    Dock = DockStyle.Top,
                    Height = 94,
                    Padding = new Padding(8),
                    Text = "Component có bounding box: " + c.ComponentsWithBounds
                        + " | Part chưa nhận diện lỗ: " + c.ComponentsWithoutDetectedHoles
                        + " | Cặp AABB gần: " + c.RecordedNearbyPairs
                        + " | Ứng viên AABB: " + c.CandidateCount
                        + " | BREP có vật liệu: " + c.BrepSolidEvidenceCount
                        + " | BREP không giao trục: " + c.BrepNoAxisHitCount
                        + " | Chưa xác minh: " + (c.BrepUnknownCount + c.BrepNotTestedCount)
                        + Environment.NewLine
                        + "Độ phủ: " + c.CoverageStatus
                        + " | Đã thử cặp Part: " + c.ComparedComponentPairs
                        + " | Đã thử trục lỗ: " + c.TestedHoleRelations
                        + " | Subassembly container: " + c.SubassemblyContainerCount
                        + " | Part chưa resolve: " + c.UnresolvedLeafOccurrenceCount
                        + Environment.NewLine
                        + "BREP_SOLID_ON_AXIS: chỉ chứng minh có solid trên trục; "
                        + "KHÔNG khẳng định cần lỗ xuyên, không xác định Master, không tạo NG."
                };
                var tabs = new TabControl { Dock = DockStyle.Fill };

                var candidatePage = new TabPage("Ứng viên cần kiểm tra");
                var cg25CandidateGrid = new DataGridView
                {
                    Dock = DockStyle.Fill,
                    ReadOnly = true,
                    AutoGenerateColumns = true,
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    RowHeadersVisible = false,
                    AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells,
                    SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                    // Prioritize physical BREP evidence; retain ALL AABB candidates.
                    // BREP_NO_AXIS_HIT comes last, not deleted (avoid false negatives).
                    DataSource = c.ExpectedHoleCandidates
                        .OrderBy(row => row.MaterialEvidence == "BREP_SOLID_ON_AXIS" ? 0
                            : row.MaterialEvidence == "BREP_NO_AXIS_HIT" ? 2 : 1)
                        .ThenBy(row => row.Id).ToList()
                };
                candidatePage.Controls.Add(cg25CandidateGrid);
                var cg25Tools = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom,
                    Height = 42,
                    WrapContents = false,
                    Padding = new Padding(4)
                };
                var cg25Show = new Button { Text = "Xem Entry/Exit 3D (tạm)", AutoSize = true };
                var cg25Hide = new Button { Text = "Ẩn dấu tạm", AutoSize = true };
                var cg25Notice = new Label
                {
                    Text = "Xanh: Entry | Cam: Exit | Chỉ chẩn đoán",
                    AutoSize = true,
                    Margin = new Padding(12, 9, 2, 0)
                };
                cg25Show.Click += (s, e) =>
                {
                    CheckHoleCg2ExpectedHoleRow selected = cg25CandidateGrid.SelectedRows
                        .Cast<DataGridViewRow>()
                        .Select(x => x.DataBoundItem as CheckHoleCg2ExpectedHoleRow)
                        .FirstOrDefault(x => x != null);
                    if (selected == null)
                    {
                        cg25Notice.Text = "Hãy chọn một Candidate.";
                        return;
                    }
                    cg25Notice.Text = Cg25PreviewAction == null
                        ? "Preview chưa được kết nối với CHECK HOLE."
                        : Cg25PreviewAction(selected.Id);
                    System.Diagnostics.Debug.WriteLine(
                        "[CG25][UI] Candidate=" + selected.Id +
                        " Result=" + cg25Notice.Text);
                    cg25Notice.AutoEllipsis = true;
                    cg25Notice.AutoSize = false;
                    cg25Notice.Width = 410;
                };
                cg25Hide.Click += (s, e) =>
                {
                    if (Cg25ClearPreviewAction != null) Cg25ClearPreviewAction();
                    cg25Notice.Text = "Đã ẩn dấu tạm.";
                };
                cg25Tools.Controls.Add(cg25Show);
                cg25Tools.Controls.Add(cg25Hide);
                cg25Tools.Controls.Add(cg25Notice);
                candidatePage.Controls.Add(cg25Tools);
                // FIX2: detach OpenGL callback before SOLIDWORKS tears down a view.
                dialog.FormClosing += (s, e) =>
                {
                    if (Cg25ClearPreviewAction != null) Cg25ClearPreviewAction();
                };
                dialog.FormClosed += (s, e) =>
                {
                    if (ReferenceEquals(cg25RelationsDialog, dialog))
                        cg25RelationsDialog = null;
                };
                tabs.TabPages.Add(candidatePage);

                var relationPage = new TabPage("Cặp Component gần nhau");
                relationPage.Controls.Add(new DataGridView
                {
                    Dock = DockStyle.Fill,
                    ReadOnly = true,
                    AutoGenerateColumns = true,
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    RowHeadersVisible = false,
                    AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                    SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                    DataSource = c.NearbyPairs
                });
                tabs.TabPages.Add(relationPage);

                if (c.Warnings.Count > 0)
                {
                    var warningPage = new TabPage("Giới hạn dữ liệu");
                    warningPage.Controls.Add(new TextBox
                    {
                        Multiline = true,
                        ReadOnly = true,
                        Dock = DockStyle.Fill,
                        ScrollBars = ScrollBars.Vertical,
                        Text = string.Join(Environment.NewLine, c.Warnings)
                    });
                    tabs.TabPages.Add(warningPage);
                }
                dialog.Controls.Add(tabs);
                dialog.Controls.Add(header);
                // FIX1: ShowDialog locks the SOLIDWORKS graphics window.
                // Show keeps the CG2 table open while users rotate/zoom 3D.
                dialog.Show(this);
            }
        }

        private void ExportReport()
        {
            if (busy || report == null) return;
            string title = report.AssemblyTitle ?? "Assembly";
            foreach (char invalid in Path.GetInvalidFileNameChars()) title = title.Replace(invalid, '_');
            using (var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "CHECK-HOLE-" + title + ".csv", OverwritePrompt = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var rows = showDiagnosticRows ? report.Rows : report.Rows.Where(row => row.NeedsAttention).ToList();
                    CheckHoleCsv.WriteRows(dialog.FileName, report, rows);
                    footer.Text = "Đã xuất " + rows.Count + " dòng kết quả.";
                }
                catch (Exception ex)
                {
                    footer.Text = "Xuất CSV bị lỗi: " + ex.Message;
                    PublishNotice?.Invoke(footer.Text);
                }
            }
        }
    }
}
