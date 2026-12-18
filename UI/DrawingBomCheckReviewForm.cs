using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ADDIN.Commands;

namespace ADDIN.UI
{
    // Reviewing a completed Drawing check never starts another check or reads a DXF.
    internal sealed class DrawingBomCheckReviewForm : Form
    {
        private readonly DrawingBatchCheckResult result;
        private readonly Action<DrawingCheckItemResult, DrawingBomFieldResult> navigate;
        private readonly Func<IList<SharedUnitMergeRequest>, SharedUnitMergeExecutionSummary> mergeHandler;
        private readonly Action<string, string> inspectHandler;
        private readonly Func<string, DrawingAibanTableSnapshot> readAibanTableHandler;
        private readonly Func<DirectAibanTableEditRequest, DirectAibanTableEditOutcome> directEditHandler;
        private readonly DataGridView drawingItems = Grid("drawingItems");
        private readonly DataGridView drawingFields = Grid("drawingFields");
        private readonly Label selectedDrawing = TextLabel("Chọn bản vẽ để xem kết quả.", true);
        private readonly Label selectedSubtext = TextLabel("", false);
        private readonly Label itemCountBadge = new Label();
        private readonly Label calloutHeader = new Label();
        private readonly TextBox calloutBody = new TextBox
        {
            ReadOnly = true, Multiline = true, WordWrap = true,
            ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None
        };
        private readonly Label calloutFooter = new Label();
        private readonly Label status = TextLabel("", false);
        private readonly Panel calloutCard = new Panel();
        private readonly Panel detailBanner = new Panel();
        private readonly ModernButton openDrawing = Button("Mở bản vẽ", true, 126);
        private readonly ModernButton location = Button("Đến vị trí", false, 116);
        private readonly ModernButton editAibanButton = Button("Sửa bảng 合番...", false, 150);
        private readonly ModernButton mergeSharedButton = Button("Gom bản vẽ chung...", false, 182);
        private readonly ModernButton report = Button("Xuất Excel", false, 128);
        private readonly FilterPillButton pillAll;
        private readonly FilterPillButton pillOk;
        private readonly FilterPillButton pillNg;
        private readonly FilterPillButton pillWarning;
        private readonly Dictionary<DrawingCheckItemResult, ItemDisplayMeta> itemMeta =
            new Dictionary<DrawingCheckItemResult, ItemDisplayMeta>();
        private DrawingBomCheckStatus? activeFilter;
        private bool selecting;
        private bool exportingReport;
        private bool autoMergePrompted;
        private DataGridView keyboardGrid;
        private CompletedCheckReviewForm.ReviewKeyboardHook keyboardHook;

        internal string ReportButtonText => report.Text;
        internal bool IsReportButtonEnabled => report.Enabled;
        internal string StatusMessage => status.Text;

        internal DrawingCheckItemResult SelectedItem
        {
            get { return drawingItems.CurrentRow?.Tag as DrawingCheckItemResult; }
        }

        internal DrawingBomFieldResult SelectedField
        {
            get { return drawingFields.CurrentRow?.Tag as DrawingBomFieldResult; }
        }

        internal DrawingBomCheckReviewForm(DrawingBatchCheckResult completed,
            Action<DrawingCheckItemResult, DrawingBomFieldResult> openLocation)
            : this(completed, openLocation, null, null, null, null)
        {
        }

        internal DrawingBomCheckReviewForm(DrawingBatchCheckResult completed,
            Action<DrawingCheckItemResult, DrawingBomFieldResult> openLocation,
            Func<IList<SharedUnitMergeRequest>, SharedUnitMergeExecutionSummary> mergeSharedUnits,
            Action<string, string> openForInspect = null)
            : this(completed, openLocation, mergeSharedUnits, openForInspect, null, null)
        {
        }

        internal DrawingBomCheckReviewForm(DrawingBatchCheckResult completed,
            Action<DrawingCheckItemResult, DrawingBomFieldResult> openLocation,
            Func<IList<SharedUnitMergeRequest>, SharedUnitMergeExecutionSummary> mergeSharedUnits,
            Action<string, string> openForInspect,
            Func<string, DrawingAibanTableSnapshot> readAibanTable,
            Func<DirectAibanTableEditRequest, DirectAibanTableEditOutcome> applyDirectTableEdit)
        {
            result = completed ?? throw new ArgumentNullException(nameof(completed));
            navigate = openLocation;
            mergeHandler = mergeSharedUnits;
            inspectHandler = openForInspect;
            readAibanTableHandler = readAibanTable;
            directEditHandler = applyDirectTableEdit;
            Name = "DrawingBomCheckReviewForm";
            Text = "TAI TOOL — KẾT QUẢ CHECK DRAWING";
            Size = new Size(1300, 820);
            MinimumSize = new Size(1020, 640);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            ForeColor = TaiTheme.Text;
            BackColor = TaiTheme.Page;
            DoubleBuffered = true;
            KeyPreview = true;

            ConfigureGrids();
            keyboardGrid = drawingItems;
            drawingItems.Enter += (sender, args) => keyboardGrid = drawingItems;
            drawingFields.Enter += (sender, args) => keyboardGrid = drawingFields;

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(12, 10, 12, 8),
                BackColor = TaiTheme.Page
            };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

