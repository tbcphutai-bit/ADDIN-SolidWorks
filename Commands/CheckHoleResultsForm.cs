using System;
using System.Collections.Generic;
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
        internal bool ReviewSlotPair { get; set; }
        internal bool IsReview => ReviewSlotPair || MissingIntent?.Verdict == MissingHoleVerdict.REVIEW_REQUIRED;
        public int? MarkNumber { get; set; }
        public double? DiameterMm { get { return MissingIntent?.Evidence.DiameterMm; } }
        public string PositionMm { get { return MissingIntent?.Evidence.Position.Mm ?? new MissingHolePoint(ActualCenter).Mm; } }
        public string DisplayStatus { get { return MissingIntent?.Verdict == MissingHoleVerdict.ONE_SIDED_OK ? "Một phía OK" : Status == "Xem lại" ? "Cần xem" : Status; } }
        public string DisplayKind { get { return DiameterMm.HasValue && DiameterMm.Value > 0
            ? Kind + " Ø" + DiameterMm.Value.ToString("0.##", CultureInfo.InvariantCulture) : Kind; } }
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
                    : result.Verdict == MissingHoleVerdict.EXISTING_NG_HANDLED ? "NG đã có"
                    : result.Verdict == MissingHoleVerdict.UNVERIFIED ? "Chưa xác minh" : "Xem lại";
                Rows.Add(new CheckHoleReportRow { Id = Rows.Count, Status = status, Kind = "Lỗ đối ứng",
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
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                writer.WriteLine("Assembly,Configuration,Status,Type,Reference component,Actual component,Offset (mm),Angle (deg),Reason,Verdict,Geometry,Design intent,Reason code,Evidence,Coverage,Review priority,Diameter (mm),World X (mm),World Y (mm),World Z (mm),Target local X (mm),Target local Y (mm),Target local Z (mm),Existing NG,Rule id,Rule revision,Rule source,Approved by,Approved UTC,Valid until UTC");
                foreach (CheckHoleReportRow row in report.Rows)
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
        private readonly FlowLayoutPanel advancedTools = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4)
        };
        private readonly Label footer = new Label();
        private readonly Label rowDetails = new Label { Height = 36, Dock = DockStyle.Fill, AutoEllipsis = true };
        private readonly ToolTip tips = new ToolTip();
        private readonly DataGridView grid = new DataGridView();
        private readonly ComboBox filter = new ComboBox();
        private readonly CheckBox diagnostic = new CheckBox();
        private readonly CheckBox autoMarkers = new CheckBox();
        private readonly Button find = new Button();
        private readonly Button selectedMarkers = new Button();
        private readonly Button allMarkers = new Button();
        private readonly Button removeLegacy = new Button();
        private readonly Button connectionGroups = new Button();
        private readonly Button partRelations = new Button();
        private readonly Button intentRules = new Button(), editRule = new Button(), openMissing = new Button(), hidePreview = new Button();
        private readonly Button restoreView = new Button();
        private readonly FlowLayoutPanel reviewControls = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4), Visible = false
        };
        private readonly ComboBox reviewRegionPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 232 };
        private readonly Label reviewProgress = new Label { AutoSize = true, Margin = new Padding(3, 6, 5, 4) };
        private readonly Label reviewPointLabel = new Label { AutoSize = true, Margin = new Padding(3, 6, 5, 4) };
        private readonly Button reviewOverviewButton = new Button(), reviewNextButton = new Button(), reviewSeenButton = new Button();
        private bool reviewCanMark, reviewCanNavigate;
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
        private readonly Button previousIssue = new Button();
        private readonly Button nextIssue = new Button();
        private readonly Button compactCancel = new Button();
        private readonly Button details = new Button();
        private int issueIndex = -1;
        private bool compactMode;
        private readonly Action<bool, bool> runAction;
        private readonly Action cancelAction;
        private readonly Action<CheckHoleReportRow> findAction;
        private readonly Action<IList<int>> markAction;
        private CheckHoleReport report;
        private MissingHoleSnapshot visibleIntent;
        private bool busy;
        private bool advancedOpen;
        private bool updatingAdvancedLayout;
        private bool bindingFilter;
        private bool restoreViewAvailable, detailOpen;
        private CheckHoleReportRow focusedRow;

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
            Font = new Font("Segoe UI", 9.5F);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1200, 720);
            MinimumSize = new Size(940, 560);
            BackColor = TaiTheme.Surface;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Padding = new Padding(2, 4, 2, 4),
                BackColor = TaiTheme.Surface
            };
            detailLayout = layout;
            layout.ColumnStyles.Clear();
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);

            productionHeader.RerunRequested += (s, e) => runAction(diagnostic.Checked, autoMarkers.Checked);
            productionHeader.ExportRequested += (s, e) => ExportReport();
            productionHeader.AdvancedRequested += (s, e) => SetAdvancedOpen(!advancedOpen);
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
            filter.Width = 135;
            filter.Font = new Font("Segoe UI", 9F);
            filter.Items.Add("Vấn đề");
            filter.SelectedIndex = 0;
            filter.SelectedIndexChanged += (s, e) => { if (!bindingFilter) ApplyFilter(true); };
            toolbar.Controls.Add(filter);
            AddButton(toolbar, intentRules, "Xác minh thiết kế…", OpenIntentEditor);
            AddButton(toolbar, restoreView, "Trả lại góc nhìn", () => RestoreViewAction?.Invoke());
            layout.Controls.Add(toolbar, 0, 1);

            reviewRegionPicker.SelectionChangeCommitted += (s, e) =>
                OpenReviewRegionAction?.Invoke(reviewRegionPicker.SelectedIndex - 1);
            reviewControls.Controls.Add(reviewRegionPicker);
            reviewControls.Controls.Add(reviewProgress);
            AddButton(reviewControls, reviewOverviewButton, "Toàn Assembly", () => OpenReviewRegionAction?.Invoke(-1));
            reviewControls.Controls.Add(reviewPointLabel);
            AddButton(reviewControls, reviewNextButton, "Đi tới điểm chưa xem", () => ReviewStepAction?.Invoke(false));
            AddButton(reviewControls, reviewSeenButton, "Đánh dấu đã xem", () => ReviewStepAction?.Invoke(true));
            layout.Controls.Add(reviewControls, 0, 2);

            AddButton(advancedTools, find, "Tìm vị trí", LocateSelected);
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
            autoMarkers.Font = new Font("Segoe UI", 9F);
            autoMarkers.Margin = new Padding(2, 4, 4, 2);

            diagnostic.Text = "Chẩn đoán";
            diagnostic.AutoSize = true;
            diagnostic.Font = new Font("Segoe UI", 9F);
            diagnostic.Margin = new Padding(2, 4, 4, 2);

            var return3d = new Button();
            AddButton(advancedTools, return3d, "Theo dõi 3D", Show3dControls);

            advancedTools.Controls.Add(autoMarkers);
            advancedTools.Controls.Add(diagnostic);
            advancedTools.Visible = false;
            layout.Controls.Add(advancedTools, 0, 3);

            tips.SetToolTip(autoMarkers, "Vẽ sketch 3D thật khi kiểm tra. Sketch sẽ đi theo Assembly khi bạn lưu file.");
            tips.SetToolTip(diagnostic, "Bật đối chiếu chẩn đoán bổ sung và ghi log để kiểm chứng. Không đổi ngưỡng OK/NG.");
            tips.SetToolTip(filter, "Lọc kết quả kiểm tra");
            tips.SetToolTip(find, "Làm sáng (highlight) và xoay khung nhìn 3D đến lỗ đang chọn");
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
            grid.GridColor = TaiTheme.Divider;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersHeight = 28;
            grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Color.FromArgb(231, 238, 248),
                ForeColor = TaiTheme.Text,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Padding = new Padding(2, 1, 2, 1),
                WrapMode = DataGridViewTriState.False
            };
            grid.DefaultCellStyle = new DataGridViewCellStyle
            {
                ForeColor = TaiTheme.Text,
                BackColor = TaiTheme.Surface,
                SelectionBackColor = TaiTheme.AccentSoft,
                SelectionForeColor = TaiTheme.Text,
                Font = new Font("Segoe UI", 9F),
                Padding = new Padding(2, 1, 2, 1)
            };
            grid.RowTemplate.Height = 24;
            grid.ScrollBars = ScrollBars.Both;
            UIHelper.EnableDoubleBuffer(grid);

            AddColumn("MarkNumber", "Số", 34, 28, DataGridViewContentAlignment.MiddleCenter);
            AddColumn("Status", "Trạng thái", 106, 45, DataGridViewContentAlignment.MiddleCenter);
            AddColumn("Kind", "Loại", 95, 60, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("ActualComponent", "Component đối ứng", 120, 75, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("OffsetMm", "Lệch (mm)", 65, 45, DataGridViewContentAlignment.MiddleRight, "0.000");
            AddColumn("DiameterMm", "Ø (mm)", 55, 45, DataGridViewContentAlignment.MiddleRight, "0.###");
            AddColumn("ReferenceComponent", "Component chuẩn", 120, 75, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("PositionMm", "XYZ (mm)", 125, 80, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("Reason", "Diễn giải", 160, 80, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("AngleDeg", "Góc (°)", 60, 45, DataGridViewContentAlignment.MiddleRight, "0.000");
            grid.Columns["Status"].DataPropertyName = "DisplayStatus";
            grid.Columns["Kind"].DataPropertyName = "DisplayKind";
            grid.Columns["Kind"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            SetAdvancedColumnsVisible(false);
            grid.ColumnHeaderMouseClick += (s, e) =>
            {
                if (busy || e.ColumnIndex < 0) return;
                string property = grid.Columns[e.ColumnIndex].DataPropertyName;
                sortDescending = property == sortProperty && !sortDescending;
                sortProperty = property;
                ApplyFilter();
            };

            grid.SelectionChanged += (s, e) => { if (!updatingAdvancedLayout) UpdateActions(); };
            grid.CellMouseClick += (s, e) => { if (e.RowIndex >= 0 && e.Button == MouseButtons.Left) ActivateRow(e.RowIndex, false); };
            grid.CellDoubleClick += (s, e) => ActivateRow(e.RowIndex, true);
            grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.Handled = true;
                e.SuppressKeyPress = true;
                ActivateRow(grid.CurrentRow?.Index ?? -1, true);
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
                switch (CheckHoleUiPolicy.Verdict(row))
                {
                    case CheckHoleUiVerdict.Ng: e.CellStyle.ForeColor = TaiTheme.Danger; break;
                    case CheckHoleUiVerdict.OneSidedOk:
                    case CheckHoleUiVerdict.MatchedOk: e.CellStyle.ForeColor = TaiTheme.Success; break;
                    case CheckHoleUiVerdict.Review: e.CellStyle.ForeColor = TaiTheme.Warning; break;
                    default: e.CellStyle.ForeColor = TaiTheme.TextMuted; break;
                }
                e.CellStyle.SelectionForeColor = e.CellStyle.ForeColor;
            };
            grid.CellToolTipTextNeeded += (s, e) =>
            {
                if (e.RowIndex < 0) return;
                var row = grid.Rows[e.RowIndex].DataBoundItem as CheckHoleReportRow;
                if (row == null) return;
                e.ToolTipText = RowDetails(row);
                if (advancedOpen && row.MissingIntent != null)
                    e.ToolTipText += Environment.NewLine + row.MissingIntent.Evidence.Coverage;
            };
            gridHost.Controls.Add(grid);
            layout.Controls.Add(gridHost, 0, 4);

            footer.AutoSize = true;
            footer.AutoEllipsis = false;
            footer.Font = new Font("Segoe UI", 8.5F);
            footer.ForeColor = TaiTheme.TextMuted;
            footer.Margin = new Padding(0, 6, 0, 0);
            footer.Text = "";
            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rowDetails.Visible = false;
            rowDetails.ForeColor = TaiTheme.TextMuted;
            bottom.Controls.Add(rowDetails, 0, 0);
            bottom.Controls.Add(footer, 0, 1);
            layout.Controls.Add(bottom, 0, 5);

            compactLayout.Dock = DockStyle.Fill;
            compactLayout.ColumnCount = 1;
            compactLayout.RowCount = 3;
            compactLayout.Padding = new Padding(8);
            compactLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            compactLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            compactLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            compactSummary.Dock = DockStyle.Fill;
            compactSummary.AutoSize = true;
            compactSummary.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            compactSummary.ForeColor = TaiTheme.Text;
            compactLayout.Controls.Add(compactSummary, 0, 0);

            currentIssue.Dock = DockStyle.Fill;
            currentIssue.Font = new Font("Segoe UI", 9F);
            currentIssue.ForeColor = TaiTheme.Text;
            currentIssue.Padding = new Padding(0, 6, 0, 0);
            compactLayout.Controls.Add(currentIssue, 0, 1);

            var navigation = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            AddButton(navigation, previousIssue, "← Lỗi trước", () => NavigateIssue(-1));
            AddButton(navigation, nextIssue, "Lỗi tiếp →", () => NavigateIssue(1));
            AddButton(navigation, details, "Chi tiết", ShowDetails);
            AddButton(navigation, openMissing, "Lỗ đối ứng", () => { ShowDetails(); SetAdvancedOpen(true); SelectFilter("Lỗ đối ứng"); });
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
                rowDetails.MaximumSize = new Size(w, 0);
                toolbar.MaximumSize = new Size(w, 0);
                reviewControls.MaximumSize = new Size(w, 0);
                reviewRegionPicker.Width = Math.Min(232, w - 6);
                advancedTools.MaximumSize = new Size(w, 0);
                productionHeader.MaximumSize = new Size(Math.Max(80, detailLayout?.ClientSize.Width ?? ClientSize.Width), 0);
                compactSummary.MaximumSize = new Size(Math.Max(80, (compactLayout?.ClientSize.Width ?? ClientSize.Width) - 12), 0);
                currentIssue.MaximumSize = new Size(Math.Max(80, (compactLayout?.ClientSize.Width ?? ClientSize.Width) - 12), 0);
            };
            SizeChanged += (s, e) => updateWrapWidths();
            updateWrapWidths();
            UpdateActions();
        }

        public void Show3dControls()
        {
            CloseIntentEditor();
            compactMode = true;
            detailLayout.Visible = false;
            compactLayout.Visible = true;
            if (!TopLevel) { MinimumSize = Size.Empty; return; }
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
            compactMode = false;
            compactLayout.Visible = false;
            detailLayout.Visible = true;
            if (!TopLevel) return;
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
            button.Font = new Font("Segoe UI", 9F);
            button.Padding = new Padding(5, 2, 5, 2);
            button.Margin = new Padding(0, 0, 4, 4);
            button.Click += (s, e) => action();
            parent.Controls.Add(button);
        }

        private void AddColumn(string property, string title, int width, int minWidth, DataGridViewContentAlignment alignment, string format = null)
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
            if (format != null) column.DefaultCellStyle.Format = format;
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
            CloseIntentEditor();
            report = null;
            visibleIntent = null;
            focusedRow = null;
            issueIndex = -1;
            currentIssue.Text = "";
            footer.Text = "";
            productionHeader.SetCounts(null, null);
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
                detailOpen = false;
                CloseIntentEditor();
            }
            report = value;
            if (value == null) SetReviewProgress(Array.Empty<string>(), -1, 0, 0, null, false, false);
            visibleIntent = value?.MissingIntent;
            productionHeader.SetCounts(CheckHoleUiPolicy.FromReport(value),
                value == null ? null : value.AssemblyTitle + " · " + value.Configuration, value?.IntentRuleNotice, value?.EngineSeconds ?? 0);
            compactSummary.Text = value != null ? value.Summary : "";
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
            reviewControls.Visible = total > 0;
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
            reviewPointLabel.Text = point ?? "";
            reviewPointLabel.Visible = point != null;
            reviewOverviewButton.Visible = currentIndex >= 0;
            reviewSeenButton.Visible = currentIndex >= 0;
            UpdateReviewActions();
        }

        private void UpdateReviewActions()
        {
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
            string previous = FilterKey();

            bindingFilter = true;
            filter.BeginUpdate();
            try
            {
                filter.Items.Clear();
                filter.Items.Add("Vấn đề");
                if (ng > 0) filter.Items.Add("NG (" + ng + ")");
                if (review > 0) filter.Items.Add("Cần xem (" + review + ")");
                if (advancedOpen)
                {
                    filter.Items.Add("Tất cả (" + report.Rows.Count + ")");
                    if (report.MissingIntent?.Rows.Count > 0) filter.Items.Add("Lỗ đối ứng (" + report.MissingIntent.Rows.Count + ")");
                    if (report.MissingIntent?.Unverified > 0) filter.Items.Add("Chưa xác minh (" + report.MissingIntent.Unverified + ")");
                }

                if (!SelectFilter(previous)) filter.SelectedIndex = 0;
            }
            finally
            {
                filter.EndUpdate();
                bindingFilter = false;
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
            IEnumerable<CheckHoleReportRow> rows = report.Rows;
            if (string.IsNullOrEmpty(selected) || selected == "Vấn đề")
                rows = rows.Where(x => x.Status == "NG" || x.IsReview);
            else if (selected == "Lỗ đối ứng") rows = rows.Where(x => x.MissingIntent != null);
            else if (selected == "Cần xem") rows = rows.Where(x => x.IsReview);
            else if (selected != "Tất cả") rows = rows.Where(x => x.Status == selected);
            var property = sortProperty == null ? null : typeof(CheckHoleReportRow).GetProperty(sortProperty);
            if (property == null) rows = rows.OrderBy(x => CheckHoleUiPolicy.Priority(CheckHoleUiPolicy.Verdict(x)));
            else rows = sortDescending ? rows.OrderByDescending(x => property.GetValue(x, null)) : rows.OrderBy(x => property.GetValue(x, null));
            var visible = rows.ToList();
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
            if (lostFocus && refreshPreview && !busy) PreviewSelectionAction?.Invoke(null);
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
            selectedMarkers.Enabled = !busy && rows.Any(CanMarkSketch);
            allMarkers.Enabled = !busy && report != null && report.Rows.Any(CanMarkSketch);
            removeLegacy.Enabled = !busy && report != null && RemoveLegacyMarkersAction != null;
            connectionGroups.Enabled = !busy && report != null && report.ConnectionCoverage != null;
            partRelations.Enabled = !busy && report != null && report.PartRelations != null;
            intentRules.Visible = !busy && IntentDecisionAction != null && CanReviewRule(focusedRow);
            restoreView.Visible = !busy && restoreViewAvailable;
            editRule.Visible = advancedOpen && !busy && IntentDecisionAction != null && CanManageSavedRule(focusedRow);
            rowDetails.Visible = !busy && focusedRow != null;
            rowDetails.Text = focusedRow == null ? "" : detailOpen ? RowDetails(focusedRow)
                : string.Join(" → ", new[] { focusedRow.ReferenceComponent, focusedRow.ActualComponent }.Where(x => !string.IsNullOrEmpty(x)));
            tips.SetToolTip(rowDetails, rowDetails.Text);
            openMissing.Enabled = !busy && report?.MissingIntent?.Rows.Count > 0;
            hidePreview.Enabled = !busy;
            productionHeader.SetBusy(busy);
            advancedTools.Enabled = !busy;
            filter.Visible = filter.Items.Count > 1;
            filter.Enabled = !busy;
            diagnostic.Enabled = !busy;
            autoMarkers.Enabled = !busy;
            grid.Enabled = !busy;
            bool canNavigate = !busy && report != null && report.Rows.Any(x => x.CanMark);
            previousIssue.Enabled = canNavigate; nextIssue.Enabled = canNavigate;
            compactCancel.Enabled = busy; details.Enabled = !busy;
        }

        private void SetAdvancedOpen(bool open)
        {
            if (advancedOpen == open || updatingAdvancedLayout) return;
            updatingAdvancedLayout = true;
            detailLayout.SuspendLayout();
            advancedTools.SuspendLayout();
            grid.SuspendLayout();
            try
            {
                advancedOpen = open;
                advancedTools.Visible = open;
                productionHeader.SetAdvancedOpen(open);
                SetAdvancedColumnsVisible(open);
                string previous = FilterKey();
                UpdateFilterItems();
                if (previous != FilterKey()) ApplyFilter(true);
                else UpdateActions();
            }
            finally
            {
                grid.ResumeLayout(false);
                advancedTools.ResumeLayout(false);
                detailLayout.ResumeLayout(true);
                updatingAdvancedLayout = false;
            }
        }

        private void SetAdvancedColumnsVisible(bool visible)
        {
            // Opening the tools changes the presentation of the existing rows.
            // Leave the data source, selection, vertical scroll and sort intact.
            foreach (string key in new[] { "DiameterMm", "ReferenceComponent", "ActualComponent", "OffsetMm", "AngleDeg", "Reason", "PositionMm" })
                grid.Columns[key].Visible = visible;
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
            return string.Join(" → ", new[] { row.ReferenceComponent, row.ActualComponent }.Where(x => !string.IsNullOrEmpty(x)))
                + Environment.NewLine + row.Reason;
        }

        private void ActivateRow(int index, bool showDetail)
        {
            if (busy || index < 0 || index >= grid.Rows.Count) return;
            var row = grid.Rows[index].DataBoundItem as CheckHoleReportRow;
            if (row == null) return;
            bool newRow = !ReferenceEquals(focusedRow, row);
            focusedRow = row;
            detailOpen = showDetail;
            UpdateActions();
            if (row.ActualCenter != null && (!showDetail || newRow)) findAction(row);
            else PreviewSelectionAction?.Invoke(row);
        }

        private void LocateSelected()
        {
            CheckHoleReportRow row = SelectedRows().FirstOrDefault();
            if (!busy && row != null) findAction(row);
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
            grid.Visible = false; gridHost.Controls.Add(editor); editor.BringToFront();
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
                    CheckHoleCsv.Write(dialog.FileName, report);
                    footer.Text = "Đã xuất toàn bộ " + report.Rows.Count + " dòng kết quả.";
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
