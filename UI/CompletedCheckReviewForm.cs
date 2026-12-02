using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ADDIN.Commands;
using ADDIN.Commands.DxfChecking;

namespace ADDIN.UI
{
    // Reviewing a completed Drawing check never starts another check or reads a DXF.
    internal class CompletedCheckReviewForm : Form
    {
        private readonly CompletedCheckReviewData result;
        private readonly Action<CompletedCheckReviewItem, CompletedCheckReviewField> navigate;
        private readonly DataGridView drawingItems = Grid("drawingItems");
        private readonly DataGridView drawingFields = Grid("drawingFields");
        private readonly Label selectedDrawing = TextLabel("Chọn Drawing để xem kết quả.", true);
        private readonly Label selectedSubtext = TextLabel("", false);
        private readonly Label itemCountBadge = new Label();
        private readonly Label fieldDetails = TextLabel("", false);
        private readonly Label calloutHeader = new Label();
        private readonly TextBox calloutBody = new TextBox { ReadOnly = true, Multiline = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical };
        private readonly Label calloutFooter = new Label();
        private readonly Label status = TextLabel("", false);
        private readonly Panel calloutCard = new Panel();
        private readonly Panel detailBanner = new Panel();
        private readonly ModernButton openDrawing = Button("Mở Drawing", true, 140);
        private readonly ModernButton location = Button("Đến vị trí", false, 130);
        private readonly ModernButton report = Button("Mở báo cáo", false, 128);
        private readonly FilterPillButton pillAll;
        private readonly FilterPillButton pillOk;
        private readonly FilterPillButton pillNg;
        private readonly FilterPillButton pillWarning;
        private readonly FilterPillButton pillSkip;
        private readonly DxfPreview flatPreview = new DxfPreview();
        private readonly Label flatPreviewBadge = new Label();
        private readonly ModernButton flatFitBtn = CompactButton("Vừa khung", false, 84);
        private readonly ModernButton flatFocusBtn = CompactButton("Zoom chỗ khác", false, 118);
        private readonly ModernButton flatOverlayBtn = CompactButton("Chồng DF+TK", true, 102);
        private readonly ModernButton flatDfOnlyBtn = CompactButton("Chỉ DF", false, 64);
        private readonly ModernButton flatTkOnlyBtn = CompactButton("Chỉ TK", false, 64);
        private enum FlatViewMode { Overlay, DfOnly, TkOnly }
        private FlatViewMode flatViewMode = FlatViewMode.Overlay;
        private int flatFocusIndex = -1;
        private CompletedCheckStatus? activeFilter;
        private bool selecting;
        private DataGridView keyboardGrid;
        private ReviewKeyboardHook keyboardHook;

        internal CompletedCheckReviewItem SelectedItem
        {
            get { return drawingItems.CurrentRow?.Tag as CompletedCheckReviewItem; }
        }

        internal CompletedCheckReviewField SelectedField
        {
            get { return drawingFields.CurrentRow?.Tag as CompletedCheckReviewField; }
        }

        internal CompletedCheckReviewForm(CompletedCheckReviewData completed,
            Action<CompletedCheckReviewItem, CompletedCheckReviewField> openLocation)
        {
            result = completed ?? throw new ArgumentNullException(nameof(completed));
            navigate = openLocation;
            Name = "CompletedCheckReviewForm";
            Text = "TAI TOOL — KẾT QUẢ " + result.Title;
            Size = new Size(result.ShowBendColumns ? 1500 : (result.ShowFlatPreview ? 1380 : 1300), result.ShowFlatPreview ? 880 : 820);
            MinimumSize = new Size(result.ShowFlatPreview ? 1060 : 1020, result.ShowFlatPreview ? 700 : 640);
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
            AttachGridKeyboardHandlers(drawingItems);
            AttachGridKeyboardHandlers(drawingFields);
            openDrawing.Text = result.OpenLabel;
            location.Text = result.LocationLabel;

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
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, result.ShowSkip ? 280 : 330));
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

