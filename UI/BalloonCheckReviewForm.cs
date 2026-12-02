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
    internal sealed class BalloonCheckReviewForm : Form
    {
        private readonly BalloonCheckResult result;
        private readonly Action<UnitBalloonCheckResult, BalloonCheckErrorRow> navigate;

        private readonly DataGridView unitItems = Grid("unitItems");
        private readonly DataGridView componentItems = Grid("componentItems");

        private readonly Label selectedUnitTitle = TextLabel("Chọn Unit để xem kết quả chi tiết.", true);
        private readonly Label selectedUnitSubtext = TextLabel("", false);
        private readonly Label unitCountBadge = new Label();
        private readonly Label calloutHeader = new Label();
        private readonly Label calloutBody = new Label();
        private readonly Label calloutFooter = new Label();
        private readonly Label status = TextLabel("", false);

        private readonly Panel calloutCard = new Panel();
        private readonly Panel detailBanner = new Panel();

        private readonly ModernButton openDrawing = Button("Mở Drawing", true, 140);
        private readonly ModernButton location = Button("Đến vị trí", false, 130);
        private readonly ModernButton exportExcel = Button("Xuất Excel", false, 128);

        private readonly FilterPillButton pillAll;
        private readonly FilterPillButton pillOk;
        private readonly FilterPillButton pillNg;
        private readonly FilterPillButton pillWarning;

        private readonly Button btnFilterAllComponents = new Button();
        private readonly Button btnFilterNgOnly = new Button();

        private DrawingBomCheckStatus? activeUnitFilter;
        private bool showNgOnlyInUnit = false;
        private bool selecting;

        internal UnitBalloonCheckResult SelectedUnit
        {
            get { return unitItems.CurrentRow?.Tag as UnitBalloonCheckResult; }
        }

        internal BalloonCheckErrorRow SelectedComponent
        {
            get { return componentItems.CurrentRow?.Tag as BalloonCheckErrorRow; }
        }

        internal BalloonCheckReviewForm(BalloonCheckResult completed,
            Action<UnitBalloonCheckResult, BalloonCheckErrorRow> openLocation)
        {
            result = completed ?? throw new ArgumentNullException(nameof(completed));
            navigate = openLocation;

            Name = "BalloonCheckReviewForm";
            Text = "TAI TOOL — KẾT QUẢ CHECK BALLOON";
            Size = new Size(1300, 820);
            MinimumSize = new Size(1020, 640);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            ForeColor = TaiTheme.Text;
            BackColor = TaiTheme.Page;
            DoubleBuffered = true;

            ConfigureGrids();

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

            // 1. Top Header Card (SaaS Inspector Ribbon)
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

            pillAll = new FilterPillButton("Tổng", result.TotalUnits, null, TaiTheme.Accent, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
            pillOk = new FilterPillButton("OK", result.OkCount, DrawingBomCheckStatus.OK, TaiTheme.Success, TaiTheme.SuccessSoft, TaiTheme.SuccessBorder);
            pillNg = new FilterPillButton("NG", result.NgCount, DrawingBomCheckStatus.NG, TaiTheme.Danger, TaiTheme.DangerSoft, TaiTheme.DangerBorder);
            pillWarning = new FilterPillButton("Warning", result.WarningCount, DrawingBomCheckStatus.Warning, TaiTheme.Warning, TaiTheme.WarningSoft, TaiTheme.WarningBorder);

            pillAll.Click += (s, e) => ApplyUnitFilter(null);
            pillOk.Click += (s, e) => ApplyUnitFilter(activeUnitFilter == DrawingBomCheckStatus.OK ? (DrawingBomCheckStatus?)null : DrawingBomCheckStatus.OK);
            pillNg.Click += (s, e) => ApplyUnitFilter(activeUnitFilter == DrawingBomCheckStatus.NG ? (DrawingBomCheckStatus?)null : DrawingBomCheckStatus.NG);
            pillWarning.Click += (s, e) => ApplyUnitFilter(activeUnitFilter == DrawingBomCheckStatus.Warning ? (DrawingBomCheckStatus?)null : DrawingBomCheckStatus.Warning);

            // RightToLeft flow: add in reverse visual order so visual left-to-right is: Tổng | OK | NG | Warning
            filterBar.Controls.Add(pillWarning);
            filterBar.Controls.Add(pillNg);
            filterBar.Controls.Add(pillOk);
            filterBar.Controls.Add(pillAll);
            ribbon.Controls.Add(filterBar, 1, 0);

            var exportWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Padding = new Padding(4, 9, 0, 9), Margin = Padding.Empty };
            exportExcel.Name = "exportExcel";
            exportExcel.Height = 34;
            exportExcel.Dock = DockStyle.Fill;
            exportExcel.Click += (s, e) => result.ExportToExcel();
            exportWrap.Controls.Add(exportExcel);
            ribbon.Controls.Add(exportWrap, 2, 0);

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
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34F));
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 66F));

            // Left Master Card (UNIT đã kiểm tra)
            var unitCard = CreateCardPanel(new Padding(1));
            unitCard.Margin = new Padding(0, 0, 9, 0);
            var unitPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            unitPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            unitPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var unitHeader = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(30, 41, 59), // Slate-800 Dark Navy
                Margin = Padding.Empty,
                Padding = new Padding(26, 0, 12, 0)
            };
            unitHeader.Paint += PaintLeftHeader;

            var unitTitle = TextLabel("UNIT ĐÃ KIỂM TRA", true);
            unitTitle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            unitTitle.ForeColor = Color.White;

            unitCountBadge.AutoSize = false;
            unitCountBadge.Dock = DockStyle.Right;
            unitCountBadge.Width = 120;
            unitCountBadge.TextAlign = ContentAlignment.MiddleRight;
            unitCountBadge.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            unitCountBadge.ForeColor = Color.FromArgb(203, 213, 225); // Slate-300
            unitCountBadge.BackColor = Color.Transparent;

            unitHeader.Controls.Add(unitTitle);
            unitHeader.Controls.Add(unitCountBadge);

            var unitGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 6), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            unitGridWrap.Controls.Add(unitItems);
            unitPane.Controls.Add(unitHeader, 0, 0);
            unitPane.Controls.Add(unitGridWrap, 0, 1);
            unitCard.Controls.Add(unitPane);
            workbench.Controls.Add(unitCard, 0, 0);

            // Right Inspector Card
            var detailCard = CreateCardPanel(new Padding(1));
            detailCard.Margin = Padding.Empty;
            var detailPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = TaiTheme.Surface,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 64)); // Banner
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 36)); // Sub-filter bar
            detailPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // Components Grid
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 125)); // Callout Card
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));  // Action Footer

            // Selected Unit Header Banner (Dark Navy Slate-800)
            detailBanner.Dock = DockStyle.Fill;
            detailBanner.BackColor = Color.FromArgb(30, 41, 59);
            detailBanner.Padding = new Padding(26, 10, 110, 8);
            detailBanner.Margin = Padding.Empty;
            UIHelper.EnableDoubleBuffer(detailBanner);
            detailBanner.Paint += PaintDetailBanner;
            detailBanner.Resize += (s, e) => detailBanner.Invalidate();

            selectedUnitTitle.Name = "selectedUnitTitle";
            selectedUnitTitle.Dock = DockStyle.Top;
            selectedUnitTitle.Height = 24;
            selectedUnitTitle.Font = new Font("Segoe UI", 11.5F, FontStyle.Bold);
            selectedUnitTitle.ForeColor = Color.White;
            selectedUnitTitle.AutoEllipsis = true;
            selectedUnitTitle.BackColor = Color.Transparent;

            selectedUnitSubtext.Dock = DockStyle.Fill;
            selectedUnitSubtext.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            selectedUnitSubtext.ForeColor = Color.FromArgb(148, 163, 184); // Slate-400
            selectedUnitSubtext.AutoEllipsis = true;
            selectedUnitSubtext.BackColor = Color.Transparent;

            detailBanner.Controls.Add(selectedUnitSubtext);
            detailBanner.Controls.Add(selectedUnitTitle);
            detailPane.Controls.Add(detailBanner, 0, 0);

            // Sub-filter bar above component grid
            var componentFilterBar = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding(12, 4, 12, 4),
                Margin = Padding.Empty
            };
            componentFilterBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, componentFilterBar.Height - 1, componentFilterBar.Width, componentFilterBar.Height - 1);
            };

            btnFilterAllComponents.Text = "Tất cả chi tiết";
            btnFilterAllComponents.Height = 28;
            btnFilterAllComponents.Width = 110;
            btnFilterAllComponents.Location = new Point(12, 4);
            btnFilterAllComponents.FlatStyle = FlatStyle.Flat;
            btnFilterAllComponents.FlatAppearance.BorderSize = 1;
            btnFilterAllComponents.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            btnFilterAllComponents.Cursor = Cursors.Hand;
            btnFilterAllComponents.Click += (s, e) => SetComponentFilter(false);

            btnFilterNgOnly.Text = "Chỉ hiển thị NG (Thiếu Balloon)";
            btnFilterNgOnly.Height = 28;
            btnFilterNgOnly.Width = 200;
            btnFilterNgOnly.Location = new Point(130, 4);
            btnFilterNgOnly.FlatStyle = FlatStyle.Flat;
            btnFilterNgOnly.FlatAppearance.BorderSize = 1;
            btnFilterNgOnly.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            btnFilterNgOnly.Cursor = Cursors.Hand;
            btnFilterNgOnly.Click += (s, e) => SetComponentFilter(true);

            UpdateComponentFilterButtons();
            componentFilterBar.Controls.Add(btnFilterAllComponents);
            componentFilterBar.Controls.Add(btnFilterNgOnly);
            detailPane.Controls.Add(componentFilterBar, 0, 1);

            // Components Grid
            var componentGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            componentGridWrap.Controls.Add(componentItems);
            detailPane.Controls.Add(componentGridWrap, 0, 2);

            // Executive Callout Card for Component Details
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

            calloutBody.Dock = DockStyle.Fill;
            calloutBody.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            calloutBody.ForeColor = TaiTheme.Text;
            calloutBody.BackColor = Color.Transparent;

            calloutFooter.Dock = DockStyle.Bottom;
            calloutFooter.Height = 22;
            calloutFooter.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            calloutFooter.ForeColor = TaiTheme.TextMuted;
            calloutFooter.BackColor = Color.Transparent;

            calloutCard.Controls.Add(calloutBody);
            calloutCard.Controls.Add(calloutHeader);
            calloutCard.Controls.Add(calloutFooter);
            calloutWrap.Controls.Add(calloutCard);
            detailPane.Controls.Add(calloutWrap, 0, 3);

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
            actions.Controls.Add(openDrawing);
            actions.Controls.Add(location);

            var hintLabel = TextLabel("Double-click vào dòng để nhảy đến vị trí trên bản vẽ", false);
            hintLabel.Dock = DockStyle.Fill;
            hintLabel.TextAlign = ContentAlignment.MiddleRight;
            hintLabel.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            hintLabel.ForeColor = TaiTheme.TextMuted;
            hintLabel.BackColor = Color.Transparent;

            actionFooter.Controls.Add(hintLabel);
            actionFooter.Controls.Add(actions);
            detailPane.Controls.Add(actionFooter, 0, 4);

            detailCard.Controls.Add(detailPane);
            workbench.Controls.Add(detailCard, 1, 0);
            root.Controls.Add(workbench, 0, 1);

            // 3. Footer Status Bar
            var statusWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Page, Padding = new Padding(6, 4, 6, 0), Margin = Padding.Empty };
            status.Name = "reviewStatus";
            status.Text = string.IsNullOrWhiteSpace(result.Message) ? result.BuildMessage() : result.Message;
            status.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            status.ForeColor = TaiTheme.TextMuted;
            status.AutoEllipsis = true;
            statusWrap.Controls.Add(status);
            root.Controls.Add(statusWrap, 0, 2);

            Controls.Add(root);

            unitItems.SelectionChanged += (sender, args) =>
            {
                unitItems.Invalidate();
                SelectUnit();
            };
            componentItems.SelectionChanged += (sender, args) =>
            {
                componentItems.Invalidate();
                SelectComponent();
            };

            unitItems.CellDoubleClick += (sender, args) => { if (args.RowIndex >= 0) NavigateSelected(false); };
            componentItems.CellDoubleClick += (sender, args) => { if (args.RowIndex >= 0) NavigateSelected(true); };

            unitItems.CellToolTipTextNeeded += (sender, args) =>
            {
                if (args.RowIndex >= 0 && unitItems.Rows[args.RowIndex].Tag is UnitBalloonCheckResult unit)
                    args.ToolTipText = unit.DrawingPath;
            };
            componentItems.CellToolTipTextNeeded += (sender, args) =>
            {
                if (args.RowIndex >= 0 && componentItems.Rows[args.RowIndex].Tag is BalloonCheckErrorRow row)
                {
                    if (args.ColumnIndex == 5)
                        args.ToolTipText = string.IsNullOrWhiteSpace(row.DrawingView) ? "(Chưa có)" : row.DrawingView;
                    else
                        args.ToolTipText = row.ChiTiet;
                }
            };

            openDrawing.Click += (sender, args) => NavigateSelected(false);
            location.Click += (sender, args) => NavigateSelected(true);

            UpdateFilterPills();
            DisplayUnits();
        }

        private void ConfigureGrids()
        {
            // Left Master Grid (Unit list)
            unitItems.Columns.Add("Status", "Kết quả");
            unitItems.Columns.Add("UnitName", "Tên Unit");
            unitItems.Columns.Add("Items", "Chi tiết");
            unitItems.Columns.Add("Missing", "Thiếu");
            unitItems.Columns.Add("Drawing", "File Drawing");

            unitItems.Columns[0].Width = 92;
            unitItems.Columns[1].Width = 140;
            unitItems.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);

            unitItems.Columns[2].Width = 70;
            unitItems.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            unitItems.Columns[2].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;

            unitItems.Columns[3].Width = 70;
            unitItems.Columns[3].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            unitItems.Columns[3].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            unitItems.Columns[3].DefaultCellStyle.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);

            unitItems.Columns[4].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            unitItems.Columns[4].DefaultCellStyle.ForeColor = TaiTheme.TextMuted;

            // Right Inspector Grid (Component list for selected Unit)
            componentItems.Columns.Add("Status", "Kết quả");
            componentItems.Columns.Add("PartNumber", "部品番号 (Mã chi tiết)");
            componentItems.Columns.Add("BomQty", "SL BOM");
            componentItems.Columns.Add("BalloonQty", "SL Balloon");
            componentItems.Columns.Add("Diff", "Chênh lệch");
            componentItems.Columns.Add("Views", "Drawing View có Balloon");
            componentItems.Columns.Add("Notes", "Ghi chú");

            componentItems.Columns[0].Width = 88;

            componentItems.Columns[1].Width = 160;
            componentItems.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);

            componentItems.Columns[2].Width = 75;
            componentItems.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            componentItems.Columns[2].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;

            componentItems.Columns[3].Width = 85;
            componentItems.Columns[3].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            componentItems.Columns[3].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;

            componentItems.Columns[4].Width = 85;
            componentItems.Columns[4].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            componentItems.Columns[4].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            componentItems.Columns[4].DefaultCellStyle.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);

            componentItems.Columns[5].MinimumWidth = 220;
            componentItems.Columns[5].FillWeight = 55;
            componentItems.Columns[5].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            componentItems.Columns[5].DefaultCellStyle.WrapMode = DataGridViewTriState.True;

            componentItems.Columns[6].MinimumWidth = 180;
            componentItems.Columns[6].FillWeight = 45;
            componentItems.Columns[6].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            componentItems.Columns[6].DefaultCellStyle.WrapMode = DataGridViewTriState.True;

            unitItems.CellPainting += PaintGridCell;
            componentItems.CellPainting += PaintGridCell;
        }

        private void ApplyUnitFilter(DrawingBomCheckStatus? filter)
        {
            if (activeUnitFilter == filter) return;
            activeUnitFilter = filter;
            UpdateFilterPills();
            DisplayUnits();
        }

        private void SetComponentFilter(bool ngOnly)
        {
            if (showNgOnlyInUnit == ngOnly) return;
            showNgOnlyInUnit = ngOnly;
            UpdateComponentFilterButtons();
            SelectUnit();
        }

        private void UpdateComponentFilterButtons()
        {
            if (showNgOnlyInUnit)
            {
                btnFilterAllComponents.BackColor = Color.White;
                btnFilterAllComponents.ForeColor = TaiTheme.TextMuted;
                btnFilterAllComponents.FlatAppearance.BorderColor = TaiTheme.Border;

                btnFilterNgOnly.BackColor = TaiTheme.DangerSoft;
                btnFilterNgOnly.ForeColor = TaiTheme.Danger;
                btnFilterNgOnly.FlatAppearance.BorderColor = TaiTheme.DangerBorder;
            }
            else
            {
                btnFilterAllComponents.BackColor = TaiTheme.AccentSoft;
                btnFilterAllComponents.ForeColor = TaiTheme.Accent;
                btnFilterAllComponents.FlatAppearance.BorderColor = TaiTheme.AccentBorder;

                btnFilterNgOnly.BackColor = Color.White;
                btnFilterNgOnly.ForeColor = TaiTheme.TextMuted;
                btnFilterNgOnly.FlatAppearance.BorderColor = TaiTheme.Border;
            }
        }

        private void UpdateFilterPills()
        {
            pillAll.IsActive = activeUnitFilter == null;
            pillOk.IsActive = activeUnitFilter == DrawingBomCheckStatus.OK;
            pillNg.IsActive = activeUnitFilter == DrawingBomCheckStatus.NG;
            pillWarning.IsActive = activeUnitFilter == DrawingBomCheckStatus.Warning;
        }

        internal void PositionOnScreen(Rectangle workingArea)
        {
            StartPosition = FormStartPosition.Manual;
            Width = Math.Min(Width, workingArea.Width);
            Height = Math.Min(Height, workingArea.Height);
            Left = workingArea.Left + Math.Max(0, (workingArea.Width - Width) / 2);
            Top = workingArea.Top + Math.Max(0, (workingArea.Height - Height) / 2);
        }

        private void DisplayUnits()
        {
            selecting = true;
            try
            {
                unitItems.Rows.Clear();
                var allUnits = result.UnitResults.Count > 0
                    ? result.UnitResults
                    : BuildFallbackUnits(result);

                var filtered = activeUnitFilter == null
                    ? allUnits
                    : allUnits.Where(u => u.Status == activeUnitFilter.Value).ToList();

                foreach (UnitBalloonCheckResult unit in filtered)
                {
                    int index = unitItems.Rows.Add(
                        StatusText(unit.Status),
                        unit.UnitName,
                        unit.BomRowCount + " CT",
                        unit.MissingCount > 0 ? (unit.MissingCount + " thiếu") : "0",
                        Path.GetFileName(unit.DrawingPath ?? "")
                    );
                    unitItems.Rows[index].Tag = unit;

                    // Color code rows
                    ColorRow(unitItems.Rows[index], unit.Status, false);
                    if (unit.MissingCount > 0)
                    {
                        unitItems.Rows[index].Cells[3].Style.ForeColor = TaiTheme.Danger;
                        unitItems.Rows[index].Cells[3].Style.SelectionForeColor = TaiTheme.Danger;
                    }
                }

                unitCountBadge.Text = activeUnitFilter == null
                    ? filtered.Count + " Unit"
                    : filtered.Count + " / " + allUnits.Count + " Unit";

                if (unitItems.Rows.Count > 0)
                    unitItems.CurrentCell = unitItems.Rows[0].Cells[0];

                unitItems.AutoResizeRows(DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
            }
            finally { selecting = false; }
            SelectUnit();
        }

        private void SelectUnit()
        {
            if (selecting) return;
            UnitBalloonCheckResult unit = SelectedUnit;
            selecting = true;
            try
            {
                componentItems.Rows.Clear();
                if (unit == null)
                {
                    selectedUnitTitle.Text = activeUnitFilter == null
                        ? "Chưa có Unit nào được chọn."
                        : "Không có Unit ở bộ lọc " + StatusText(activeUnitFilter.Value) + ".";
                    selectedUnitSubtext.Text = "Chọn bộ lọc khác trên thanh thống kê để xem danh sách.";
                }
                else
                {
                    string extraNote = "";
                    if (unit.DanglingCount > 0)
                        extraNote = "   •   Cảnh báo: Có " + unit.DanglingCount + " Balloon mất gốc (Dangling) trên bản vẽ";
                    else if (unit.UnknownCount > 0)
                        extraNote = "   •   Cảnh báo: Có " + unit.UnknownCount + " Balloon trỏ ngoài BOM";

                    selectedUnitTitle.Text = unit.UnitName + "   ·   " + Path.GetFileName(unit.DrawingPath ?? "");
                    selectedUnitSubtext.Text = (string.IsNullOrWhiteSpace(unit.DrawingPath)
                        ? ("Bản vẽ: " + unit.UnitName)
                        : unit.DrawingPath) + extraNote;
                }
                detailBanner.Invalidate();

                openDrawing.Enabled = unit != null && !string.IsNullOrWhiteSpace(unit.DrawingPath);

                if (unit != null)
                {
                    var rows = unit.Rows;
                    if (showNgOnlyInUnit)
                    {
                        rows = rows.Where(r => string.Equals(r.KetQua, "NG", StringComparison.OrdinalIgnoreCase)).ToList();
                    }

                    foreach (BalloonCheckErrorRow row in rows)
                    {
                        DrawingBomCheckStatus rowStatus = string.Equals(row.KetQua, "OK", StringComparison.OrdinalIgnoreCase)
                            ? DrawingBomCheckStatus.OK
                            : DrawingBomCheckStatus.NG;

                        int diff = row.TongBalloon - row.SoLuongBom;
                        string diffText = (diff > 0 ? "+" : "") + diff;

                        int index = componentItems.Rows.Add(
                            StatusText(rowStatus),
                            row.BoPhanSo,
                            row.SoLuongBom,
                            row.TongBalloon,
                            diffText,
                            string.IsNullOrWhiteSpace(row.DrawingView) ? "(Chưa có)" : row.DrawingView,
                            row.ChiTiet
                        );
                        componentItems.Rows[index].Tag = row;
                        ColorRow(componentItems.Rows[index], rowStatus, true);

                        // Highlight diff column
                        if (diff < 0)
                        {
                            componentItems.Rows[index].Cells[4].Style.ForeColor = TaiTheme.Danger;
                            componentItems.Rows[index].Cells[4].Style.SelectionForeColor = TaiTheme.Danger;
                        }
                        else if (diff > 0)
                        {
                            componentItems.Rows[index].Cells[4].Style.ForeColor = Color.FromArgb(0, 112, 192);
                            componentItems.Rows[index].Cells[4].Style.SelectionForeColor = Color.FromArgb(0, 112, 192);
                        }
                    }

                    // Display Dangling/Warning balloons if any
                    if (!showNgOnlyInUnit && unit.DanglingRows != null && unit.DanglingRows.Count > 0)
                    {
                        foreach (BalloonDanglingRow d in unit.DanglingRows)
                        {
                            var dummyRow = new BalloonCheckErrorRow
                            {
                                BoPhanSo = string.IsNullOrWhiteSpace(d.BalloonText) ? "Balloon (Mất gốc)" : ("Balloon #" + d.BalloonText + " (Mất gốc)"),
                                SoLuongBom = 0,
                                TongBalloon = 1,
                                DrawingView = d.DrawingView,
                                KetQua = "Warning",
                                ChiTiet = d.ChiTiet
                            };

                            int index = componentItems.Rows.Add(
                                StatusText(DrawingBomCheckStatus.Warning),
                                dummyRow.BoPhanSo,
                                "-",
                                "1",
                                "! Cảnh báo",
                                string.IsNullOrWhiteSpace(d.DrawingView) ? "(Chưa có)" : d.DrawingView,
                                d.ChiTiet
                            );
                            componentItems.Rows[index].Tag = dummyRow;
                            ColorRow(componentItems.Rows[index], DrawingBomCheckStatus.Warning, true);
                            componentItems.Rows[index].Cells[4].Style.ForeColor = TaiTheme.Warning;
                            componentItems.Rows[index].Cells[4].Style.SelectionForeColor = TaiTheme.Warning;
                        }
                    }

                    // Auto-select first NG row, or first Warning row, or first row
                    DataGridViewRow firstFocus = componentItems.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                    {
                        var tag = row.Tag as BalloonCheckErrorRow;
                        return tag != null && string.Equals(tag.KetQua, "NG", StringComparison.OrdinalIgnoreCase);
                    }) ?? componentItems.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                    {
                        var tag = row.Tag as BalloonCheckErrorRow;
                        return tag != null && string.Equals(tag.KetQua, "Warning", StringComparison.OrdinalIgnoreCase);
                    }) ?? componentItems.Rows.Cast<DataGridViewRow>().FirstOrDefault();

                    if (firstFocus != null) componentItems.CurrentCell = firstFocus.Cells[0];

                    componentItems.AutoResizeRows(DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                }
            }
            finally { selecting = false; }
            SelectComponent();
        }

        private void SelectComponent()
        {
            if (selecting) return;
            UnitBalloonCheckResult unit = SelectedUnit;
            BalloonCheckErrorRow row = SelectedComponent;

            location.Enabled = unit != null && !string.IsNullOrWhiteSpace(unit.DrawingPath);

            if (row == null)
            {
                calloutHeader.Text = "THÔNG TIN CHI TIẾT UNIT";
                calloutHeader.ForeColor = TaiTheme.TextMuted;
                calloutBody.Text = unit == null ? "Không có kết quả để hiển thị." : unit.Note;
                calloutFooter.Text = "";
                calloutCard.Invalidate();
                return;
            }

            bool isNg = string.Equals(row.KetQua, "NG", StringComparison.OrdinalIgnoreCase);
            bool isWarning = string.Equals(row.KetQua, "Warning", StringComparison.OrdinalIgnoreCase);
            int diff = row.TongBalloon - row.SoLuongBom;

            if (isNg)
            {
                calloutHeader.Text = "● PHÁT HIỆN THIẾU BALLOON (NG)  —  [ Chi tiết: " + row.BoPhanSo + " ]";
                calloutHeader.ForeColor = TaiTheme.Danger;

                string body = "Chi tiết " + row.BoPhanSo + " yêu cầu " + row.SoLuongBom + " balloon theo BOM của Unit, nhưng hiện chỉ có "
                    + row.TongBalloon + " balloon trên bản vẽ.\r\nThiếu: " + Math.Abs(diff) + " balloon. "
                    + (!string.IsNullOrWhiteSpace(row.DrawingView) && row.DrawingView != "(Chưa có)"
                        ? ("Drawing View hiện có: " + row.DrawingView + ".")
                        : "Chưa có balloon ở bất kỳ Drawing View nào.");
                calloutBody.Text = body;
            }
            else if (isWarning)
            {
                calloutHeader.Text = "⚠ CẢNH BÁO BALLOON LỖI / MẤT GỐC (WARNING)  —  [ " + row.BoPhanSo + " ]";
                calloutHeader.ForeColor = TaiTheme.Warning;

                string body = "Bóng bay này có mũi tên bị đứt (dangling) không trỏ vào linh kiện, hoặc trỏ vào chi tiết ngoài BOM của Unit.\r\n"
                    + "Drawing View phát hiện: " + (string.IsNullOrWhiteSpace(row.DrawingView) ? "(Chưa có)" : row.DrawingView)
                    + "\r\nChi tiết lỗi: " + row.ChiTiet
                    + "\r\nGợi ý: Bạn có thể dùng nút 'Xóa Balloon màu vàng' trên TaskPane hoặc nhấp đúp vào dòng này để phóng tới View và gắn lại.";
                calloutBody.Text = body;
            }
            else
            {
                calloutHeader.Text = "✔ ĐỦ BALLOON THEO BOM (OK)  —  [ Chi tiết: " + row.BoPhanSo + " ]";
                calloutHeader.ForeColor = TaiTheme.Success;

                string body = "Chi tiết " + row.BoPhanSo + " có " + row.TongBalloon + "/" + row.SoLuongBom + " balloon, đạt yêu cầu của bảng BOM."
                    + (diff > 0 ? (" (Đánh dư " + diff + " balloon)") : "")
                    + "\r\nDrawing View có Balloon: " + (string.IsNullOrWhiteSpace(row.DrawingView) ? "N/A" : row.DrawingView);
                calloutBody.Text = body;
            }

            calloutFooter.Text = !string.IsNullOrWhiteSpace(row.DrawingView) && row.DrawingView != "(Chưa có)"
                ? "View: " + row.DrawingView + "   ·   Bấm nút \"Đến vị trí\" hoặc Double-click để phóng tới View trên Drawing."
                : "Bấm nút \"Đến vị trí\" hoặc Double-click để mở Drawing và kiểm tra.";

            calloutCard.Invalidate();
        }

        private void NavigateSelected(bool atComponent)
        {
            UnitBalloonCheckResult unit = SelectedUnit;
            BalloonCheckErrorRow row = atComponent ? SelectedComponent : null;
            if (unit == null || string.IsNullOrWhiteSpace(unit.DrawingPath)) return;

            try
            {
                if (navigate != null)
                {
                    navigate(unit, row);
                }
                else
                {
                    // Fallback direct open
                    if (File.Exists(unit.DrawingPath))
                        Process.Start(new ProcessStartInfo(unit.DrawingPath) { UseShellExecute = true });
                }

                status.ForeColor = TaiTheme.TextMuted;
                status.Text = atComponent && row != null
                    ? "Đã chọn chi tiết " + row.BoPhanSo + " trên Drawing " + Path.GetFileName(unit.DrawingPath) + "."
                    : "Đã mở Drawing " + Path.GetFileName(unit.DrawingPath) + ".";
            }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Không mở được Drawing: " + ex.Message;
            }
        }

        private static string StatusText(DrawingBomCheckStatus value)
        {
            return value == DrawingBomCheckStatus.Warning ? "Warning" : value.ToString();
        }

        private static void ColorRow(DataGridViewRow row, DrawingBomCheckStatus value, bool isComponentGrid)
        {
            row.DefaultCellStyle.BackColor = TaiTheme.Surface;
            row.DefaultCellStyle.SelectionBackColor = TaiTheme.AccentSoft;
            row.DefaultCellStyle.SelectionForeColor = TaiTheme.Text;

            Color statusColor = value == DrawingBomCheckStatus.NG ? TaiTheme.Danger
                : value == DrawingBomCheckStatus.Warning ? TaiTheme.Warning : TaiTheme.Success;
            row.Cells[0].Style.ForeColor = statusColor;

            if (isComponentGrid && value == DrawingBomCheckStatus.NG)
            {
                row.Cells[1].Style.ForeColor = TaiTheme.Danger;
                row.Cells[1].Style.SelectionForeColor = TaiTheme.Danger;
            }
            else if (isComponentGrid && value == DrawingBomCheckStatus.Warning)
            {
                row.Cells[1].Style.ForeColor = TaiTheme.Warning;
                row.Cells[1].Style.SelectionForeColor = TaiTheme.Warning;
            }
        }

        private void PaintBrandHeader(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            Rectangle iconRect = new Rectangle(2, 6, 36, 36);
            TaiTheme.FillRound(g, iconRect, 8, TaiTheme.Accent, TaiTheme.Accent);

            // Draw balloon icon (circle with number 1 or checkmark)
            using (var circlePen = new Pen(Color.White, 2.2F))
            {
                int cr = 9;
                int cx = iconRect.X + iconRect.Width / 2;
                int cy = iconRect.Y + 16;
                g.DrawEllipse(circlePen, cx - cr, cy - cr, cr * 2, cr * 2);

                // Small arrow/pointer downwards
                g.DrawLine(circlePen, cx, cy + cr, cx + 5, cy + cr + 5);
            }

            using (var titleFont = new Font("Segoe UI", 12F, FontStyle.Bold))
            using (var subFont = new Font("Segoe UI", 9F, FontStyle.Regular))
            {
                TextRenderer.DrawText(g, "CHECK BALLOON", titleFont, new Point(48, 5), TaiTheme.Text,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                string subText = result.Canceled
                    ? "Đã dừng giữa chừng · Đối chiếu Balloon & BOM Unit"
                    : "Đối chiếu Balloon với BOM theo từng Unit";
                TextRenderer.DrawText(g, subText, subFont, new Point(49, 27), TaiTheme.TextMuted,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
        }

        private void PaintLeftHeader(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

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

            int pillX = 14;
            int pillH = 26;
            int pillY = (detailBanner.Height - pillH) / 2;
            using (var brush = new SolidBrush(Color.FromArgb(56, 189, 248))) // Cyan-400
                g.FillRectangle(brush, pillX, pillY, 3.5F, pillH);

            UnitBalloonCheckResult unit = SelectedUnit;
            if (unit == null) return;

            Rectangle badgeRect = new Rectangle(detailBanner.Width - 100, (detailBanner.Height - 28) / 2, 86, 28);
            DrawStatusPill(g, badgeRect, unit.Status);
        }

        private void PaintCalloutCard(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            DrawingBomCheckStatus currentStatus = DrawingBomCheckStatus.OK;
            BalloonCheckErrorRow row = SelectedComponent;
            if (row != null)
            {
                currentStatus = string.Equals(row.KetQua, "NG", StringComparison.OrdinalIgnoreCase)
                    ? DrawingBomCheckStatus.NG
                    : (string.Equals(row.KetQua, "Warning", StringComparison.OrdinalIgnoreCase)
                        ? DrawingBomCheckStatus.Warning
                        : DrawingBomCheckStatus.OK);
            }
            else if (SelectedUnit != null)
            {
                currentStatus = SelectedUnit.Status;
            }

            Color fill = currentStatus == DrawingBomCheckStatus.NG ? TaiTheme.DangerSoft
                : currentStatus == DrawingBomCheckStatus.Warning ? TaiTheme.WarningSoft
                : TaiTheme.SuccessSoft;
            Color border = currentStatus == DrawingBomCheckStatus.NG ? TaiTheme.DangerBorder
                : currentStatus == DrawingBomCheckStatus.Warning ? TaiTheme.WarningBorder
                : TaiTheme.SuccessBorder;
            Color stripe = currentStatus == DrawingBomCheckStatus.NG ? TaiTheme.Danger
                : currentStatus == DrawingBomCheckStatus.Warning ? TaiTheme.Warning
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

        private static void PaintGridCell(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            var grid = sender as DataGridView;
            if (grid == null) return;

            bool isSelected = (e.State & DataGridViewElementStates.Selected) == DataGridViewElementStates.Selected;

            if (e.ColumnIndex == 0)
            {
                e.PaintBackground(e.CellBounds, true);

                if (isSelected)
                {
                    using (var accentBrush = new SolidBrush(TaiTheme.Accent))
                        e.Graphics.FillRectangle(accentBrush, e.CellBounds.X, e.CellBounds.Y, 3.5F, e.CellBounds.Height);
                }

                DrawingBomCheckStatus cellStatus = DrawingBomCheckStatus.OK;
                object tag = grid.Rows[e.RowIndex].Tag;
                if (tag is UnitBalloonCheckResult unitTag) cellStatus = unitTag.Status;
                else if (tag is BalloonCheckErrorRow rowTag)
                {
                    cellStatus = string.Equals(rowTag.KetQua, "NG", StringComparison.OrdinalIgnoreCase)
                        ? DrawingBomCheckStatus.NG
                        : (string.Equals(rowTag.KetQua, "Warning", StringComparison.OrdinalIgnoreCase)
                            ? DrawingBomCheckStatus.Warning
                            : DrawingBomCheckStatus.OK);
                }

                int pillW = Math.Min(76, e.CellBounds.Width - 10);
                int pillH = 24;
                Rectangle pillRect = new Rectangle(
                    e.CellBounds.X + (e.CellBounds.Width - pillW) / 2,
                    e.CellBounds.Y + (e.CellBounds.Height - pillH) / 2,
                    pillW,
                    pillH);

                DrawStatusPill(e.Graphics, pillRect, cellStatus);
                e.Handled = true;
            }
        }

        private static void DrawStatusPill(Graphics g, Rectangle bounds, DrawingBomCheckStatus status)
        {
            TaiTheme.Prepare(g);
            Color fill = status == DrawingBomCheckStatus.NG ? TaiTheme.DangerSoft
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.WarningSoft
                : TaiTheme.SuccessSoft;
            Color border = status == DrawingBomCheckStatus.NG ? TaiTheme.DangerBorder
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.WarningBorder
                : TaiTheme.SuccessBorder;
            Color fg = status == DrawingBomCheckStatus.NG ? TaiTheme.Danger
                : status == DrawingBomCheckStatus.Warning ? TaiTheme.Warning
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
                TextRenderer.DrawText(g, StatusText(status), font, textRect, fg,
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
            card.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                Rectangle rect = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
                using (var pen = new Pen(TaiTheme.Border))
                    e.Graphics.DrawRectangle(pen, rect);
            };
            return card;
        }

        private static DataGridView Grid(string name)
        {
            var grid = new DataGridView
            {
                Name = name,
                Dock = DockStyle.Fill,
                BackgroundColor = TaiTheme.Surface,
                BorderStyle = BorderStyle.None,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                GridColor = TaiTheme.Divider,
                RowHeadersVisible = false,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = true,
                AllowUserToResizeColumns = true,
                ReadOnly = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoGenerateColumns = false,
                EnableHeadersVisualStyles = false,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders,
                RowTemplate = { Height = 38, MinimumHeight = 36 }
            };

            grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(248, 250, 252);
            grid.ColumnHeadersDefaultCellStyle.ForeColor = TaiTheme.TextMuted;
            grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
            grid.ColumnHeadersHeight = 40;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;

            grid.DefaultCellStyle.BackColor = TaiTheme.Surface;
            grid.DefaultCellStyle.ForeColor = TaiTheme.Text;
            grid.DefaultCellStyle.SelectionBackColor = TaiTheme.AccentSoft;
            grid.DefaultCellStyle.SelectionForeColor = TaiTheme.Text;
            grid.DefaultCellStyle.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            grid.DefaultCellStyle.Padding = new Padding(6, 5, 6, 5);
            grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;

            UIHelper.EnableDoubleBuffer(grid);
            return grid;
        }

        private static Label TextLabel(string text, bool bold)
        {
            return new Label
            {
                Text = text,
                AutoSize = false,
                Font = new Font("Segoe UI", bold ? 10F : 9.5F, bold ? FontStyle.Bold : FontStyle.Regular),
                ForeColor = bold ? TaiTheme.Text : TaiTheme.TextMuted,
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.Transparent
            };
        }

        private static ModernButton Button(string text, bool primary, int width)
        {
            var btn = new ModernButton
            {
                Text = text,
                Width = width,
                Height = 34,
                Kind = primary ? ModernButtonKind.Primary : ModernButtonKind.Standard,
                Margin = new Padding(0, 0, 8, 0)
            };
            return btn;
        }

        private static List<UnitBalloonCheckResult> BuildFallbackUnits(BalloonCheckResult res)
        {
            var list = new List<UnitBalloonCheckResult>();
            if (res == null) return list;

            var unit = new UnitBalloonCheckResult
            {
                UnitName = res.UnitName ?? "DRAWING",
                DrawingPath = res.DrawingPath ?? "",
                Status = res.IsOk ? DrawingBomCheckStatus.OK : DrawingBomCheckStatus.NG,
                BomRowCount = res.BomRowCount,
                ExpectedCount = res.ExpectedCount,
                ValidCount = res.ValidCount,
                MissingCount = res.MissingCount,
                MissingItemCount = res.MissingItemCount,
                ExcessCount = res.ExcessCount,
                DuplicateCount = res.DuplicateCount,
                DanglingCount = res.DanglingCount,
                Note = res.BuildMessage()
            };
            unit.Rows.AddRange(res.ErrorRows);
            unit.DanglingRows.AddRange(res.DanglingRows);
            list.Add(unit);
            return list;
        }

        private sealed class FilterPillButton : Control
        {
            private readonly string label;
            private readonly int count;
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
    }
}