            // 1. Top Header Card (Style C: Modern SaaS Inspector Ribbon)
            var ribbonCard = CreateCardPanel(new Padding(12, 6, 12, 6));
            var ribbon = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 136));
            ribbon.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var brandPanel = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            brandPanel.Paint += PaintBrandHeader;
            ribbon.Controls.Add(brandPanel, 0, 0);

            var filterBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = new Padding(0, 9, 8, 0)
            };

            pillAll = new FilterPillButton("Tổng", result.TotalSelected, null, TaiTheme.Accent, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
            pillOk = new FilterPillButton("OK", result.OkCount, DrawingBomCheckStatus.OK, TaiTheme.Success, TaiTheme.SuccessSoft, TaiTheme.SuccessBorder);
            pillNg = new FilterPillButton("NG", result.NgCount, DrawingBomCheckStatus.NG, TaiTheme.Danger, TaiTheme.DangerSoft, TaiTheme.DangerBorder);
            pillWarning = new FilterPillButton("Cần xem lại", result.WarningCount, DrawingBomCheckStatus.Warning, TaiTheme.Warning, TaiTheme.WarningSoft, TaiTheme.WarningBorder);

            pillAll.Click += (s, e) => ApplyFilter(null);
            pillOk.Click += (s, e) => ApplyFilter(activeFilter == DrawingBomCheckStatus.OK ? (DrawingBomCheckStatus?)null : DrawingBomCheckStatus.OK);
            pillNg.Click += (s, e) => ApplyFilter(activeFilter == DrawingBomCheckStatus.NG ? (DrawingBomCheckStatus?)null : DrawingBomCheckStatus.NG);
            pillWarning.Click += (s, e) => ApplyFilter(activeFilter == DrawingBomCheckStatus.Warning ? (DrawingBomCheckStatus?)null : DrawingBomCheckStatus.Warning);

            // Right-to-left flow needs the buttons in reverse display order.
            filterBar.Controls.Add(pillWarning);
            filterBar.Controls.Add(pillNg);
            filterBar.Controls.Add(pillOk);
            filterBar.Controls.Add(pillAll);
            ribbon.Controls.Add(filterBar, 1, 0);

            var reportWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Padding = new Padding(4, 9, 0, 9), Margin = Padding.Empty };
            report.Name = "report";
            report.Height = 34;
            report.Dock = DockStyle.Top;
            reportWrap.Controls.Add(report);
            ribbon.Controls.Add(reportWrap, 2, 0);

            ribbonCard.Controls.Add(ribbon);
            root.Controls.Add(ribbonCard, 0, 0);

            // 2. Main Workbench (Left Master Card + Right Inspector Card)
            var workbench = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 10, 0, 0),
                BackColor = TaiTheme.Page
            };
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38F));
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62F));

            // Left Master Card (Drawing đã kiểm tra)
            var itemCard = CreateCardPanel(new Padding(1));
            itemCard.Margin = new Padding(0, 0, 9, 0);
            var itemPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            itemPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            itemPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Style C Dark Navy Banner for Left Header
            var itemHeader = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(30, 41, 59), // Slate-800 Dark Navy
                Margin = Padding.Empty,
                Padding = new Padding(26, 0, 12, 0)
            };
            itemHeader.Paint += PaintLeftHeader;

            var itemTitle = TextLabel("DANH SÁCH ĐÃ KIỂM TRA", true);
            itemTitle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            itemTitle.ForeColor = Color.White;

            itemCountBadge.AutoSize = false;
            itemCountBadge.Dock = DockStyle.Right;
            itemCountBadge.Width = 190;
            itemCountBadge.TextAlign = ContentAlignment.MiddleRight;
            itemCountBadge.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            itemCountBadge.ForeColor = Color.FromArgb(203, 213, 225); // Slate-300
            itemCountBadge.BackColor = Color.Transparent;

            itemHeader.Controls.Add(itemTitle);
            itemHeader.Controls.Add(itemCountBadge);

            var itemGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 6), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            itemGridWrap.Controls.Add(drawingItems);
            itemPane.Controls.Add(itemHeader, 0, 0);
            itemPane.Controls.Add(itemGridWrap, 0, 1);
            itemCard.Controls.Add(itemPane);
            workbench.Controls.Add(itemCard, 0, 0);

            // Right Inspector Card
            var detailCard = CreateCardPanel(new Padding(1));
            detailCard.Margin = Padding.Empty;
            var detailPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = TaiTheme.Surface,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            detailPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 158));
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

            // Selected Drawing Header Banner (Style C Dark Navy)
            detailBanner.Dock = DockStyle.Fill;
            detailBanner.BackColor = Color.FromArgb(30, 41, 59); // Slate-800 Dark Navy
            detailBanner.Padding = new Padding(26, 10, 144, 8);
            detailBanner.Margin = Padding.Empty;
            UIHelper.EnableDoubleBuffer(detailBanner);
            detailBanner.Paint += PaintDetailBanner;
            detailBanner.Resize += (s, e) => detailBanner.Invalidate();

            selectedDrawing.Name = "selectedDrawing";
            selectedDrawing.Dock = DockStyle.Top;
            selectedDrawing.Height = 24;
            selectedDrawing.Font = new Font("Segoe UI", 11.5F, FontStyle.Bold);
            selectedDrawing.ForeColor = Color.White;
            selectedDrawing.AutoEllipsis = true;
            selectedDrawing.BackColor = Color.Transparent;

            selectedSubtext.Dock = DockStyle.Fill;
            selectedSubtext.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            selectedSubtext.ForeColor = Color.FromArgb(148, 163, 184); // Slate-400
            selectedSubtext.AutoEllipsis = true;
            selectedSubtext.BackColor = Color.Transparent;

            detailBanner.Controls.Add(selectedSubtext);
            detailBanner.Controls.Add(selectedDrawing);
            detailPane.Controls.Add(detailBanner, 0, 0);

            var fieldGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            fieldGridWrap.Controls.Add(drawingFields);
            detailPane.Controls.Add(fieldGridWrap, 0, 1);

            // Executive Callout Card for Field Details
            var calloutWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 12, 6), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            calloutCard.Dock = DockStyle.Fill;
            calloutCard.Padding = new Padding(20, 10, 16, 10);
            calloutCard.BackColor = TaiTheme.WarningSoft;
            UIHelper.EnableDoubleBuffer(calloutCard);
            calloutCard.Paint += PaintCalloutCard;
            calloutCard.Resize += (s, e) => calloutCard.Invalidate();

            calloutHeader.Dock = DockStyle.Top;
            calloutHeader.Height = 24;
            calloutHeader.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            calloutHeader.ForeColor = TaiTheme.Danger;
            calloutHeader.BackColor = Color.Transparent;
            calloutHeader.AutoEllipsis = true;

            calloutBody.Dock = DockStyle.Fill;
            calloutBody.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            calloutBody.ForeColor = TaiTheme.Text;
            calloutBody.BackColor = TaiTheme.WarningSoft;

            calloutFooter.Dock = DockStyle.Bottom;
            calloutFooter.Height = 24;
            calloutFooter.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            calloutFooter.ForeColor = TaiTheme.TextMuted;
            calloutFooter.BackColor = Color.Transparent;
            calloutFooter.AutoEllipsis = true;

            calloutCard.Controls.Add(calloutBody);
            calloutCard.Controls.Add(calloutHeader);
            calloutCard.Controls.Add(calloutFooter);
            calloutWrap.Controls.Add(calloutCard);
            detailPane.Controls.Add(calloutWrap, 0, 2);

            // Bottom Action Bar inside Right Inspector Card
            var actionFooter = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(250, 251, 253),
                Padding = new Padding(12, 8, 16, 8),
                Margin = Padding.Empty
            };
            actionFooter.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, 0, actionFooter.Width, 0);
            };
            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Left,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            openDrawing.Name = "openDrawing";
            location.Name = "location";
            editAibanButton.Name = "editAibanButton";
            editAibanButton.NormalColor = TaiTheme.Surface;
            editAibanButton.BorderColor = TaiTheme.AccentBorder;
            editAibanButton.ForeColor = TaiTheme.Accent;
            mergeSharedButton.Name = "mergeSharedButton";
            mergeSharedButton.NormalColor = TaiTheme.AccentSoft;
            mergeSharedButton.BorderColor = TaiTheme.AccentBorder;
            mergeSharedButton.ForeColor = TaiTheme.Accent;
            actions.Controls.Add(openDrawing);
            actions.Controls.Add(location);
            actions.Controls.Add(editAibanButton);
            actions.Controls.Add(mergeSharedButton);

            var hintLabel = TextLabel("Nhấp đúp vào dòng để đến vị trí trên bản vẽ", false);
            hintLabel.Dock = DockStyle.Fill;
            hintLabel.TextAlign = ContentAlignment.MiddleRight;
            hintLabel.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            hintLabel.ForeColor = TaiTheme.TextMuted;
            hintLabel.BackColor = Color.Transparent;

            actionFooter.Controls.Add(hintLabel);
            actionFooter.Controls.Add(actions);
            detailPane.Controls.Add(actionFooter, 0, 3);

            detailCard.Controls.Add(detailPane);
            workbench.Controls.Add(detailCard, 1, 0);
            root.Controls.Add(workbench, 0, 1);

            // 3. Footer Status Bar
            var statusWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Page, Padding = new Padding(6, 4, 6, 0), Margin = Padding.Empty };
            status.Name = "reviewStatus";
            status.Text = result.Message;
            status.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            status.ForeColor = TaiTheme.TextMuted;
            status.AutoEllipsis = true;
            statusWrap.Controls.Add(status);
            root.Controls.Add(statusWrap, 0, 2);

            Controls.Add(root);

            drawingItems.CurrentCellChanged += (sender, args) =>
            {
                drawingItems.Invalidate();
                SelectItem();
            };
            drawingFields.CurrentCellChanged += (sender, args) =>
            {
                drawingFields.Invalidate();
                SelectField();
            };
            drawingFields.CellDoubleClick += (sender, args) => { if (args.RowIndex >= 0) NavigateSelected(true); };
            drawingItems.CellDoubleClick += (sender, args) => { if (args.RowIndex >= 0) NavigateSelected(false); };
            drawingItems.CellToolTipTextNeeded += (sender, args) =>
            {
                if (args.RowIndex >= 0 && drawingItems.Rows[args.RowIndex].Tag is DrawingCheckItemResult)
                    args.ToolTipText = BuildItemTooltip((DrawingCheckItemResult)drawingItems.Rows[args.RowIndex].Tag);
            };
            drawingFields.CellToolTipTextNeeded += (sender, args) =>
            {
                if (args.RowIndex >= 0 && drawingFields.Rows[args.RowIndex].Tag is DrawingBomFieldResult)
                    args.ToolTipText = ((DrawingBomFieldResult)drawingFields.Rows[args.RowIndex].Tag).Message;
            };
            openDrawing.Click += (sender, args) => NavigateSelected(false);
            location.Click += (sender, args) => NavigateSelected(true);
            editAibanButton.Click += (sender, args) => OpenDirectAibanTableEditor();
            mergeSharedButton.Click += (sender, args) => OpenSharedMergeDialog();
            report.Click += (sender, args) => OpenReport();
            UpdateReportButtonState();
            UpdateMergeButtonState();
            UpdateEditAibanButtonState();

            UpdateFilterPills();
            DisplayResults();

            Shown += (sender, args) =>
            {
                if (drawingItems.Rows.Count > 0)
                {
                    drawingItems.Focus();
                }
                if (!autoMergePrompted &&
                    mergeHandler != null &&
                    result.SharedMergeGroups != null &&
                    result.SharedMergeGroups.Count > 0)
                {
                    autoMergePrompted = true;
                    BeginInvoke((Action)OpenSharedMergeDialog);
                }
            };
        }

        private void ConfigureGrids()
        {
            // Left Master Grid
            drawingItems.Columns.Add("Status", "Kết quả");
            drawingItems.Columns.Add("Item", "BOM");
            drawingItems.Columns.Add("Part", "Số chi tiết");
            drawingItems.Columns.Add("Drawing", "Assembly / Chi tiết");
            drawingItems.Columns[0].Width = 120;
            drawingItems.Columns[1].Width = 68;
            drawingItems.Columns[1].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            drawingItems.Columns[1].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            drawingItems.Columns[2].Width = 84;
            drawingItems.Columns[2].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            drawingItems.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            drawingItems.Columns[3].DefaultCellStyle.ForeColor = TaiTheme.Text;

            // Right Inspector Grid
            drawingFields.Columns.Add("Status", "Kết quả");
            drawingFields.Columns.Add("Field", "Nội dung kiểm tra");
            drawingFields.Columns.Add("Bom", "Đối chiếu với");
            drawingFields.Columns.Add("Drawing", "Trên bản vẽ");
            drawingFields.Columns[0].Width = 120;
            drawingFields.Columns[1].Width = 182;
            drawingFields.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            drawingFields.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            drawingFields.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            drawingFields.Columns[2].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            drawingFields.Columns[3].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            drawingFields.Columns[3].FillWeight = 135;
            drawingFields.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders;

            drawingItems.CellPainting += PaintGridCell;
            drawingFields.CellPainting += PaintGridCell;
        }

        private void ApplyFilter(DrawingBomCheckStatus? filter)
        {
            if (activeFilter == filter) return;
            activeFilter = filter;
            UpdateFilterPills();
            DisplayResults();
        }

        private void UpdateFilterPills()
        {
            pillAll.IsActive = activeFilter == null;
            pillOk.IsActive = activeFilter == DrawingBomCheckStatus.OK;
            pillNg.IsActive = activeFilter == DrawingBomCheckStatus.NG;
            pillWarning.IsActive = activeFilter == DrawingBomCheckStatus.Warning;
        }

        internal void PositionOnScreen(Rectangle workingArea)
        {
            StartPosition = FormStartPosition.Manual;
            Width = Math.Min(Width, workingArea.Width);
            Height = Math.Min(Height, workingArea.Height);
            Left = workingArea.Left + Math.Max(0, (workingArea.Width - Width) / 2);
            Top = workingArea.Top + Math.Max(0, (workingArea.Height - Height) / 2);
        }

        private void DisplayResults()
        {
            selecting = true;
            try
            {
                drawingItems.Rows.Clear();
                var allItems = result.Items.Where(item => item != null).ToList();
                BuildItemDisplayMetadata(allItems);

                bool hasAnyPartNumber = allItems.Any(it => !string.IsNullOrWhiteSpace(it.PartNumber));
                drawingItems.Columns[2].Visible = hasAnyPartNumber;

                var filtered = activeFilter == null
                    ? allItems
                    : allItems.Where(item => item.Status == activeFilter.Value).ToList();

                foreach (DrawingCheckItemResult item in filtered)
                {
                    ItemDisplayMeta meta;
                    if (!itemMeta.TryGetValue(item, out meta))
                        meta = new ItemDisplayMeta { PrimaryName = GetItemPrimaryName(item), DrawingFileName = Path.GetFileName(item.DrawingPath ?? "") };

                    string cellText = string.IsNullOrWhiteSpace(meta.Subtitle)
                        ? meta.PrimaryName
                        : meta.PrimaryName + " — " + meta.Subtitle;

                    int index = drawingItems.Rows.Add(ReviewStatusText(item.Status), item.BomItemNumber,
                        item.PartNumber, cellText);
                    drawingItems.Rows[index].Tag = item;
                    drawingItems.Rows[index].Height = string.IsNullOrWhiteSpace(meta.Subtitle) ? 38 : 52;
                    ColorRow(drawingItems.Rows[index], item.Status, false);
                }

                int distinctDrawingCount = filtered
                    .Select(it => NormalizePathKey(it.DrawingPath))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();

                if (activeFilter == null)
                {
                    itemCountBadge.Text = (distinctDrawingCount > 0 && distinctDrawingCount < filtered.Count)
                        ? (filtered.Count + " mục · " + distinctDrawingCount + " bản vẽ")
                        : (filtered.Count + " mục");
                }
                else
                {
                    itemCountBadge.Text = filtered.Count + " / " + allItems.Count + " mục";
                }

                if (drawingItems.Rows.Count > 0)
                    drawingItems.CurrentCell = drawingItems.Rows[0].Cells[0];
            }
            finally { selecting = false; }
            SelectItem();
        }

        private void SelectItem()
        {
            if (selecting) return;
            DrawingCheckItemResult item = SelectedItem;
            selecting = true;
            bool itemsHadFocus = drawingItems.Focused;
            try
            {
                drawingFields.Rows.Clear();
                if (item == null)
                {
                    drawingFields.Columns[3].HeaderText = "Trên bản vẽ";
                    selectedDrawing.Text = activeFilter == null
                        ? "Chưa có mục nào được xử lý."
                        : "Không có mục nào trong bộ lọc này.";
                    selectedSubtext.Text = "Chọn bộ lọc khác trên thanh thống kê để xem danh sách.";
                }
                else
                {
                    ItemDisplayMeta meta;
                    if (!itemMeta.TryGetValue(item, out meta))
                        meta = new ItemDisplayMeta { PrimaryName = GetItemPrimaryName(item), DrawingFileName = Path.GetFileName(item.DrawingPath ?? "") };

                    drawingFields.Columns[3].HeaderText = meta.IsSharedConsumer && !string.IsNullOrWhiteSpace(meta.DrawingFileName)
                        ? ("Trên bản vẽ chung (" + meta.DrawingFileName + ")")
                        : "Trên bản vẽ";

                    if (!string.IsNullOrWhiteSpace(item.PartNumber) &&
                        !string.Equals(item.PartNumber, meta.PrimaryName, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedDrawing.Text = item.PartNumber + "   ·   " + meta.PrimaryName;
                    }
                    else if (!string.IsNullOrWhiteSpace(item.BomItemNumber))
                    {
                        selectedDrawing.Text = "BOM " + item.BomItemNumber + "   ·   " + meta.PrimaryName;
                    }
                    else
                    {
                        selectedDrawing.Text = meta.PrimaryName;
                    }

                    string drwSummary;
                    if (meta.IsSharedConsumer && !string.IsNullOrWhiteSpace(meta.DrawingFileName))
                    {
                        drwSummary = "Dùng chung bản vẽ: " + meta.DrawingFileName +
                            (!string.IsNullOrWhiteSpace(meta.PeerSummary) ? " (" + meta.PeerSummary + ")" : "");
                    }
                    else if (meta.IsSharedPrimary && !string.IsNullOrWhiteSpace(meta.DrawingFileName))
                    {
                        drwSummary = "Bản vẽ chung: " + meta.DrawingFileName +
                            (!string.IsNullOrWhiteSpace(meta.PeerSummary) ? " (" + meta.PeerSummary + ")" : "");
                    }
                    else if (!string.IsNullOrWhiteSpace(meta.DrawingFileName))
                    {
                        drwSummary = "Bản vẽ: " + meta.DrawingFileName;
                    }
                    else
                    {
                        drwSummary = "Chưa có bản vẽ";
                    }

                    int errors = item.Fields.Count(field => field?.Status == DrawingBomCheckStatus.NG);
                    int warnings = item.Fields.Count(field => field?.Status == DrawingBomCheckStatus.Warning);
                    int matches = item.Fields.Count(field => field?.Status == DrawingBomCheckStatus.OK);
                    selectedSubtext.Text = drwSummary + "   ·   " + errors + " sai lệch · " + warnings + " cần xem lại · " + matches + " khớp";
                }
                detailBanner.Invalidate();

                openDrawing.Enabled = item != null && navigate != null && !string.IsNullOrWhiteSpace(item.DrawingPath);
                UpdateEditAibanButtonState();
                if (item != null)
                {
                    foreach (DrawingBomFieldResult field in item.Fields.Where(field => field != null))
                    {
                        int index = drawingFields.Rows.Add(ReviewStatusText(field.Status), ReviewFieldText(field),
                            field.BomValue, field.DrawingValue);
                        drawingFields.Rows[index].Tag = field;
                        ColorRow(drawingFields.Rows[index], field.Status, true);
                    }
                    DataGridViewRow first = drawingFields.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                        ((DrawingBomFieldResult)row.Tag).Status == DrawingBomCheckStatus.NG)
                        ?? drawingFields.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                        ((DrawingBomFieldResult)row.Tag).Status == DrawingBomCheckStatus.Warning)
                        ?? drawingFields.Rows.Cast<DataGridViewRow>().FirstOrDefault();
                    if (first != null) drawingFields.CurrentCell = first.Cells[0];
                }
            }
            finally
            {
                selecting = false;
                if (itemsHadFocus && !drawingItems.Focused)
                {
                    drawingItems.Focus();
                }
            }
            SelectField();
        }

        private void SelectField()
        {
            if (selecting) return;
            DrawingCheckItemResult item = SelectedItem;
            DrawingBomFieldResult field = SelectedField;
            location.Enabled = item != null && field != null && navigate != null
                && !string.IsNullOrWhiteSpace(item.DrawingPath);

            if (field == null)
            {
                calloutHeader.Text = "Thông tin bản vẽ";
                calloutHeader.ForeColor = TaiTheme.TextMuted;
                calloutBody.Text = item == null ? "Không có kết quả để hiển thị." : item.Note;
                calloutBody.BackColor = CalloutFill(item?.Status ?? DrawingBomCheckStatus.OK);
                calloutFooter.Text = "";
                calloutCard.Invalidate();
                return;
            }

            DrawingBomCheckStatus st = field.Status;
            string friendlySource = ExcelDrawingCheckExporter.FormatReadableSource(field.Source);
            if (st == DrawingBomCheckStatus.NG)
            {
                calloutHeader.Text = "Sai lệch · " + ReviewFieldText(field);
                calloutHeader.ForeColor = TaiTheme.Danger;
            }
            else if (st == DrawingBomCheckStatus.Warning)
            {
                calloutHeader.Text = IsFlatSideField(field) ? "Chưa xác minh được mặt trải" : "Cần xem lại · " + ReviewFieldText(field);
                calloutHeader.ForeColor = TaiTheme.Warning;
            }
            else if (st == DrawingBomCheckStatus.NotApplicable)
            {
                calloutHeader.Text = "Không áp dụng · " + ReviewFieldText(field);
                calloutHeader.ForeColor = TaiTheme.TextMuted;
            }
            else
            {
                calloutHeader.Text = "Đã đối chiếu · " + ReviewFieldText(field);
                calloutHeader.ForeColor = TaiTheme.Success;
            }

            calloutBody.Text = field.Message;
            calloutBody.BackColor = CalloutFill(st);
            calloutBody.Select(0, 0);
            calloutBody.ScrollToCaret();
            calloutFooter.Text = !string.IsNullOrWhiteSpace(field.DrawingViewName)
                ? "Hình chiếu " + field.DrawingViewName
                : "Nguồn " + friendlySource;

            calloutCard.Invalidate();
        }

        private static bool IsFlatSideField(DrawingBomFieldResult field)
        {
            return field.Source == "DRAWING_FLAT_SIDE" || field.Source == "DRAWING_FLAT_SIDE_API_ERROR";
        }

        private static string ReviewFieldText(DrawingBomFieldResult field)
        {
            return IsFlatSideField(field) ? "Mặt trải (表 / ウラ)" : field.FieldName;
        }

        private void NavigateSelected(bool atField)
        {
            DrawingCheckItemResult item = SelectedItem;
            DrawingBomFieldResult field = atField ? SelectedField : null;
            if (item == null || navigate == null || string.IsNullOrWhiteSpace(item.DrawingPath)
                || (atField && field == null)) return;
            try
            {
                navigate(item, field);
                status.ForeColor = TaiTheme.TextMuted;
                status.Text = atField ? "Đã hướng tới vị trí " + field.FieldName + " trên Drawing."
                    : "Đã mở Drawing " + Path.GetFileName(item.DrawingPath) + ".";
            }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Không mở được Drawing: " + ex.Message;
            }
        }

        private bool HasExistingReportFile()
        {
            return result != null &&
                   !string.IsNullOrWhiteSpace(result.ReportPath) &&
                   File.Exists(result.ReportPath);
        }

        private void UpdateReportButtonState()
        {
            if (IsDisposed) return;
            bool hasFile = HasExistingReportFile();
            bool hasItems = result != null && result.Items != null && result.Items.Count > 0;
            report.Text = exportingReport ? "Đang xuất..." : (hasFile ? "Mở báo cáo" : "Xuất Excel");
            report.Enabled = !exportingReport && (hasFile || hasItems);
        }

        private void UpdateMergeButtonState()
        {
            if (IsDisposed) return;
            int count = result?.SharedMergeGroups?.Count ?? 0;
            bool show = count > 0 && mergeHandler != null;
            mergeSharedButton.Visible = show;
            mergeSharedButton.Enabled = show;
            mergeSharedButton.Text = count > 0
                ? ("Gom bản vẽ chung (" + count + ")...")
                : "Gom bản vẽ chung...";
        }

        private void UpdateEditAibanButtonState()
        {
            if (IsDisposed) return;
            DrawingCheckItemResult item = SelectedItem;
            bool show = directEditHandler != null &&
                item != null &&
                !string.IsNullOrWhiteSpace(item.DrawingPath) &&
                IsAssemblyReviewItem(item);
            editAibanButton.Visible = show;
            editAibanButton.Enabled = show;
        }

        private static bool IsAssemblyReviewItem(DrawingCheckItemResult item)
        {
            if (item == null) return false;
            if (item.IsSharedUnitConsumer || !string.IsNullOrWhiteSpace(item.Goban))
                return true;
            if (!string.IsNullOrWhiteSpace(item.PartPath) &&
                item.PartPath.Trim().EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase))
                return true;
            return item.Fields.Any(f =>
                f != null && !string.IsNullOrWhiteSpace(f.FieldName) &&
                f.FieldName.StartsWith("ASM:", StringComparison.OrdinalIgnoreCase));
        }

        private void OpenDirectAibanTableEditor()
        {
            if (IsDisposed || directEditHandler == null) return;
            DrawingCheckItemResult selected = SelectedItem;
            if (selected == null || string.IsNullOrWhiteSpace(selected.DrawingPath) || !IsAssemblyReviewItem(selected))
                return;

            string targetDrawingPath = selected.DrawingPath;
            string normTarget = NormalizePathKey(targetDrawingPath);
            DrawingCheckItemResult baseItem = result.Items.FirstOrDefault(it =>
                it != null && !it.IsSharedUnitConsumer &&
                string.Equals(NormalizePathKey(it.DrawingPath), normTarget, StringComparison.OrdinalIgnoreCase)) ?? selected;

            var catalog = (result.BomUnitCatalog != null && result.BomUnitCatalog.Count > 0)
                ? result.BomUnitCatalog
                : result.Items.Where(IsAssemblyReviewItem).Select(it => new SharedUnitMergeMember
                {
                    BomRowIndex = it.BomRowIndex,
                    BomItemNumber = it.BomItemNumber,
                    ComponentName = GetItemPrimaryName(it),
                    AssemblyPath = it.PartPath ?? "",
                    DrawingPath = it.DrawingPath ?? "",
                    Goban = it.Goban ?? ""
                }).ToList();

            SharedUnitMergeMember baseCatalogMember = catalog.FirstOrDefault(m =>
                m != null && !string.IsNullOrWhiteSpace(m.DrawingPath) &&
                string.Equals(NormalizePathKey(m.DrawingPath), normTarget, StringComparison.OrdinalIgnoreCase))
                ?? catalog.FirstOrDefault(m =>
                    m != null && string.Equals(m.ComponentName, GetItemPrimaryName(baseItem), StringComparison.OrdinalIgnoreCase));

            string baseCompName = GetItemPrimaryName(baseItem);
            string baseGoban = !string.IsNullOrWhiteSpace(baseItem.Goban)
                ? baseItem.Goban.Trim()
                : (baseCatalogMember?.Goban ?? "");
            string baseSig = baseCatalogMember?.ComponentSignature ?? "";

            DrawingAibanTableSnapshot snapshot;
            try
            {
                snapshot = readAibanTableHandler != null
                    ? readAibanTableHandler(targetDrawingPath)
                    : BuildFallbackTableSnapshot(baseItem, targetDrawingPath, baseGoban, baseCatalogMember);
            }
            catch (Exception readEx)
            {
                MessageBox.Show(this, "Không đọc được bảng 合番 từ bản vẽ:\n" + readEx.Message,
                    "CHỈNH SỬA BẢNG 合番", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            DirectAibanTableEditRequest editRequest;
            using (var dlg = new DrawingAibanTableEditorDialog(
                targetDrawingPath,
                baseCompName,
                baseGoban,
                baseSig,
                snapshot,
                catalog,
                inspectHandler))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.ResultRequest == null)
                    return;
                editRequest = dlg.ResultRequest;
            }

            Cursor previousCursor = Cursor.Current;
            try
            {
                editAibanButton.Enabled = false;
                status.ForeColor = TaiTheme.TextMuted;
                status.Text = "Đang ghi bảng 合番 / 重量 / 数量 từ BOM và lưu " + Path.GetFileName(targetDrawingPath) + "...";
                if (Visible)
                {
                    Cursor.Current = Cursors.WaitCursor;
                    status.Refresh();
                }

                DirectAibanTableEditOutcome outcome = directEditHandler(editRequest);
                RefreshAfterMerge();

                if (outcome != null && !outcome.Succeeded)
                {
                    status.ForeColor = TaiTheme.Warning;
                    status.Text = "Lỗi khi cập nhật bảng: " + outcome.Error;
                    MessageBox.Show(this, "Không cập nhật được bảng 合番:\n" + outcome.Error,
                        "CHỈNH SỬA BẢNG 合番 — LỖI", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                string file = Path.GetFileName(targetDrawingPath);
                int rowCnt = editRequest.Rows.Count;
                int bakCnt = outcome?.MovedBackupFiles?.Count ?? 0;
                var msg = new System.Text.StringBuilder();
                msg.AppendLine("Đã cập nhật bảng trên " + file + " (" + rowCnt + " dòng theo BOM) và lưu thành công.");
                if (bakCnt > 0)
                    msg.AppendLine("• Đã cất " + bakCnt + " file bản vẽ thừa vào _Backup_DaGom\\*.SLDDRW.bak.");
                if (outcome != null && outcome.Warnings.Count > 0)
                {
                    foreach (string w in outcome.Warnings)
                        msg.AppendLine("⚠ " + w);
                }

                status.ForeColor = (outcome != null && outcome.Warnings.Count > 0) ? TaiTheme.Warning : TaiTheme.Success;
                status.Text = "Đã lưu bảng " + file + " (" + rowCnt + " dòng" + (bakCnt > 0 ? ", cất " + bakCnt + " file .bak" : "") + ").";

                MessageBox.Show(this, msg.ToString().TrimEnd(),
                    "CHỈNH SỬA BẢNG 合番",
                    MessageBoxButtons.OK,
                    (outcome != null && outcome.Warnings.Count > 0) ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Lỗi khi ghi bảng 合番: " + ex.Message;
                MessageBox.Show(this, "Không thể ghi bảng 合番:\n" + ex.Message,
                    "CHỈNH SỬA BẢNG 合番 — LỖI", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (Visible)
                    Cursor.Current = previousCursor;
                if (!IsDisposed)
                {
                    UpdateEditAibanButtonState();
                    UpdateMergeButtonState();
                    UpdateReportButtonState();
                }
            }
        }

        private static DrawingAibanTableSnapshot BuildFallbackTableSnapshot(
            DrawingCheckItemResult baseItem,
            string drawingPath,
            string baseGoban,
            SharedUnitMergeMember baseMember)
        {
            var snap = new DrawingAibanTableSnapshot
            {
                DrawingPath = drawingPath ?? ""
            };
            if (!string.IsNullOrWhiteSpace(baseGoban))
            {
                string w = baseMember?.Weight ?? "";
                string q = !string.IsNullOrWhiteSpace(baseMember?.EffectiveQuantity) ? baseMember.EffectiveQuantity : "1";
                snap.SourceWeightText = w;
                snap.Rows.Add(new DrawingAibanTableRowInput
                {
                    Goban = baseGoban,
                    WeightText = w,
                    QuantityText = q,
                    IsBaseRow = true,
                    SourceMember = baseMember
                });
            }
            return snap;
        }

        private void OpenSharedMergeDialog()
        {
            if (IsDisposed || mergeHandler == null || result?.SharedMergeGroups == null || result.SharedMergeGroups.Count == 0)
                return;

            List<SharedUnitMergeRequest> requests;
            using (var dlg = new SharedUnitDrawingMergeDialog(result.SharedMergeGroups, inspectHandler))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedRequests.Count == 0)
                    return;
                requests = dlg.SelectedRequests.ToList();
            }

            Cursor previousCursor = Cursor.Current;
            try
            {
                mergeSharedButton.Enabled = false;
                status.ForeColor = TaiTheme.TextMuted;
                status.Text = "Đang gom bản vẽ dùng chung và cập nhật bảng 合番...";
                if (Visible)
                {
                    Cursor.Current = Cursors.WaitCursor;
                    status.Refresh();
                }

                SharedUnitMergeExecutionSummary summary = mergeHandler(requests);
                if (summary != null && summary.SucceededCount > 0)
                    result.ReportPath = "";

                RefreshAfterMerge();

                if (summary != null)
                {
                    var msg = new System.Text.StringBuilder();
                    msg.AppendLine("Đã xử lý xong " + summary.Outcomes.Count + " nhóm bản vẽ dùng chung:");
                    msg.AppendLine("• Thành công: " + summary.SucceededCount + " · Lỗi: " + summary.FailedCount);
                    msg.AppendLine("• Đã cất " + summary.TotalBackedUpFiles + " file bản vẽ thừa vào _Backup_DaGom\\*.SLDDRW.bak");
                    foreach (SharedUnitMergeGroupOutcome o in summary.Outcomes)
                    {
                        if (o == null) continue;
                        if (!o.Succeeded)
                            msg.AppendLine("✗ " + Path.GetFileName(o.BaseDrawingPath ?? "") + ": " + o.Error);
                        else
                        {
                            msg.AppendLine("✓ " + Path.GetFileName(o.BaseDrawingPath ?? "") + (o.TableUpdated ? " (đã cập nhật bảng & lưu)" : " (bảng đã khớp, đã lưu)"));
                            foreach (string w in o.Warnings)
                                msg.AppendLine("   ⚠ " + w);
                        }
                    }

                    status.ForeColor = summary.FailedCount > 0 ? TaiTheme.Warning : TaiTheme.Success;
                    status.Text = "Đã gom " + summary.SucceededCount + "/" + summary.Outcomes.Count +
                        " nhóm bản vẽ dùng chung · Cất " + summary.TotalBackedUpFiles + " file vào _Backup_DaGom\\*.bak.";

                    MessageBox.Show(this, msg.ToString().TrimEnd(),
                        "GOM BẢN VẼ DÙNG CHUNG (共通図)",
                        MessageBoxButtons.OK,
                        summary.FailedCount > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Lỗi khi gom bản vẽ dùng chung: " + ex.Message;
                MessageBox.Show(this, "Không thể thực hiện gom bản vẽ dùng chung:\n" + ex.Message,
                    "GOM BẢN VẼ DÙNG CHUNG — LỖI", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (Visible)
                    Cursor.Current = previousCursor;
                if (!IsDisposed)
                {
                    UpdateMergeButtonState();
                    UpdateReportButtonState();
                }
            }
        }

        private void RefreshAfterMerge()
        {
            if (IsDisposed || result == null) return;
            pillAll.SetCount(result.TotalSelected);
            pillOk.SetCount(result.OkCount);
            pillNg.SetCount(result.NgCount);
            pillWarning.SetCount(result.WarningCount);
            UpdateFilterPills();
            DisplayResults();
            UpdateMergeButtonState();
            UpdateEditAibanButtonState();
            UpdateReportButtonState();
        }

        private void OpenReport()
        {
            TriggerReportAction(null, true, Visible);
        }

        internal bool TriggerReportAction(
            Action<DrawingBatchCheckResult, string> customExporter = null,
            bool openAfterExport = false,
            bool showErrorDialog = false)
        {
            if (exportingReport || IsDisposed || result == null)
                return false;

            // Nếu đã tạo báo cáo hợp lệ trước đó, chỉ mở lại file hiện có, không tạo file trùng lặp
            if (HasExistingReportFile())
            {
                UpdateReportButtonState();
                if (openAfterExport)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(result.ReportPath) { UseShellExecute = true });
                        status.ForeColor = TaiTheme.TextMuted;
                        status.Text = "Đã mở báo cáo Excel: " + Path.GetFileName(result.ReportPath);
                    }
                    catch (Exception ex)
                    {
                        status.ForeColor = TaiTheme.Warning;
                        status.Text = "Đã lưu báo cáo nhưng không mở được: " + ex.Message;
                        if (showErrorDialog && !IsDisposed)
                        {
                            MessageBox.Show(this,
                                "Đã có file báo cáo tại:\n" + result.ReportPath + "\n\nNhưng không thể mở tự động:\n" + ex.Message,
                                "CHECK DRAWING — MỞ BÁO CÁO",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Warning);
                        }
                        return false;
                    }
                }
                else
                {
                    status.ForeColor = TaiTheme.TextMuted;
                    status.Text = "Báo cáo Excel đã sẵn sàng: " + Path.GetFileName(result.ReportPath);
                }
                return true;
            }

            if (result.Items == null || result.Items.Count == 0)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Không có dữ liệu kết quả để xuất Excel.";
                UpdateReportButtonState();
                return false;
            }

            exportingReport = true;
            UpdateReportButtonState();
            status.ForeColor = TaiTheme.TextMuted;
            status.Text = "Đang xuất báo cáo Excel từ kết quả hiện tại...";
            Cursor previousCursor = Cursor.Current;
            if (Visible)
            {
                Cursor.Current = Cursors.WaitCursor;
                report.Refresh();
                status.Refresh();
            }

            string targetPath = "";
            try
            {
                targetPath = ExcelDrawingCheckExporter.ResolveDefaultReportPath(result);
                if (customExporter != null)
                {
                    customExporter(result, targetPath);
                }
                else
                {
                    ExcelDrawingCheckExporter.ExportToFile(result, targetPath);
                }

                if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
                    throw new IOException("File báo cáo Excel chưa được tạo tại đường dẫn đích.");

                result.ReportPath = targetPath;
                if (!IsDisposed)
                {
                    status.ForeColor = TaiTheme.Success;
                    status.Text = "Đã xuất báo cáo Excel: " + Path.GetFileName(result.ReportPath);
                }

                if (openAfterExport && !IsDisposed)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(result.ReportPath) { UseShellExecute = true });
                    }
                    catch (Exception openEx)
                    {
                        status.ForeColor = TaiTheme.Warning;
                        status.Text = "Đã xuất Excel nhưng không mở tự động được: " + openEx.Message;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(targetPath) && !File.Exists(targetPath))
                    result.ReportPath = "";

                if (!IsDisposed)
                {
                    status.ForeColor = TaiTheme.Warning;
                    status.Text = "Không thể xuất Excel: " + ex.Message;
                    if (showErrorDialog)
                    {
                        MessageBox.Show(this,
                            "Không thể xuất báo cáo Excel:\n" + ex.Message,
                            "CHECK DRAWING — LỖI XUẤT EXCEL",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                    }
                }
                return false;
            }
            finally
            {
                exportingReport = false;
                if (Visible)
                    Cursor.Current = previousCursor;
                if (!IsDisposed)
                    UpdateReportButtonState();
            }
        }

        internal static string StatusText(DrawingBomCheckStatus value)
        {
            if (value == DrawingBomCheckStatus.Warning) return "Warning";
            if (value == DrawingBomCheckStatus.NotApplicable) return "N/A";
            return value.ToString();
        }

        private static string ReviewStatusText(DrawingBomCheckStatus value)
        {
            return value == DrawingBomCheckStatus.Warning ? "Cần xem lại" : StatusText(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            keyboardHook = new CompletedCheckReviewForm.ReviewKeyboardHook(this, MoveReviewSelection);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            keyboardHook?.Dispose();
            keyboardHook = null;
            base.OnHandleDestroyed(e);
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (!calloutBody.ContainsFocus && keyboardGrid?.CanFocus == true)
                keyboardGrid.Focus();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (MoveReviewSelection(e.KeyData, IntPtr.Zero))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            base.OnKeyDown(e);
        }

        private bool MoveReviewSelection(Keys keyData, IntPtr window)
        {
            if ((keyData != Keys.Up && keyData != Keys.Down) ||
                calloutBody.ContainsFocus || ActiveControl == calloutBody ||
                (window != IntPtr.Zero && calloutBody.IsHandleCreated && window == calloutBody.Handle))
                return false;
            var grid = drawingFields.ContainsFocus ? drawingFields
                : drawingItems.ContainsFocus ? drawingItems : keyboardGrid ?? drawingItems;
            if (grid.Rows.Count == 0) return true;

            keyboardGrid = grid;
            int current = grid.CurrentCell?.RowIndex ?? -1;
            int next = current < 0 ? (keyData == Keys.Down ? 0 : grid.Rows.Count - 1)
                : Math.Max(0, Math.Min(grid.Rows.Count - 1, current + (keyData == Keys.Down ? 1 : -1)));
            int column = grid.CurrentCell?.ColumnIndex ?? 0;
            grid.CurrentCell = grid.Rows[next].Cells[column];
            grid.Rows[next].Selected = true;
            if (!grid.Focused && grid.CanFocus) grid.Focus();
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (calloutBody.Focused)
                return base.ProcessCmdKey(ref msg, keyData);
            Keys keyCode = keyData & Keys.KeyCode;

            if (MoveReviewSelection(keyData, msg.HWnd)) return true;
            if (keyCode == Keys.Left)
            {
                if (drawingFields.Focused && drawingItems.Rows.Count > 0)
                {
                    drawingItems.Focus();
                    return true;
                }
            }
            else if (keyCode == Keys.Right)
            {
                if (drawingItems.Focused && drawingFields.Rows.Count > 0)
                {
                    drawingFields.Focus();
                    return true;
                }
            }
            else if (keyCode == Keys.Enter)
            {
                if (drawingFields.Focused)
                {
                    NavigateSelected(true);
                    return true;
                }
                else if (drawingItems.Focused)
                {
                    NavigateSelected(false);
                    return true;
                }
            }
            else if (keyCode == Keys.Escape)
            {
                Close();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private static void ColorRow(DataGridViewRow row, DrawingBomCheckStatus value, bool isFieldGrid)
        {
            // Keep row surfaces clean white so 18-50 rows remain easy on the eyes; status pill carries the hue.
            row.DefaultCellStyle.BackColor = TaiTheme.Surface;
            row.DefaultCellStyle.SelectionBackColor = TaiTheme.AccentSoft;
            row.DefaultCellStyle.SelectionForeColor = TaiTheme.Text;

            Color statusColor = value == DrawingBomCheckStatus.NG ? TaiTheme.Danger
                : value == DrawingBomCheckStatus.Warning ? TaiTheme.Warning
                : value == DrawingBomCheckStatus.NotApplicable ? TaiTheme.TextMuted : TaiTheme.Success;
            row.Cells[0].Style.ForeColor = statusColor;

            if (isFieldGrid && value != DrawingBomCheckStatus.OK && value != DrawingBomCheckStatus.NotApplicable && row.Cells.Count > 3)
            {
                row.Cells[3].Style.ForeColor = statusColor;
                row.Cells[3].Style.SelectionForeColor = statusColor;
                row.Cells[3].Style.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            }
        }

        private void PaintBrandHeader(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            Rectangle iconRect = new Rectangle(2, 6, 36, 36);
            TaiTheme.FillRound(g, iconRect, 8, TaiTheme.Accent, TaiTheme.Accent);
            using (var pen = new Pen(Color.White, 2.5F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(pen, new[]
                {
                    new Point(iconRect.X + 9, iconRect.Y + 18),
                    new Point(iconRect.X + 15, iconRect.Y + 24),
                    new Point(iconRect.X + 27, iconRect.Y + 12)
                });
            }

            using (var titleFont = new Font("Segoe UI", 12F, FontStyle.Bold))
            using (var subFont = new Font("Segoe UI", 9F, FontStyle.Regular))
            {
                TextRenderer.DrawText(g, "CHECK DRAWING", titleFont, new Point(48, 5), TaiTheme.Text,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                string subText = result.Canceled
                    ? "Đã dừng giữa chừng · Đối chiếu BOM & Bản vẽ"
                    : "Kết quả đối chiếu BOM & Bản vẽ kỹ thuật";
                TextRenderer.DrawText(g, subText, subFont, new Point(49, 27), TaiTheme.TextMuted,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
        }

        private void PaintLeftHeader(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            // Cyan Accent Pill
            int pillX = 14;
            int pillH = 18;
            int pillY = (44 - pillH) / 2;
            using (var brush = new SolidBrush(Color.FromArgb(56, 189, 248))) // Cyan-400
                g.FillRectangle(brush, pillX, pillY, 3.5F, pillH);
        }

        private void PaintDetailBanner(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            // Cyan Accent Pill
            int pillX = 14;
            int pillH = 26;
            int pillY = (detailBanner.Height - pillH) / 2;
            using (var brush = new SolidBrush(Color.FromArgb(56, 189, 248))) // Cyan-400
                g.FillRectangle(brush, pillX, pillY, 3.5F, pillH);

            DrawingCheckItemResult item = SelectedItem;
            if (item == null) return;

            Rectangle badgeRect = new Rectangle(detailBanner.Width - 130, (detailBanner.Height - 28) / 2, 116, 28);
            DrawStatusPill(g, badgeRect, item.Status);
        }

        private void PaintCalloutCard(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            DrawingBomCheckStatus currentStatus = SelectedField?.Status
                ?? SelectedItem?.Status
                ?? DrawingBomCheckStatus.OK;

            Color fill = CalloutFill(currentStatus);
            Color border = currentStatus == DrawingBomCheckStatus.NG ? TaiTheme.DangerBorder
                : currentStatus == DrawingBomCheckStatus.Warning ? TaiTheme.WarningBorder
                : currentStatus == DrawingBomCheckStatus.NotApplicable ? Color.FromArgb(210, 210, 210)
                : TaiTheme.SuccessBorder;
            Color stripe = currentStatus == DrawingBomCheckStatus.NG ? TaiTheme.Danger
                : currentStatus == DrawingBomCheckStatus.Warning ? TaiTheme.Warning
                : currentStatus == DrawingBomCheckStatus.NotApplicable ? TaiTheme.TextMuted
                : TaiTheme.Success;

            e.Graphics.Clear(TaiTheme.Surface);
            Rectangle rect = new Rectangle(0, 0, calloutCard.Width - 1, calloutCard.Height - 1);
            TaiTheme.FillRound(g, rect, 8, fill, border);

            // Left solid accent bar (5px thick)
            using (var stripeBrush = new SolidBrush(stripe))
            {
                g.FillRectangle(stripeBrush, new Rectangle(1, 6, 5, Math.Max(4, calloutCard.Height - 12)));
            }
        }

        private static Color CalloutFill(DrawingBomCheckStatus status)
        {
            return status == DrawingBomCheckStatus.NG ? TaiTheme.DangerSoft
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.WarningSoft
                : status == DrawingBomCheckStatus.NotApplicable ? Color.FromArgb(245, 245, 245)
                : TaiTheme.SuccessSoft;
        }

        private void PaintGridCell(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            var grid = sender as DataGridView;
            if (grid == null) return;

            bool isSelected = (e.State & DataGridViewElementStates.Selected) == DataGridViewElementStates.Selected;

            if (e.ColumnIndex == 0)
            {
                e.PaintBackground(e.CellBounds, true);

                // Left accent indicator on selected row
                if (isSelected)
                {
                    using (var accentBrush = new SolidBrush(TaiTheme.Accent))
                        e.Graphics.FillRectangle(accentBrush, e.CellBounds.X, e.CellBounds.Y, 3.5F, e.CellBounds.Height);
                }

                DrawingBomCheckStatus cellStatus = DrawingBomCheckStatus.OK;
                object tag = grid.Rows[e.RowIndex].Tag;
                if (tag is DrawingCheckItemResult itemTag) cellStatus = itemTag.Status;
                else if (tag is DrawingBomFieldResult fieldTag) cellStatus = fieldTag.Status;

                int pillW = Math.Min(108, e.CellBounds.Width - 10);
                int pillH = 24;
                Rectangle pillRect = new Rectangle(
                    e.CellBounds.X + (e.CellBounds.Width - pillW) / 2,
                    e.CellBounds.Y + (e.CellBounds.Height - pillH) / 2,
                    pillW,
                    pillH);

                DrawStatusPill(e.Graphics, pillRect, cellStatus);
                e.Handled = true;
                return;
            }

            if (ReferenceEquals(grid, drawingItems) && e.ColumnIndex == 3)
            {
                DrawingCheckItemResult item = grid.Rows[e.RowIndex].Tag as DrawingCheckItemResult;
                if (item == null) return;

                ItemDisplayMeta meta;
                if (!itemMeta.TryGetValue(item, out meta))
                    meta = new ItemDisplayMeta { PrimaryName = GetItemPrimaryName(item), DrawingFileName = Path.GetFileName(item.DrawingPath ?? "") };

                e.PaintBackground(e.CellBounds, true);
                using (var pen = new Pen(grid.GridColor))
                {
                    e.Graphics.DrawLine(pen, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right - 1, e.CellBounds.Bottom - 1);
                }

                int leftPad = 8;
                int rightPad = 8;
                int contentX = e.CellBounds.X + leftPad;
                int contentW = Math.Max(20, e.CellBounds.Width - leftPad - rightPad);

                using (var primaryFont = new Font("Segoe UI", 10F, FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 8.5F, FontStyle.Regular))
                using (var badgeFont = new Font("Segoe UI", 8F, FontStyle.Bold))
                {
                    if (string.IsNullOrWhiteSpace(meta.Subtitle))
                    {
                        Rectangle textRect = new Rectangle(contentX, e.CellBounds.Y, contentW, e.CellBounds.Height);
                        TextRenderer.DrawText(e.Graphics, meta.PrimaryName, primaryFont, textRect, TaiTheme.Text,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                    }
                    else
                    {
                        int badgeW = 0;
                        int badgeGap = 6;
                        if (!string.IsNullOrWhiteSpace(meta.BadgeText))
                        {
                            Size badgeSize = TextRenderer.MeasureText(e.Graphics, meta.BadgeText, badgeFont, Size.Empty,
                                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                            badgeW = badgeSize.Width + 14;
                            if (contentW - badgeW - badgeGap >= 80)
                            {
                                Rectangle badgeRect = new Rectangle(
                                    e.CellBounds.Right - rightPad - badgeW,
                                    e.CellBounds.Y + 6,
                                    badgeW,
                                    20);
                                TaiTheme.Prepare(e.Graphics);
                                TaiTheme.FillRound(e.Graphics, badgeRect, 10, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
                                TextRenderer.DrawText(e.Graphics, meta.BadgeText, badgeFont, badgeRect, TaiTheme.Accent,
                                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                            }
                            else
                            {
                                badgeW = 0;
                            }
                        }

                        int titleW = badgeW > 0 ? (contentW - badgeW - badgeGap) : contentW;
                        Rectangle titleRect = new Rectangle(contentX, e.CellBounds.Y + 6, titleW, 20);
                        TextRenderer.DrawText(e.Graphics, meta.PrimaryName, primaryFont, titleRect, TaiTheme.Text,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

                        Color subColor = meta.SubtitleColor == SubtitleTone.Danger ? TaiTheme.Danger
                            : meta.SubtitleColor == SubtitleTone.Warning ? TaiTheme.Warning
                            : meta.SubtitleColor == SubtitleTone.Accent ? TaiTheme.Accent
                            : TaiTheme.TextMuted;
                        Rectangle subRect = new Rectangle(contentX, e.CellBounds.Y + 28, contentW, 18);
                        TextRenderer.DrawText(e.Graphics, meta.Subtitle, subFont, subRect, subColor,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                    }
                }

                e.Handled = true;
            }
        }

        private static void DrawStatusPill(Graphics g, Rectangle bounds, DrawingBomCheckStatus status)
        {
            TaiTheme.Prepare(g);
            Color fill = status == DrawingBomCheckStatus.NG ? TaiTheme.DangerSoft
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.WarningSoft
                : status == DrawingBomCheckStatus.NotApplicable ? Color.FromArgb(245, 245, 245)
                : TaiTheme.SuccessSoft;
            Color border = status == DrawingBomCheckStatus.NG ? TaiTheme.DangerBorder
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.WarningBorder
                : status == DrawingBomCheckStatus.NotApplicable ? Color.FromArgb(210, 210, 210)
                : TaiTheme.SuccessBorder;
            Color fg = status == DrawingBomCheckStatus.NG ? TaiTheme.Danger
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.Warning
                : status == DrawingBomCheckStatus.NotApplicable ? TaiTheme.TextMuted
                : TaiTheme.Success;

            TaiTheme.FillRound(g, bounds, bounds.Height / 2, fill, border);

            int dotSize = 7;
            int dotX = bounds.X + 10;
            int dotY = bounds.Y + (bounds.Height - dotSize) / 2;
            using (var brush = new SolidBrush(fg))
                g.FillEllipse(brush, dotX, dotY, dotSize, dotSize);

            Rectangle textRect = new Rectangle(dotX + dotSize + 4, bounds.Y, bounds.Width - (dotSize + 16), bounds.Height);
            using (var font = new Font("Segoe UI", 9F, FontStyle.Bold))
            {
                TextRenderer.DrawText(g, ReviewStatusText(status), font, textRect, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
        }

        private static Panel CreateCardPanel(Padding padding)
        {
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Surface,
                Padding = padding,
                Margin = Padding.Empty
            };
            UIHelper.EnableDoubleBuffer(card);
            card.Paint += (s, e) =>
            {
                e.Graphics.Clear(TaiTheme.Page);
                TaiTheme.Prepare(e.Graphics);
                Rectangle frame = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
                TaiTheme.FillRound(e.Graphics, frame, 8, TaiTheme.Surface, TaiTheme.Border);
            };
            card.Resize += (s, e) => card.Invalidate();
            return card;
        }

        private static DataGridView Grid(string name)
        {
            var grid = new DataGridView
            {
                Name = name,
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                AutoGenerateColumns = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                RowHeadersVisible = false,
                BorderStyle = BorderStyle.None,
                BackgroundColor = TaiTheme.Surface,
                GridColor = TaiTheme.Divider,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                EnableHeadersVisualStyles = false,
                ColumnHeadersHeight = 40,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                RowTemplate = { Height = 38 },
                Margin = Padding.Empty,
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(245, 247, 250),
                    ForeColor = Color.FromArgb(30, 41, 59),
                    Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                    SelectionBackColor = Color.FromArgb(245, 247, 250),
                    Padding = new Padding(8, 0, 8, 0)
                },
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    ForeColor = TaiTheme.Text,
                    BackColor = TaiTheme.Surface,
                    SelectionBackColor = TaiTheme.AccentSoft,
                    SelectionForeColor = TaiTheme.Text,
                    Padding = new Padding(8, 2, 8, 2),
                    Font = new Font("Segoe UI", 10F, FontStyle.Regular)
                }
            };
            grid.PreviewKeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down ||
                    e.KeyCode == Keys.Left || e.KeyCode == Keys.Right ||
                    e.KeyCode == Keys.Tab || e.KeyCode == Keys.Enter)
                {
                    e.IsInputKey = true;
                }
            };
            UIHelper.EnableDoubleBuffer(grid);
            return grid;
        }

        private static Label TextLabel(string text, bool bold)
        {
            return new Label
            {
                Text = text,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = bold ? TaiTheme.Text : TaiTheme.TextMuted,
                Font = new Font("Segoe UI", 10F, bold ? FontStyle.Bold : FontStyle.Regular),
                Margin = Padding.Empty,
                UseMnemonic = false
            };
        }

        private static ModernButton Button(string text, bool primary, int width)
        {
            return new ModernButton
            {
                Text = text,
                Width = width,
                Height = 36,
                Kind = primary ? ModernButtonKind.Primary : ModernButtonKind.Standard,
                BorderRadius = 6,
                NormalColor = primary ? TaiTheme.Accent : TaiTheme.Surface,
                HoverColor = primary ? TaiTheme.AccentHover : TaiTheme.AccentSoft,
                PressColor = primary ? TaiTheme.AccentPressed : TaiTheme.SurfacePressed,
                BorderColor = primary ? TaiTheme.Accent : TaiTheme.BorderStrong,
                ForeColor = primary ? Color.White : TaiTheme.Text,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                Margin = new Padding(0, 0, 8, 0)
            };
        }

        // Interactive KPI filter pill in the top header bar (Tổng / OK / NG / Warning)
        private sealed class FilterPillButton : Control
        {
            private readonly string label;
            private int count;
            private readonly Color hue;
            private readonly Color softFill;
            private readonly Color softBorder;
            private bool hovered;
            private bool isActive;

            public bool IsActive
            {
                get { return isActive; }
                set { if (isActive != value) { isActive = value; Invalidate(); } }
            }

            public void SetCount(int newCount)
            {
                if (count == newCount) return;
                count = newCount;
                Width = MeasureWidth(label, count);
                Invalidate();
            }

            public FilterPillButton(string label, int count, DrawingBomCheckStatus? status, Color hue, Color softFill, Color softBorder)
            {
                this.label = label;
                this.count = count;
                this.hue = hue;
                this.softFill = softFill;
                this.softBorder = softBorder;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                         ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.Selectable, true);
                Cursor = Cursors.Hand;
                Height = 34;
                Width = MeasureWidth(label, count);
                Margin = new Padding(6, 0, 0, 0);
            }

            private static int MeasureWidth(string text, int num)
            {
                using (var f1 = new Font("Segoe UI", 9.5F, FontStyle.Regular))
                using (var f2 = new Font("Segoe UI", 10.5F, FontStyle.Bold))
                {
                    int w1 = TextRenderer.MeasureText(text, f1).Width;
                    int w2 = TextRenderer.MeasureText(num.ToString(), f2).Width;
                    return Math.Max(88, w1 + w2 + 36);
                }
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                hovered = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                hovered = false;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(TaiTheme.Surface);
                TaiTheme.Prepare(g);

                Rectangle rect = new Rectangle(1, 1, Width - 3, Height - 3);
                Color fill = isActive ? softFill : hovered ? TaiTheme.Page : Color.FromArgb(249, 250, 252);
                Color border = isActive ? hue : hovered ? softBorder : TaiTheme.Border;

                TaiTheme.FillRound(g, rect, 16, fill, border);
                if (isActive)
                {
                    Rectangle inner = new Rectangle(2, 2, Width - 5, Height - 5);
                    TaiTheme.FillRound(g, inner, 15, Color.Transparent, Color.FromArgb(90, hue));
                }

                int dotSize = 8;
                int dotX = 13;
                int dotY = (Height - dotSize) / 2;
                using (var dotBrush = new SolidBrush(hue))
                    g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);

                using (var lblFont = new Font("Segoe UI", 9.5F, isActive ? FontStyle.Bold : FontStyle.Regular))
                using (var cntFont = new Font("Segoe UI", 10.5F, FontStyle.Bold))
                {
                    Color lblColor = isActive ? hue : TaiTheme.TextMuted;
                    Color cntColor = isActive ? hue : (count > 0 ? hue : TaiTheme.Text);

                    Size lblSize = TextRenderer.MeasureText(g, label, lblFont, Size.Empty, TextFormatFlags.NoPadding);
                    int textY = (Height - lblSize.Height) / 2;
                    TextRenderer.DrawText(g, label, lblFont, new Point(dotX + dotSize + 7, textY), lblColor,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                    string cntText = count.ToString();
                    Size cntSize = TextRenderer.MeasureText(g, cntText, cntFont, Size.Empty, TextFormatFlags.NoPadding);
                    int cntY = (Height - cntSize.Height) / 2;
                    TextRenderer.DrawText(g, cntText, cntFont, new Point(Width - cntSize.Width - 13, cntY), cntColor,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                }
            }
        }

        private enum SubtitleTone { Muted, Accent, Warning, Danger }

        private sealed class ItemDisplayMeta
        {
            public string PrimaryName = "";
            public string ShortLabel = "";
            public string DrawingFileName = "";
            public string Subtitle = "";
            public string BadgeText = "";
            public string PeerSummary = "";
            public bool IsSharedPrimary;
            public bool IsSharedConsumer;
            public int SharedCount = 1;
            public SubtitleTone SubtitleColor = SubtitleTone.Muted;
        }

        private void BuildItemDisplayMetadata(System.Collections.Generic.List<DrawingCheckItemResult> allItems)
        {
            itemMeta.Clear();
            if (allItems == null || allItems.Count == 0)
                return;

            var byDrawingPath = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<DrawingCheckItemResult>>(StringComparer.OrdinalIgnoreCase);
            foreach (DrawingCheckItemResult item in allItems)
            {
                if (item == null) continue;
                string drwKey = NormalizePathKey(item.DrawingPath);
                if (string.IsNullOrWhiteSpace(drwKey)) continue;
                System.Collections.Generic.List<DrawingCheckItemResult> group;
                if (!byDrawingPath.TryGetValue(drwKey, out group))
                {
                    group = new System.Collections.Generic.List<DrawingCheckItemResult>();
                    byDrawingPath[drwKey] = group;
                }
                group.Add(item);
            }

            foreach (DrawingCheckItemResult item in allItems)
            {
                if (item == null) continue;
                string primaryName = GetItemPrimaryName(item);
                string drawingFileName = Path.GetFileName(item.DrawingPath ?? "");
                string drwKey = NormalizePathKey(item.DrawingPath);

                System.Collections.Generic.List<DrawingCheckItemResult> group = null;
                if (!string.IsNullOrWhiteSpace(drwKey))
                    byDrawingPath.TryGetValue(drwKey, out group);

                DrawingBomFieldResult sharedField = item.Fields.FirstOrDefault(f =>
                    f != null && string.Equals(f.FieldName, "ASM:共通図", StringComparison.OrdinalIgnoreCase));
                DrawingBomFieldResult overviewField = item.Fields.FirstOrDefault(f =>
                    f != null && string.Equals(f.FieldName, "ASM:合番一覧", StringComparison.OrdinalIgnoreCase));
                var mergeFields = item.Fields.Where(f =>
                    f != null && !string.IsNullOrWhiteSpace(f.FieldName) &&
                    f.FieldName.StartsWith("ASM:共通図・統合候補", StringComparison.OrdinalIgnoreCase)).ToList();

                string drawingBaseNoExt = Path.GetFileNameWithoutExtension(drawingFileName ?? "");
                bool matchesDrawingFileName = !string.IsNullOrWhiteSpace(drawingBaseNoExt) &&
                    string.Equals(primaryName, drawingBaseNoExt, StringComparison.OrdinalIgnoreCase);

                bool isSharedConsumer = item.IsSharedUnitConsumer || sharedField != null ||
                    (group != null && group.Count > 1 && !matchesDrawingFileName);

                var peerLabels = new System.Collections.Generic.List<string>();
                if (group != null && group.Count > 1)
                {
                    var groupNames = group.Select(GetItemPrimaryName).ToList();
                    foreach (DrawingCheckItemResult peer in group)
                    {
                        string lbl = !string.IsNullOrWhiteSpace(peer.Goban)
                            ? peer.Goban.Trim()
                            : ShortenDisplayName(GetItemPrimaryName(peer), groupNames);
                        if (!string.IsNullOrWhiteSpace(lbl) && !peerLabels.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                            peerLabels.Add(lbl);
                    }
                }
                else if (overviewField != null)
                {
                    peerLabels.AddRange(ExtractPeerLabelsFromSummaryField(overviewField));
                }

                string shortLabel = !string.IsNullOrWhiteSpace(item.Goban)
                    ? item.Goban.Trim()
                    : (group != null && group.Count > 1
                        ? ShortenDisplayName(primaryName, group.Select(GetItemPrimaryName).ToList())
                        : primaryName);

                int sharedCount = Math.Max(group != null ? group.Count : 1, peerLabels.Count);
                bool isSharedPrimary = !isSharedConsumer && (sharedCount > 1 || overviewField != null);
                string peerSummary = peerLabels.Count > 1 ? string.Join(", ", peerLabels) : "";

                string badgeText = isSharedPrimary && sharedCount > 1
                    ? ("Chung ×" + sharedCount)
                    : "";

                string subtitle = "";
                SubtitleTone tone = SubtitleTone.Muted;

                if (isSharedConsumer)
                {
                    bool missingRowOnShared = sharedField != null &&
                        sharedField.Status == DrawingBomCheckStatus.NG &&
                        !string.IsNullOrWhiteSpace(sharedField.DrawingValue) &&
                        sharedField.DrawingValue.IndexOf("Chưa có dòng", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (missingRowOnShared)
                    {
                        subtitle = "↳ Thiếu dòng trên " + drawingFileName;
                        tone = SubtitleTone.Danger;
                    }
                    else
                    {
                        subtitle = "↳ Chung bản vẽ " + drawingFileName;
                        tone = SubtitleTone.Accent;
                    }
                }
                else if (mergeFields.Count > 0)
                {
                    var candLabels = ExtractMergeCandidateLabels(mergeFields);
                    subtitle = "⚠ Trùng chi tiết với " + string.Join(", ", candLabels) + " (tách bản vẽ)";
                    tone = SubtitleTone.Warning;
                }
                else if (isSharedPrimary && !string.IsNullOrWhiteSpace(peerSummary))
                {
                    subtitle = "Bản vẽ chung: " + peerSummary;
                    tone = SubtitleTone.Muted;
                }
                else if (string.IsNullOrWhiteSpace(item.DrawingPath))
                {
                    subtitle = "Chưa tìm thấy bản vẽ";
                    tone = SubtitleTone.Warning;
                }

                itemMeta[item] = new ItemDisplayMeta
                {
                    PrimaryName = primaryName,
                    ShortLabel = shortLabel,
                    DrawingFileName = drawingFileName,
                    Subtitle = subtitle,
                    BadgeText = badgeText,
                    PeerSummary = peerSummary,
                    IsSharedPrimary = isSharedPrimary,
                    IsSharedConsumer = isSharedConsumer,
                    SharedCount = sharedCount,
                    SubtitleColor = tone
                };
            }
        }

        private string BuildItemTooltip(DrawingCheckItemResult item)
        {
            if (item == null) return "";
            ItemDisplayMeta meta;
            if (!itemMeta.TryGetValue(item, out meta))
                return item.DrawingPath ?? "";

            var parts = new System.Collections.Generic.List<string>();
            parts.Add("Tên: " + meta.PrimaryName);
            if (!string.IsNullOrWhiteSpace(item.Goban))
                parts.Add("合番: " + item.Goban);
            if (!string.IsNullOrWhiteSpace(meta.PeerSummary))
                parts.Add("Nhóm bản vẽ chung: " + meta.PeerSummary);
            if (!string.IsNullOrWhiteSpace(item.DrawingPath))
                parts.Add("Bản vẽ: " + item.DrawingPath);
            else
                parts.Add("Bản vẽ: (Chưa tìm thấy)");
            return string.Join(Environment.NewLine, parts);
        }

        private static System.Collections.Generic.List<string> ExtractPeerLabelsFromSummaryField(DrawingBomFieldResult overviewField)
        {
            var labels = new System.Collections.Generic.List<string>();
            string raw = !string.IsNullOrWhiteSpace(overviewField?.DrawingValue)
                ? overviewField.DrawingValue
                : (overviewField?.BomValue ?? "");
            if (string.IsNullOrWhiteSpace(raw) || raw.IndexOf("Không có", StringComparison.OrdinalIgnoreCase) >= 0)
                return labels;

            foreach (string token in raw.Split(new[] { '/', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = token.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !labels.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    labels.Add(trimmed);
            }
            return labels;
        }

        private static System.Collections.Generic.List<string> ExtractMergeCandidateLabels(System.Collections.Generic.List<DrawingBomFieldResult> mergeFields)
        {
            var labels = new System.Collections.Generic.List<string>();
            foreach (DrawingBomFieldResult f in mergeFields)
            {
                string name = f.FieldName ?? "";
                int open = name.IndexOf('[');
                int close = name.LastIndexOf(']');
                string lbl = (open >= 0 && close > open)
                    ? name.Substring(open + 1, close - open - 1).Trim()
                    : (f.BomValue ?? "");
                if (!string.IsNullOrWhiteSpace(lbl) && !labels.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                    labels.Add(lbl);
            }
            return labels;
        }

        private static string GetItemPrimaryName(DrawingCheckItemResult item)
        {
            if (item == null) return "(Chưa rõ)";
            if (!string.IsNullOrWhiteSpace(item.Component)) return item.Component.Trim();
            if (!string.IsNullOrWhiteSpace(item.PartPath))
            {
                string fromPart = Path.GetFileNameWithoutExtension(item.PartPath);
                if (!string.IsNullOrWhiteSpace(fromPart)) return fromPart;
            }
            if (!string.IsNullOrWhiteSpace(item.DrawingPath))
            {
                string fromDrw = Path.GetFileNameWithoutExtension(item.DrawingPath);
                if (!string.IsNullOrWhiteSpace(fromDrw)) return fromDrw;
            }
            return "(Chưa rõ)";
        }

        private static string ShortenDisplayName(string name, System.Collections.Generic.List<string> groupNames)
        {
            if (string.IsNullOrWhiteSpace(name) || groupNames == null || groupNames.Count <= 1)
                return name ?? "";

            string prefix = groupNames[0] ?? "";
            for (int i = 1; i < groupNames.Count; i++)
            {
                string other = groupNames[i] ?? "";
                int max = Math.Min(prefix.Length, other.Length);
                int len = 0;
                while (len < max && char.ToUpperInvariant(prefix[len]) == char.ToUpperInvariant(other[len]))
                    len++;
                prefix = prefix.Substring(0, len);
            }

            if (prefix.Length < 4)
                return name;

            int cut = prefix.LastIndexOfAny(new[] { '-', '_' });
            int trimLen = cut >= 2 ? cut + 1 : 0;
            if (trimLen <= 0 || trimLen >= name.Length)
                return name;

            return name.Substring(trimLen);
        }

        private static string NormalizePathKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try { return Path.GetFullPath(path.Trim()); }
            catch { return path.Trim(); }
        }
    }
}