            pillAll = new FilterPillButton("Tổng", result.Items.Count, null, TaiTheme.Accent, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
            pillOk = new FilterPillButton("OK", result.OkCount, CompletedCheckStatus.OK, TaiTheme.Success, TaiTheme.SuccessSoft, TaiTheme.SuccessBorder);
            pillNg = new FilterPillButton("NG", result.NgCount, CompletedCheckStatus.NG, TaiTheme.Danger, TaiTheme.DangerSoft, TaiTheme.DangerBorder);
            pillWarning = new FilterPillButton(result.ShowSkip ? "CHECK" : "Warning", result.WarningCount, result.ShowSkip ? CompletedCheckStatus.CHECK : CompletedCheckStatus.Warning, TaiTheme.Warning, TaiTheme.WarningSoft, TaiTheme.WarningBorder);

            pillSkip = new FilterPillButton("SKIP", result.SkipCount, CompletedCheckStatus.SKIP, TaiTheme.TextMuted, TaiTheme.Page, TaiTheme.Border);
            pillSkip.Name = "filterSkip";
            pillSkip.Click += (s, e) => ApplyFilter(activeFilter == CompletedCheckStatus.SKIP ? (CompletedCheckStatus?)null : CompletedCheckStatus.SKIP);
            pillAll.Name = "filterAll"; pillOk.Name = "filterOk"; pillNg.Name = "filterNg"; pillWarning.Name = "filterWarning";
            pillAll.Click += (s, e) => ApplyFilter(null);
            pillOk.Click += (s, e) => ApplyFilter(activeFilter == CompletedCheckStatus.OK ? (CompletedCheckStatus?)null : CompletedCheckStatus.OK);
            pillNg.Click += (s, e) => ApplyFilter(activeFilter == CompletedCheckStatus.NG ? (CompletedCheckStatus?)null : CompletedCheckStatus.NG);
            pillWarning.Click += (s, e) => ApplyFilter(activeFilter == (result.ShowSkip ? CompletedCheckStatus.CHECK : CompletedCheckStatus.Warning) ? (CompletedCheckStatus?)null : (result.ShowSkip ? CompletedCheckStatus.CHECK : CompletedCheckStatus.Warning));

            // RightToLeft flow: add in reverse visual order so visual left-to-right is: Tổng | OK | NG | Warning
            if (result.ShowSkip) filterBar.Controls.Add(pillSkip);
            filterBar.Controls.Add(pillWarning);
            filterBar.Controls.Add(pillNg);
            filterBar.Controls.Add(pillOk);
            filterBar.Controls.Add(pillAll);
            ribbon.Controls.Add(filterBar, 1, 0);

            var reportWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Padding = new Padding(4, 9, 0, 9), Margin = Padding.Empty };
            report.Name = "report";
            report.Height = 34;
            report.Dock = DockStyle.Fill;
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
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, result.ShowBendColumns ? 28F : 38F));
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, result.ShowBendColumns ? 72F : 62F));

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

            var itemTitle = TextLabel(result.ItemTitle, true);
            itemTitle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            itemTitle.ForeColor = Color.White;

            itemCountBadge.AutoSize = false;
            itemCountBadge.Dock = DockStyle.Right;
            itemCountBadge.Width = 110;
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
                RowCount = result.ShowFlatPreview ? 5 : 4,
                BackColor = TaiTheme.Surface,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, result.ShowBendColumns ? 94 : 64));
            if (result.ShowFlatPreview)
            {
                detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 206));
                detailPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 102));
                detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            }
            else
            {
                detailPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 130));
                detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            }

            // Selected Drawing Header Banner (Style C Dark Navy)
            detailBanner.Dock = DockStyle.Fill;
            detailBanner.BackColor = Color.FromArgb(30, 41, 59); // Slate-800 Dark Navy
            detailBanner.Padding = new Padding(26, 10, 110, 8);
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

            selectedSubtext.Name = "selectedSubtext";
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

            if (result.ShowFlatPreview)
            {
                detailPane.Controls.Add(BuildFlatPreviewSection(), 0, 2);
            }

            int calloutRowIndex = result.ShowFlatPreview ? 3 : 2;
            int actionRowIndex = result.ShowFlatPreview ? 4 : 3;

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

            calloutBody.Dock = DockStyle.Fill;
            calloutBody.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            calloutBody.ForeColor = TaiTheme.Text;
            calloutBody.BackColor = TaiTheme.Surface;

            calloutFooter.Dock = DockStyle.Bottom;
            calloutFooter.Height = 24;
            calloutFooter.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            calloutFooter.ForeColor = TaiTheme.TextMuted;
            calloutFooter.BackColor = Color.Transparent;

            calloutCard.Controls.Add(calloutBody);
            calloutCard.Controls.Add(calloutHeader);
            calloutCard.Controls.Add(calloutFooter);
            calloutWrap.Controls.Add(calloutCard);
            detailPane.Controls.Add(calloutWrap, 0, calloutRowIndex);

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

            var hintLabel = TextLabel(result.Hint, false);
            hintLabel.Dock = DockStyle.Fill;
            hintLabel.TextAlign = ContentAlignment.MiddleRight;
            hintLabel.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            hintLabel.ForeColor = TaiTheme.TextMuted;
            hintLabel.BackColor = Color.Transparent;

            actionFooter.Controls.Add(hintLabel);
            actionFooter.Controls.Add(actions);
            detailPane.Controls.Add(actionFooter, 0, actionRowIndex);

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
            drawingFields.CellDoubleClick += (sender, args) => { if (args.RowIndex >= 0) NavigateSelected(SelectedField?.CanNavigate ?? false); };
            drawingItems.CellDoubleClick += (sender, args) => { if (args.RowIndex >= 0) NavigateSelected(false); };
            drawingItems.CellToolTipTextNeeded += (sender, args) =>
            {
                if (args.RowIndex >= 0 && drawingItems.Rows[args.RowIndex].Tag is CompletedCheckReviewItem)
                    args.ToolTipText = ((CompletedCheckReviewItem)drawingItems.Rows[args.RowIndex].Tag).Path;
            };
            drawingFields.CellToolTipTextNeeded += (sender, args) =>
            {
                if (args.RowIndex >= 0 && drawingFields.Rows[args.RowIndex].Tag is CompletedCheckReviewField)
                    args.ToolTipText = (args.ColumnIndex >= 0 ? drawingFields.Rows[args.RowIndex].Cells[args.ColumnIndex].Value + "\r\n" : "")
                        + ((CompletedCheckReviewField)drawingFields.Rows[args.RowIndex].Tag).Message;
            };
            openDrawing.Click += (sender, args) => NavigateSelected(false);
            location.Click += (sender, args) => NavigateSelected(true);
            report.Click += (sender, args) => OpenReport();
            report.Text = result.ExportReport != null ? "Xuất Excel" : "Mở báo cáo";
            report.Enabled = result.ExportReport != null || (!string.IsNullOrWhiteSpace(result.ReportPath) && File.Exists(result.ReportPath));

            UpdateFilterPills();
            DisplayResults();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            keyboardHook?.Dispose();
            keyboardHook = new ReviewKeyboardHook(this,
                (key, window) => !IsNotesFocused(window) && MoveReviewSelection(key));
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            keyboardHook?.Dispose();
            keyboardHook = null;
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                keyboardHook?.Dispose();
                keyboardHook = null;
            }
            base.Dispose(disposing);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            FocusResultGrid();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            // Opening a model activates SOLIDWORKS. Restore the last table only
            // when the user returns to this review window.
            FocusResultGrid();
        }

        private void FocusResultGrid()
        {
            var grid = keyboardGrid ?? drawingItems;
            if (grid.CanFocus) grid.Focus();
        }

        private void AttachGridKeyboardHandlers(DataGridView grid)
        {
            grid.PreviewKeyDown += (sender, args) =>
            {
                if (IsNavigationKey(args.KeyCode))
                    args.IsInputKey = true;
            };
            grid.KeyDown += (sender, args) =>
            {
                if (MoveReviewSelection(args.KeyData))
                {
                    args.Handled = true;
                    args.SuppressKeyPress = true;
                }
            };
        }

        private static bool IsNavigationKey(Keys keyCode)
        {
            return keyCode == Keys.Up || keyCode == Keys.Down
                || keyCode == Keys.PageUp || keyCode == Keys.PageDown
                || keyCode == Keys.Home || keyCode == Keys.End;
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (MoveReviewSelection(keyData)) return true;
            return base.ProcessCmdKey(ref message, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            // SOLIDWORKS also dispatches keys through its native message loop;
            // that route can reach KeyDown without WinForms preprocessing.
            if (MoveReviewSelection(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            base.OnKeyDown(e);
        }

        private bool IsNotesFocused(IntPtr targetWindow)
        {
            if (calloutBody.Focused || calloutBody.ContainsFocus || ActiveControl == calloutBody)
                return true;
            return targetWindow != IntPtr.Zero && calloutBody.IsHandleCreated && targetWindow == calloutBody.Handle;
        }

        private bool MoveReviewSelection(Keys keyData)
        {
            if ((keyData & (Keys.Control | Keys.Alt)) != 0)
                return false;
            Keys keyCode = keyData & Keys.KeyCode;
            if (!IsNavigationKey(keyCode) || IsNotesFocused(IntPtr.Zero))
                return false;

            // Default Up/Down to the left item list unless the user actively focused the right details grid.
            var grid = drawingFields.Focused ? drawingFields : drawingItems;
            keyboardGrid = grid;
            if (grid.Rows.Count == 0) return true;

            int current = grid.CurrentCell?.RowIndex ?? (grid.CurrentRow?.Index ?? -1);
            int pageStep = Math.Max(1, grid.DisplayedRowCount(false) - 1);
            int next;
            switch (keyCode)
            {
                case Keys.Up:
                    next = current < 0 ? grid.Rows.Count - 1 : Math.Max(0, current - 1);
                    break;
                case Keys.Down:
                    next = current < 0 ? 0 : Math.Min(grid.Rows.Count - 1, current + 1);
                    break;
                case Keys.PageUp:
                    next = current < 0 ? 0 : Math.Max(0, current - pageStep);
                    break;
                case Keys.PageDown:
                    next = current < 0 ? 0 : Math.Min(grid.Rows.Count - 1, current + pageStep);
                    break;
                case Keys.Home:
                    next = 0;
                    break;
                case Keys.End:
                    next = grid.Rows.Count - 1;
                    break;
                default:
                    return false;
            }

            int column = grid.CurrentCell?.ColumnIndex ?? 0;
            if (column < 0 || column >= grid.Columns.Count || !grid.Columns[column].Visible)
                column = grid.Columns.GetFirstColumn(DataGridViewElementStates.Visible)?.Index ?? 0;
            grid.ClearSelection();
            grid.CurrentCell = grid.Rows[next].Cells[column];
            grid.Rows[next].Selected = true;
            EnsureRowVisible(grid, next);
            if (!grid.Focused && grid.CanFocus) grid.Focus();
            return true;
        }

        private static void EnsureRowVisible(DataGridView grid, int rowIndex)
        {
            if (grid == null || rowIndex < 0 || rowIndex >= grid.Rows.Count) return;
            try
            {
                int first = grid.FirstDisplayedScrollingRowIndex;
                if (first < 0) return;
                int visibleCount = Math.Max(1, grid.DisplayedRowCount(false));
                if (rowIndex < first)
                    grid.FirstDisplayedScrollingRowIndex = rowIndex;
                else if (rowIndex >= first + visibleCount)
                    grid.FirstDisplayedScrollingRowIndex = Math.Max(0, rowIndex - visibleCount + 1);
            }
            catch
            {
            }
        }

        private void ConfigureGrids()
        {
            // Left Master Grid
            drawingItems.Columns.Add("Status", "Kết quả");
            drawingItems.Columns.Add("Item", "BOM");
            drawingItems.Columns.Add("Part", "Số chi tiết");
            drawingItems.Columns.Add("Drawing", result.FileColumn);
            drawingItems.Columns[0].Width = 92;
            drawingItems.Columns[1].Width = 62;
            drawingItems.Columns[1].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            drawingItems.Columns[1].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            drawingItems.Columns[2].Width = 140;
            drawingItems.Columns[2].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            drawingItems.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            drawingItems.Columns[3].DefaultCellStyle.ForeColor = TaiTheme.TextMuted;

            // Right Inspector Grid
            drawingFields.Columns.Add("Status", "Kết quả");
            drawingFields.Columns.Add("Field", result.FieldColumn);
            drawingFields.Columns.Add("Bom", result.ActualColumn);
            drawingFields.Columns.Add("Drawing", result.ExpectedColumn);
            drawingFields.Columns[0].Width = 92;
            drawingFields.Columns[1].Width = 220;
            drawingFields.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            drawingFields.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            drawingFields.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

            if (result.ShowBendColumns)
            {
                drawingItems.Columns[3].Visible = false;
                drawingItems.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                drawingItems.Columns[0].Width = 82;
                drawingItems.Columns[1].Width = 62;
                drawingFields.Columns[0].Width = 86;
                drawingFields.Columns[1].Width = 260;
                drawingFields.Columns[0].Frozen = true;
                drawingFields.Columns[1].Frozen = true;
                drawingFields.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                drawingFields.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                AddBendColumn("AngleRadius", "Góc / R", 130);
                drawingFields.Columns["AngleRadius"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                drawingFields.Columns["AngleRadius"].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
                drawingFields.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.True;
                drawingFields.ColumnHeadersHeight = 44;
                drawingFields.RowTemplate.Height = 40;
            }
            drawingItems.CellPainting += PaintGridCell;
            drawingFields.CellPainting += PaintGridCell;
        }

        private void AddBendColumn(string name, string title, int width)
        {
            drawingFields.Columns.Add(name, title);
            drawingFields.Columns[name].Width = width;
            drawingFields.Columns[name].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        }

        private void ApplyFilter(CompletedCheckStatus? filter)
        {
            if (activeFilter == filter) return;
            activeFilter = filter;
            UpdateFilterPills();
            DisplayResults();
        }

        private void UpdateFilterPills()
        {
            pillAll.IsActive = activeFilter == null;
            pillOk.IsActive = activeFilter == CompletedCheckStatus.OK;
            pillNg.IsActive = activeFilter == CompletedCheckStatus.NG;
            pillWarning.IsActive = activeFilter.HasValue && CompletedCheckReviewData.IsWarning(activeFilter.Value);
            pillSkip.IsActive = activeFilter == CompletedCheckStatus.SKIP;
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
                var filtered = activeFilter == null
                    ? allItems
                    : allItems.Where(item => item.Status == activeFilter.Value || (CompletedCheckReviewData.IsWarning(item.Status) && CompletedCheckReviewData.IsWarning(activeFilter.Value))).ToList();

                foreach (CompletedCheckReviewItem item in filtered)
                {
                    int index = drawingItems.Rows.Add(StatusText(item.Status), item.BomItemNumber,
                        item.PartNumber, Path.GetFileName(item.Path ?? ""));
                    drawingItems.Rows[index].Tag = item;
                    ColorRow(drawingItems.Rows[index], item.Status, false);
                }

                itemCountBadge.Text = activeFilter == null
                    ? filtered.Count + " " + result.ItemNoun
                    : filtered.Count + " / " + allItems.Count + " " + result.ItemNoun;

                if (drawingItems.Rows.Count > 0)
                    drawingItems.CurrentCell = drawingItems.Rows[0].Cells[0];
            }
            finally { selecting = false; }
            SelectItem();
        }

        private void SelectItem()
        {
            if (selecting) return;
            CompletedCheckReviewItem item = SelectedItem;
            selecting = true;
            try
            {
                drawingFields.Rows.Clear();
                if (item == null)
                {
                    selectedDrawing.Text = activeFilter == null
                        ? "Chưa có " + result.ItemNoun + " được xử lý."
                        : "Không có " + result.ItemNoun + " ở bộ lọc " + StatusText(activeFilter.Value) + ".";
                    selectedSubtext.Text = "Chọn bộ lọc khác trên thanh thống kê để xem danh sách.";
                }
                else
                {
                    selectedDrawing.Text = item.PartNumber + "   ·   " + Path.GetFileName(item.Path ?? "");
                    if (result.ShowBendColumns)
                    {
                        string mat = !string.IsNullOrWhiteSpace(item.Material) ? item.Material : "Chưa đặt";
                        string thk = item.ThicknessMm.HasValue ? CompletedCheckReviewData.ValueText(item.ThicknessMm) + " mm" : "—";
                        string tbl = !string.IsNullOrWhiteSpace(item.DefaultBendTable) ? item.DefaultBendTable : "—";
                        selectedSubtext.Text = "Vật liệu: " + mat + "   ·   Độ dày: " + thk
                            + "\r\nBend Table mặc định: " + tbl;
                    }
                    else
                    {
                        selectedSubtext.Text = string.IsNullOrWhiteSpace(item.Component)
                            ? (item.Path ?? "")
                            : item.Component;
                    }
                }
                detailBanner.Invalidate();

                openDrawing.Enabled = item != null && navigate != null && !string.IsNullOrWhiteSpace(item.Path);
                if (item != null)
                {
                    foreach (CompletedCheckReviewField field in item.Fields.Where(field => field != null))
                    {
                        string actualText = CompletedCheckReviewData.ValueText(field.ActualValue);
                        if (result.ShowBendColumns && field.ActualValue is double
                            && !string.IsNullOrWhiteSpace(field.CurrentBendTable) && field.CurrentBendTable != "Chưa đọc được")
                            actualText += " · " + field.CurrentBendTable;
                        int index = drawingFields.Rows.Add(StatusText(field.Status), field.Name,
                            actualText, CompletedCheckReviewData.ValueText(field.ExpectedValue));
                        if (result.ShowBendColumns)
                        {
                            var cells = drawingFields.Rows[index].Cells;
                            cells["Bom"].ToolTipText = actualText;
                            string angleRadius = "—";
                            if (field.AngleDeg.HasValue || field.RadiusMm.HasValue)
                            {
                                string a = field.AngleDeg.HasValue ? CompletedCheckReviewData.ValueText(field.AngleDeg) + "°" : "";
                                string r = field.RadiusMm.HasValue ? "R" + CompletedCheckReviewData.ValueText(field.RadiusMm) : "";
                                angleRadius = (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(r))
                                    ? a + " / " + r
                                    : (a + r);
                            }
                            cells["AngleRadius"].Value = angleRadius;
                        }
                        drawingFields.Rows[index].Tag = field;
                        ColorRow(drawingFields.Rows[index], field.Status, true);
                    }
                    DataGridViewRow first = drawingFields.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                        ((CompletedCheckReviewField)row.Tag).Status == CompletedCheckStatus.NG)
                        ?? drawingFields.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                        CompletedCheckReviewData.IsWarning(((CompletedCheckReviewField)row.Tag).Status))
                        ?? drawingFields.Rows.Cast<DataGridViewRow>().FirstOrDefault();
                    if (first != null) drawingFields.CurrentCell = first.Cells[0];
                }
            }
            finally { selecting = false; }
            SelectField();
            if (result.ShowFlatPreview)
                UpdateFlatPreview(item, true);
        }

        private Panel BuildFlatPreviewSection()
        {
            var outerWrap = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(12, 4, 12, 4),
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };

            var frameCard = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(1),
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            UIHelper.EnableDoubleBuffer(frameCard);
            frameCard.Paint += (s, e) =>
            {
                e.Graphics.Clear(TaiTheme.Surface);
                TaiTheme.Prepare(e.Graphics);
                Rectangle rect = new Rectangle(0, 0, frameCard.Width - 1, frameCard.Height - 1);
                TaiTheme.FillRound(e.Graphics, rect, 8, TaiTheme.Surface, TaiTheme.Border);
            };
            frameCard.Resize += (s, e) => frameCard.Invalidate();

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));

            // Toolbar header
            var toolbar = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 250, 252),
                Padding = new Padding(12, 4, 8, 4),
                Margin = Padding.Empty
            };
            toolbar.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, toolbar.Height - 1, toolbar.Width, toolbar.Height - 1);
            };

            var titlePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = new Padding(0, 5, 0, 0)
            };
            var titleLabel = new Label
            {
                Text = "SO SÁNH DẠNG TRẢI DF ↔ TK",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 10, 0)
            };
            flatPreviewBadge.AutoSize = true;
            flatPreviewBadge.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);
            flatPreviewBadge.ForeColor = TaiTheme.TextMuted;
            flatPreviewBadge.BackColor = Color.Transparent;
            flatPreviewBadge.Margin = new Padding(0, 1, 0, 0);
            titlePanel.Controls.Add(titleLabel);
            titlePanel.Controls.Add(flatPreviewBadge);

            var buttonBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = new Padding(0, 1, 0, 0)
            };
            flatFitBtn.Click += (s, e) =>
            {
                flatFocusIndex = -1;
                UpdateFlatPreview(SelectedItem, false);
            };
            flatFocusBtn.Click += (s, e) => FocusNextFlatDifference();
            flatOverlayBtn.Click += (s, e) =>
            {
                flatViewMode = FlatViewMode.Overlay;
                flatFocusIndex = -1;
                UpdateFlatPreview(SelectedItem, false);
            };
            flatDfOnlyBtn.Click += (s, e) =>
            {
                flatViewMode = FlatViewMode.DfOnly;
                flatFocusIndex = -1;
                UpdateFlatPreview(SelectedItem, false);
            };
            flatTkOnlyBtn.Click += (s, e) =>
            {
                flatViewMode = FlatViewMode.TkOnly;
                flatFocusIndex = -1;
                UpdateFlatPreview(SelectedItem, false);
            };

            buttonBar.Controls.Add(flatFitBtn);
            buttonBar.Controls.Add(flatFocusBtn);
            buttonBar.Controls.Add(flatOverlayBtn);
            buttonBar.Controls.Add(flatDfOnlyBtn);
            buttonBar.Controls.Add(flatTkOnlyBtn);

            toolbar.Controls.Add(titlePanel);
            toolbar.Controls.Add(buttonBar);

            flatPreview.EmptyTitle = "Chưa có dữ liệu dạng trải 2D";
            flatPreview.EmptySubtitle = "Chọn một chi tiết đã kiểm tra để đối chiếu biên dạng DF và TK.";
            flatPreview.CustomLegend = "";
            flatPreview.Margin = Padding.Empty;

            var legendBar = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(250, 251, 253),
                Margin = Padding.Empty
            };
            UIHelper.EnableDoubleBuffer(legendBar);
            legendBar.Paint += PaintFlatPreviewLegend;
            legendBar.Resize += (s, e) => legendBar.Invalidate();

            layout.Controls.Add(toolbar, 0, 0);
            layout.Controls.Add(flatPreview, 0, 1);
            layout.Controls.Add(legendBar, 0, 2);

            frameCard.Controls.Add(layout);
            outerWrap.Controls.Add(frameCard);
            return outerWrap;
        }

        private void UpdateFlatPreview(CompletedCheckReviewItem item, bool resetMode)
        {
            if (resetMode)
            {
                flatViewMode = FlatViewMode.Overlay;
                flatFocusIndex = -1;
            }

            DfTkFlatComparison comp = item?.FlatComparison;
            if (comp == null || !comp.Available || comp.DfFile == null || comp.TkFile == null || comp.Overlay == null)
            {
                flatFitBtn.Enabled = flatFocusBtn.Enabled = flatOverlayBtn.Enabled = flatDfOnlyBtn.Enabled = flatTkOnlyBtn.Enabled = false;
                flatFocusBtn.Text = "Zoom chỗ khác";
                flatPreviewBadge.Text = "";
                flatPreview.EmptyTitle = "Chưa có dữ liệu dạng trải 2D";
                flatPreview.EmptySubtitle = item == null
                    ? "Chọn một chi tiết ở bảng bên trái."
                    : (comp != null && !string.IsNullOrWhiteSpace(comp.StatusNote)
                        ? comp.StatusNote
                        : "Chi tiết này không có dữ liệu mặt phẳng trải DF/TK.");
                flatPreview.Set(null, null);
                StyleFlatModeButtons();
                return;
            }

            flatFitBtn.Enabled = true;
            flatOverlayBtn.Enabled = true;
            flatDfOnlyBtn.Enabled = true;
            flatTkOnlyBtn.Enabled = true;
            flatFocusBtn.Enabled = comp.HasVisualDifference;

            flatPreviewBadge.Text = comp.StatusNote + "  ·  " + comp.AlignmentNote;
            flatPreviewBadge.ForeColor = comp.HasVisualDifference ? TaiTheme.Danger : TaiTheme.Success;

            if (comp.DiffLocations.Count > 1 && flatFocusIndex >= 0)
                flatFocusBtn.Text = "Chỗ khác (" + (flatFocusIndex + 1) + "/" + comp.DiffLocations.Count + ")";
            else
                flatFocusBtn.Text = "Zoom chỗ khác";

            if (flatViewMode == FlatViewMode.Overlay)
            {
                flatPreview.CustomLegend = "";
                flatPreview.SetComparison(comp.DfFile, comp.Overlay, false);
                flatPreview.ComparisonMarkerLabel = comp.HasVisualDifference
                    ? "Lệch " + comp.MaxGapMm.ToString("0.00", CultureInfo.InvariantCulture) + " mm"
                    : "";
                flatPreview.ComparisonMarkerIsCheck = false;
                flatPreview.SetDiffLocations(comp.ToMarkerPairs());
            }
            else if (flatViewMode == FlatViewMode.DfOnly)
            {
                flatPreview.SingleGeometryColor = Color.FromArgb(37, 99, 211);
                flatPreview.CustomLegend = "Đang xem: Chỉ DF (Default trải) · mm · 1:1";
                flatPreview.Set(comp.DfFile, null);
            }
            else
            {
                flatPreview.SingleGeometryColor = Color.FromArgb(232, 143, 23);
                flatPreview.CustomLegend = "Đang xem: Chỉ TK (Flat-Pattern) · mm · 1:1";
                flatPreview.Set(comp.TkFile, null);
            }

            StyleFlatModeButtons();
        }

        private void FocusNextFlatDifference()
        {
            CompletedCheckReviewItem item = SelectedItem;
            DfTkFlatComparison comp = item?.FlatComparison;
            if (comp == null || !comp.Available || !comp.HasVisualDifference || comp.Overlay == null)
                return;

            flatViewMode = FlatViewMode.Overlay;
            flatPreview.CustomLegend = "";
            flatPreview.SetComparison(comp.DfFile, comp.Overlay, false);
            flatPreview.ComparisonMarkerLabel = "Lệch " + comp.MaxGapMm.ToString("0.00", CultureInfo.InvariantCulture) + " mm";
            flatPreview.ComparisonMarkerIsCheck = false;
            flatPreview.SetDiffLocations(comp.ToMarkerPairs());

            if (comp.DiffLocations.Count > 0)
            {
                flatFocusIndex = (flatFocusIndex + 1) % comp.DiffLocations.Count;
                DfTkFlatDiffLocation loc = comp.DiffLocations[flatFocusIndex];
                double radius = Math.Max(14.0, Math.Min(120.0, loc.GapMm * 3.0 + 10.0));
                flatPreview.FocusPoint(new DxfPoint(loc.X, loc.Y), radius);
                flatFocusBtn.Text = comp.DiffLocations.Count > 1
                    ? "Chỗ khác (" + (flatFocusIndex + 1) + "/" + comp.DiffLocations.Count + ")"
                    : "Zoom chỗ khác";
            }
            else
            {
                flatPreview.SetComparison(comp.DfFile, comp.Overlay, true);
                flatPreview.SetDiffLocations(comp.ToMarkerPairs());
            }

            StyleFlatModeButtons();
        }

        private void StyleFlatModeButtons()
        {
            ApplyCompactButtonState(flatOverlayBtn, flatViewMode == FlatViewMode.Overlay && flatOverlayBtn.Enabled, TaiTheme.Accent);
            ApplyCompactButtonState(flatDfOnlyBtn, flatViewMode == FlatViewMode.DfOnly && flatDfOnlyBtn.Enabled, Color.FromArgb(37, 99, 211));
            ApplyCompactButtonState(flatTkOnlyBtn, flatViewMode == FlatViewMode.TkOnly && flatTkOnlyBtn.Enabled, Color.FromArgb(217, 119, 6));
            ApplyCompactButtonState(flatFocusBtn, flatFocusBtn.Enabled && flatFocusIndex >= 0, TaiTheme.Danger);
        }

        private static void ApplyCompactButtonState(ModernButton btn, bool active, Color accentColor)
        {
            btn.Kind = active ? ModernButtonKind.Primary : ModernButtonKind.Standard;
            btn.NormalColor = active ? accentColor : TaiTheme.Surface;
            btn.HoverColor = active ? accentColor : TaiTheme.AccentSoft;
            btn.BorderColor = active ? accentColor : TaiTheme.BorderStrong;
            btn.ForeColor = active ? Color.White : TaiTheme.Text;
            btn.Invalidate();
        }

        private void PaintFlatPreviewLegend(object sender, PaintEventArgs e)
        {
            var bar = sender as Control;
            if (bar == null) return;
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            using (var pen = new Pen(TaiTheme.Divider))
                g.DrawLine(pen, 0, 0, bar.Width, 0);

            int cy = bar.Height / 2;
            int x = 12;

            using (var f = new Font("Segoe UI", 8.5F, FontStyle.Regular))
            {
                using (var bluePen = new Pen(Color.FromArgb(37, 99, 211), 2.2F))
                    g.DrawLine(bluePen, x, cy, x + 18, cy);
                x += 23;
                string lblDf = "DF (Default trải)";
                TextRenderer.DrawText(g, lblDf, f, new Point(x, cy - 8), TaiTheme.Text, TextFormatFlags.NoPadding);
                x += TextRenderer.MeasureText(lblDf, f).Width + 14;

                using (var orangePen = new Pen(Color.FromArgb(232, 143, 23), 2.0F) { DashStyle = DashStyle.Dash })
                    g.DrawLine(orangePen, x, cy, x + 18, cy);
                x += 23;
                string lblTk = "TK (Flat-Pattern)";
                TextRenderer.DrawText(g, lblTk, f, new Point(x, cy - 8), TaiTheme.Text, TextFormatFlags.NoPadding);
                x += TextRenderer.MeasureText(lblTk, f).Width + 14;

                using (var redPen = new Pen(Color.FromArgb(218, 65, 82), 1.8F))
                    g.DrawEllipse(redPen, x, cy - 5, 10, 10);
                x += 15;
                string lblDiff = "Vị trí lệch (> 0,1 mm)";
                TextRenderer.DrawText(g, lblDiff, f, new Point(x, cy - 8), Color.FromArgb(185, 28, 28), TextFormatFlags.NoPadding);

                string hint = "Cuộn để zoom · Kéo để di chuyển";
                Size hintSize = TextRenderer.MeasureText(hint, f);
                if (bar.Width - hintSize.Width - 12 > x + 120)
                {
                    TextRenderer.DrawText(g, hint, f,
                        new Point(bar.Width - hintSize.Width - 10, cy - 8),
                        TaiTheme.TextMuted, TextFormatFlags.NoPadding);
                }
            }
        }

        private void SelectField()
        {
            if (selecting) return;
            CompletedCheckReviewItem item = SelectedItem;
            CompletedCheckReviewField field = SelectedField;
            location.Enabled = item != null && field != null && field.CanNavigate && navigate != null
                && !string.IsNullOrWhiteSpace(item.Path);

            if (field == null)
            {
                calloutHeader.Text = "THÔNG TIN CHI TIẾT";
                calloutHeader.ForeColor = TaiTheme.TextMuted;
                calloutBody.Text = item == null ? "Không có kết quả để hiển thị." : item.Note;
                calloutFooter.Text = "";
                fieldDetails.Text = calloutBody.Text;
                calloutCard.Invalidate();
                return;
            }

            CompletedCheckStatus st = field.Status;
            if (st == CompletedCheckStatus.NG)
            {
                calloutHeader.Text = "● PHÁT HIỆN SAI LỆCH (NG)  —  [ Nguồn: " + field.Source + " ]";
                calloutHeader.ForeColor = TaiTheme.Danger;
            }
            else if (CompletedCheckReviewData.IsWarning(st))
            {
                calloutHeader.Text = "▲ CẦN KIỂM TRA (" + StatusText(st) + ")  —  [ Nguồn: " + field.Source + " ]";
                calloutHeader.ForeColor = TaiTheme.Warning;
            }
            else if (st == CompletedCheckStatus.SKIP)
            {
                calloutHeader.Text = "BỎ QUA (SKIP)";
                calloutHeader.ForeColor = TaiTheme.TextMuted;
            }
            else
            {
                calloutHeader.Text = "✔ ĐỐI CHIẾU KHỚP HOÀN TOÀN (OK)  —  [ Nguồn: " + field.Source + " ]";
                calloutHeader.ForeColor = TaiTheme.Success;
            }

            calloutBody.Text = field.Message;
            calloutFooter.Text = string.IsNullOrWhiteSpace(field.LocationHint) ? result.Hint : field.LocationHint;


            fieldDetails.Text = field.Message + "\r\nNguồn: " + field.Source + "\r\n" + calloutFooter.Text;
            calloutCard.Invalidate();
        }

        private void NavigateSelected(bool atField)
        {
            CompletedCheckReviewItem item = SelectedItem;
            CompletedCheckReviewField field = atField ? SelectedField : null;
            if (item == null || navigate == null || string.IsNullOrWhiteSpace(item.Path)
                || (atField && (field == null || !field.CanNavigate))) return;
            try
            {
                navigate(item, field);
                status.ForeColor = TaiTheme.TextMuted;
                status.Text = atField ? "Đã chọn " + field.Name + "."
                    : "Đã mở " + result.NavigationNoun + " " + Path.GetFileName(item.Path) + ".";
            }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Không mở được " + result.NavigationNoun + ": " + ex.Message;
            }
        }

        private void OpenReport()
        {
            if (result.ExportReport != null)
            {
                if (!string.IsNullOrWhiteSpace(result.ReportPath) && File.Exists(result.ReportPath))
                {
                    try { Process.Start(new ProcessStartInfo(result.ReportPath) { UseShellExecute = true }); }
                    catch (Exception ex) { status.Text = "Chưa mở được báo cáo: " + ex.Message; }
                    return;
                }
                report.Enabled = false;
                try
                {
                    result.ExportReport();
                    if (!string.IsNullOrWhiteSpace(result.ReportPath) && File.Exists(result.ReportPath))
                    { report.Text = "Mở báo cáo"; status.Text = "Đã lưu toàn bộ kết quả: " + result.ReportPath; }
                }
                catch (Exception ex) { status.ForeColor = TaiTheme.Warning; status.Text = "Chưa xuất được Excel: " + ex.Message; }
                finally { report.Enabled = true; }
                return;
            }
            if (string.IsNullOrWhiteSpace(result.ReportPath) || !File.Exists(result.ReportPath)) return;
            try { Process.Start(new ProcessStartInfo(result.ReportPath) { UseShellExecute = true }); }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Đã lưu báo cáo nhưng không mở được: " + ex.Message;
            }
        }

        private static string StatusText(CompletedCheckStatus value)
        {
            return value == CompletedCheckStatus.Warning ? "Warning" : value.ToString();
        }

        private static void ColorRow(DataGridViewRow row, CompletedCheckStatus value, bool isFieldGrid)
        {
            // Keep row surfaces clean white so 18-50 rows remain easy on the eyes; status pill carries the hue.
            row.DefaultCellStyle.BackColor = TaiTheme.Surface;
            row.DefaultCellStyle.SelectionBackColor = TaiTheme.AccentSoft;
            row.DefaultCellStyle.SelectionForeColor = TaiTheme.Text;

            Color statusColor = value == CompletedCheckStatus.NG ? TaiTheme.Danger
                : CompletedCheckReviewData.IsWarning(value) ? TaiTheme.Warning : TaiTheme.Success;
            row.Cells[0].Style.ForeColor = statusColor;

            if (isFieldGrid && value != CompletedCheckStatus.OK && row.Cells.Count > 2)
            {
                row.Cells[2].Style.ForeColor = statusColor;
                row.Cells[2].Style.SelectionForeColor = statusColor;
                row.Cells[2].Style.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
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
                TextRenderer.DrawText(g, result.Title, titleFont, new Point(48, 5), TaiTheme.Text,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                string subText = result.Canceled ? "Đã dừng · Kết quả đã kiểm tra" : result.Subtitle;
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

            CompletedCheckReviewItem item = SelectedItem;
            if (item == null) return;

            Rectangle badgeRect = new Rectangle(detailBanner.Width - 100, (detailBanner.Height - 28) / 2, 86, 28);
            DrawStatusPill(g, badgeRect, item.Status);
        }

        private void PaintCalloutCard(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            CompletedCheckStatus currentStatus = SelectedField?.Status
                ?? SelectedItem?.Status
                ?? CompletedCheckStatus.OK;

            Color fill = currentStatus == CompletedCheckStatus.NG ? TaiTheme.DangerSoft
                : CompletedCheckReviewData.IsWarning(currentStatus) ? TaiTheme.WarningSoft
                : TaiTheme.SuccessSoft;
            Color border = currentStatus == CompletedCheckStatus.NG ? TaiTheme.DangerBorder
                : CompletedCheckReviewData.IsWarning(currentStatus) ? TaiTheme.WarningBorder
                : TaiTheme.SuccessBorder;
            Color stripe = currentStatus == CompletedCheckStatus.NG ? TaiTheme.Danger
                : CompletedCheckReviewData.IsWarning(currentStatus) ? TaiTheme.Warning
                : TaiTheme.Success;

            if (currentStatus == CompletedCheckStatus.SKIP)
            { fill = TaiTheme.Page; border = TaiTheme.Border; stripe = TaiTheme.TextMuted; }
            if (calloutBody.BackColor != fill) calloutBody.BackColor = fill;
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

                // Left accent indicator on selected row
                if (isSelected)
                {
                    using (var accentBrush = new SolidBrush(TaiTheme.Accent))
                        e.Graphics.FillRectangle(accentBrush, e.CellBounds.X, e.CellBounds.Y, 3.5F, e.CellBounds.Height);
                }

                CompletedCheckStatus cellStatus = CompletedCheckStatus.OK;
                object tag = grid.Rows[e.RowIndex].Tag;
                if (tag is CompletedCheckReviewItem itemTag) cellStatus = itemTag.Status;
                else if (tag is CompletedCheckReviewField fieldTag) cellStatus = fieldTag.Status;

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

        private static void DrawStatusPill(Graphics g, Rectangle bounds, CompletedCheckStatus status)
        {
            TaiTheme.Prepare(g);
            Color fill = status == CompletedCheckStatus.NG ? TaiTheme.DangerSoft
                : CompletedCheckReviewData.IsWarning(status) ? TaiTheme.WarningSoft
                : TaiTheme.SuccessSoft;
            Color border = status == CompletedCheckStatus.NG ? TaiTheme.DangerBorder
                : CompletedCheckReviewData.IsWarning(status) ? TaiTheme.WarningBorder
                : TaiTheme.SuccessBorder;
            Color fg = status == CompletedCheckStatus.NG ? TaiTheme.Danger
                : CompletedCheckReviewData.IsWarning(status) ? TaiTheme.Warning
                : TaiTheme.Success;

            if (status == CompletedCheckStatus.SKIP)
            { fill = TaiTheme.Page; border = TaiTheme.Border; fg = TaiTheme.TextMuted; }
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
                StandardTab = true,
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

        private static ModernButton CompactButton(string text, bool primary, int width)
        {
            return new ModernButton
            {
                Text = text,
                Width = width,
                Height = 27,
                Kind = primary ? ModernButtonKind.Primary : ModernButtonKind.Standard,
                BorderRadius = 5,
                NormalColor = primary ? TaiTheme.Accent : TaiTheme.Surface,
                HoverColor = primary ? TaiTheme.AccentHover : TaiTheme.AccentSoft,
                PressColor = primary ? TaiTheme.AccentPressed : TaiTheme.SurfacePressed,
                BorderColor = primary ? TaiTheme.Accent : TaiTheme.BorderStrong,
                ForeColor = primary ? Color.White : TaiTheme.Text,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                Margin = new Padding(0, 0, 6, 0)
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

            public FilterPillButton(string label, int count, CompletedCheckStatus? status, Color hue, Color softFill, Color softBorder)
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

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                { OnClick(EventArgs.Empty); e.Handled = true; e.SuppressKeyPress = true; }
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

        // SOLIDWORKS runs a native MFC message loop that dispatches WM_KEYDOWN directly to
        // modeless child HWNDs without calling WinForms PreProcessMessage / ProcessCmdKey.
        // Intercept Up/Down/PageUp/PageDown/Home/End strictly while this review form is active.
        internal sealed class ReviewKeyboardHook : IDisposable
        {
            private const int GetMessageHook = 3;
            private const uint WmKeyDown = 0x0100;
            private const int VkControl = 0x11;
            private const int VkMenu = 0x12;
            private readonly MessageHook callback;
            private IntPtr hook;
            private readonly Form form;
            private readonly Func<Keys, IntPtr, bool> handleKey;

            internal ReviewKeyboardHook(Form owner, Func<Keys, IntPtr, bool> handleKey)
            {
                form = owner;
                this.handleKey = handleKey;
                callback = Route;
                hook = SetWindowsHookEx(GetMessageHook, callback, IntPtr.Zero, GetCurrentThreadId());
            }

            private IntPtr Route(int code, IntPtr wParam, IntPtr lParam)
            {
                if (code == 0 && wParam == new IntPtr(1) && lParam != IntPtr.Zero
                    && !form.IsDisposed && form.IsHandleCreated && form.Visible)
                {
                    var message = Marshal.PtrToStructure<NativeMessage>(lParam);
                    if (message.Id == WmKeyDown
                        && GetActiveWindow() == form.Handle
                        && (message.Window == form.Handle || IsChild(form.Handle, message.Window)))
                    {
                        Keys keyCode = (Keys)(int)message.WParam & Keys.KeyCode;
                        bool ctrlOrAlt = (GetKeyState(VkControl) & 0x8000) != 0 || (GetKeyState(VkMenu) & 0x8000) != 0;
                        if (!ctrlOrAlt && IsNavigationKey(keyCode))
                        {
                            try
                            {
                                if (handleKey(keyCode, message.Window))
                                {
                                    message.Id = 0; // WM_NULL. The form already handled the key.
                                    message.WParam = message.LParam = IntPtr.Zero;
                                    Marshal.StructureToPtr(message, lParam, false);
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine("[CHECK REVIEW KEYS] " + ex.Message);
                            }
                        }
                    }
                }
                return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            }

            public void Dispose()
            {
                if (hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(hook);
                    hook = IntPtr.Zero;
                }
            }

            private delegate IntPtr MessageHook(int code, IntPtr wParam, IntPtr lParam);

            [StructLayout(LayoutKind.Sequential)]
            private struct NativeMessage
            {
                public IntPtr Window;
                public uint Id;
                public IntPtr WParam;
                public IntPtr LParam;
                public uint Time;
                public int X;
                public int Y;
            }

            [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
            private static extern IntPtr SetWindowsHookEx(int type, MessageHook callback, IntPtr module, uint threadId);

            [DllImport("user32.dll", SetLastError = true)]
            private static extern bool UnhookWindowsHookEx(IntPtr handle);

            [DllImport("user32.dll")]
            private static extern IntPtr CallNextHookEx(IntPtr handle, int code, IntPtr wParam, IntPtr lParam);

            [DllImport("user32.dll")]
            private static extern IntPtr GetActiveWindow();

            [DllImport("user32.dll")]
            private static extern bool IsChild(IntPtr parent, IntPtr child);

            [DllImport("user32.dll")]
            private static extern short GetKeyState(int virtualKey);

            [DllImport("kernel32.dll")]
            private static extern uint GetCurrentThreadId();
        }
    }
}
