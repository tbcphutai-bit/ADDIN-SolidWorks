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
    internal sealed class SamePartCheckReviewForm : Form
    {
        private const string ReviewStatus = "REVIEW";
        private const string ExcludedStatus = SamePartReportV2Snapshot.ExcludedStatus;
        private const string DiagnosticsFilter = "DIAGNOSTICS";

        private readonly SamePartReportV2Snapshot reportSnapshot;
        private readonly List<SamePartGroupResult> displayEntries;
        private readonly string excelOutputDirectory;
        private readonly Action<SamePartItemResult, string> navigate;

        private readonly DataGridView groupGrid = Grid("groupGrid");
        private readonly DataGridView partGrid = Grid("partGrid");

        private readonly Label selectedGroupTitle = TextLabel("Chọn một mục để xem chi tiết.", true);
        private readonly Label selectedGroupSubtext = TextLabel("", false);
        private readonly Label groupCountBadge = new Label();
        private readonly Label calloutHeader = new Label();
        private readonly Label calloutBody = new Label();
        private readonly Label calloutFooter = new Label();
        private readonly Label status = TextLabel("", false);

        private readonly Panel calloutCard = new Panel();
        private readonly Panel detailBanner = new Panel();

        private readonly ModernButton btnOpenPart = Button("Mở Part 3D", true, 140);
        private readonly ModernButton btnOpenAssembly = Button("Mở Assembly", false, 130);
        private readonly ModernButton btnOpenFolder = Button("Mở thư mục", false, 120);
        private readonly ModernButton btnTechnicalDetails = Button("Chi tiết kỹ thuật", false, 140);
        private readonly ModernButton btnExportExcel = Button("Xuất Excel...", false, 130);

        private readonly List<FilterPillButton> filterPills = new List<FilterPillButton>();

        private string activeFilter;
        private bool selecting;

        internal SamePartGroupResult SelectedGroup
        {
            get { return groupGrid.CurrentRow?.Tag as SamePartGroupResult; }
        }

        internal SamePartItemResult SelectedItem
        {
            get { return partGrid.CurrentRow?.Tag as SamePartItemResult; }
        }

        internal SamePartCheckReviewForm(SamePartCheckResult completed,
            Action<SamePartItemResult, string> openLocation,
            string excelDir = null)
        {
            if (completed == null) throw new ArgumentNullException(nameof(completed));
            reportSnapshot = completed.EnsureSnapshot();
            displayEntries = BuildDisplayEntries(reportSnapshot);
            excelOutputDirectory = !string.IsNullOrWhiteSpace(excelDir) ? excelDir : completed.OutputDirectory;
            navigate = openLocation;
            Name = "SamePartCheckReviewForm";
            Text = "TAI TOOL — KẾT QUẢ CHECK SAME PART";
            Size = new Size(1320, 820);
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
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

            // 1. Top Header Card (Style C: Modern SaaS Inspector Ribbon - 2-row layout de khong bao gio bi khuat nut loc)
            var ribbonCard = CreateCardPanel(new Padding(10, 4, 10, 4));
            var ribbon = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 2,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ribbon.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
            ribbon.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            ribbon.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

            var brandPanel = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            brandPanel.Paint += PaintBrandHeader;
            ribbon.Controls.Add(brandPanel, 0, 0);

            var summaryInfoLabel = new Label
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
                ForeColor = TaiTheme.TextMuted,
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = TaiTheme.Surface
            };
            ribbon.Controls.Add(summaryInfoLabel, 1, 0);

            var filterBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoScroll = true,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = new Padding(0, 4, 0, 0)
            };

            Action updateFilterHeight = () =>
            {
                if (filterBar.Controls.Count == 0) return;
                int maxBottom = 0;
                foreach (Control c in filterBar.Controls)
                {
                    if (c.Visible)
                        maxBottom = Math.Max(maxBottom, c.Bottom);
                }
                int neededH = Math.Max(42, maxBottom + 6);
                if (ribbon.RowStyles.Count >= 2 && Math.Abs(ribbon.RowStyles[1].Height - neededH) > 2)
                {
                    ribbon.RowStyles[1].Height = neededH;
                    if (root.RowStyles.Count >= 1)
                        root.RowStyles[0].Height = 44 + neededH + 8;
                }
            };
            filterBar.Layout += (s, e) => updateFilterHeight();
            Resize += (s, e) => updateFilterHeight();

            AddFilterPill(filterBar, null, TaiTheme.Accent, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
            AddFilterPill(filterBar, "SAME FULL", TaiTheme.Success, TaiTheme.SuccessSoft, TaiTheme.SuccessBorder);
            AddFilterPill(filterBar, "SAME TOLERANCE",
                Color.FromArgb(13, 148, 136), Color.FromArgb(204, 251, 241), Color.FromArgb(153, 246, 228));
            AddFilterPill(filterBar, "CHECK MIRROR",
                Color.FromArgb(124, 58, 237), Color.FromArgb(245, 243, 255), Color.FromArgb(221, 214, 254));
            AddFilterPill(filterBar, DiagnosticsFilter,
                Color.FromArgb(100, 116, 139), Color.FromArgb(241, 245, 249), Color.FromArgb(203, 213, 225));

            ribbon.Controls.Add(filterBar, 0, 1);
            ribbon.SetColumnSpan(filterBar, 3);

            var reportWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Padding = new Padding(0, 4, 0, 4), Margin = Padding.Empty };
            btnExportExcel.Name = "btnExportExcel";
            btnExportExcel.Height = 34;
            btnExportExcel.Dock = DockStyle.Fill;
            btnExportExcel.Click += btnExportExcel_Click;
            btnExportExcel.Enabled = true;
            reportWrap.Controls.Add(btnExportExcel);
            ribbon.Controls.Add(reportWrap, 2, 0);

            string assembly = Path.GetFileName(reportSnapshot.AssemblyPath);
            string scanState = completed.Canceled ? "Đã dừng ở" : "Đã duyệt";
            summaryInfoLabel.Text = $"Assembly {assembly}\r\n{scanState} {reportSnapshot.ProcessedRows}/{reportSnapshot.CheckedRows} dòng BOM";
            if (reportSnapshot.ExcludedCount > 0)
                summaryInfoLabel.Text += $" · {reportSnapshot.ExcludedCount} bỏ qua";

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
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40F));
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60F));

            // Left Master Card (Nhóm chi tiết trùng lặp)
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

            // Dark Navy Banner for Left Header
            var itemHeader = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(30, 41, 59),
                Margin = Padding.Empty,
                Padding = new Padding(26, 0, 12, 0)
            };
            itemHeader.Paint += PaintLeftHeader;

            var itemTitle = TextLabel("KẾT QUẢ SO SÁNH", true);
            itemTitle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            itemTitle.ForeColor = Color.White;

            groupCountBadge.AutoSize = false;
            groupCountBadge.Dock = DockStyle.Right;
            groupCountBadge.Width = 120;
            groupCountBadge.TextAlign = ContentAlignment.MiddleRight;
            groupCountBadge.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            groupCountBadge.ForeColor = Color.FromArgb(203, 213, 225);
            groupCountBadge.BackColor = Color.Transparent;

            itemHeader.Controls.Add(itemTitle);
            itemHeader.Controls.Add(groupCountBadge);

            var itemGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 6), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            itemGridWrap.Controls.Add(groupGrid);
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
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 116));
            detailPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            detailPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

            // Selected Group Header Banner (Dark Navy)
            detailBanner.Dock = DockStyle.Fill;
            detailBanner.BackColor = Color.FromArgb(30, 41, 59);
            detailBanner.Padding = new Padding(26, 10, 190, 8);
            detailBanner.Margin = Padding.Empty;
            UIHelper.EnableDoubleBuffer(detailBanner);
            detailBanner.Paint += PaintDetailBanner;
            detailBanner.Resize += (s, e) => detailBanner.Invalidate();

            selectedGroupTitle.Name = "selectedGroupTitle";
            selectedGroupTitle.Dock = DockStyle.Top;
            selectedGroupTitle.Height = 24;
            selectedGroupTitle.Font = new Font("Segoe UI", 11.5F, FontStyle.Bold);
            selectedGroupTitle.ForeColor = Color.White;
            selectedGroupTitle.AutoEllipsis = true;
            selectedGroupTitle.BackColor = Color.Transparent;

            selectedGroupSubtext.Dock = DockStyle.Fill;
            selectedGroupSubtext.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            selectedGroupSubtext.ForeColor = Color.FromArgb(148, 163, 184);
            selectedGroupSubtext.AutoEllipsis = true;
            selectedGroupSubtext.BackColor = Color.Transparent;

            detailBanner.Controls.Add(selectedGroupSubtext);
            detailBanner.Controls.Add(selectedGroupTitle);
            detailPane.Controls.Add(detailBanner, 0, 0);

            var partGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            partGridWrap.Controls.Add(partGrid);
            detailPane.Controls.Add(partGridWrap, 0, 2);

            // Callout Card for Difference / Similarity Analysis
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
            calloutHeader.ForeColor = TaiTheme.Success;
            calloutHeader.BackColor = Color.Transparent;

            calloutBody.Dock = DockStyle.Fill;
            calloutBody.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            calloutBody.ForeColor = TaiTheme.Text;
            calloutBody.BackColor = Color.Transparent;

            calloutFooter.Dock = DockStyle.Bottom;
            calloutFooter.Height = 24;
            calloutFooter.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            calloutFooter.ForeColor = TaiTheme.TextMuted;
            calloutFooter.BackColor = Color.Transparent;

            calloutCard.Controls.Add(calloutBody);
            calloutCard.Controls.Add(calloutHeader);
            calloutCard.Controls.Add(calloutFooter);
            calloutWrap.Controls.Add(calloutCard);
            detailPane.Controls.Add(calloutWrap, 0, 1);

            // Bottom Action Bar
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
            actions.Controls.Add(btnOpenPart);
            actions.Controls.Add(btnOpenAssembly);
            actions.Controls.Add(btnOpenFolder);
            actions.Controls.Add(btnTechnicalDetails);

            var hintLabel = TextLabel("Bấm đúp một dòng để mở Part 3D.", false);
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
            status.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            status.ForeColor = TaiTheme.TextMuted;
            status.AutoEllipsis = true;
            statusWrap.Controls.Add(status);
            root.Controls.Add(statusWrap, 0, 2);

            Controls.Add(root);

            // Events
            groupGrid.CurrentCellChanged += (sender, args) =>
            {
                groupGrid.Invalidate();
                SelectGroup();
            };
            partGrid.CurrentCellChanged += (sender, args) =>
            {
                if (selecting) return;
                partGrid.Invalidate();
                UpdateDifferenceCallout();
                UpdateActionButtons();
            };
            partGrid.CellDoubleClick += (sender, args) =>
            {
                if (args.RowIndex >= 0) NavigateSelected("part");
            };
            btnOpenPart.Click += (sender, args) => NavigateSelected("part");
            btnOpenAssembly.Click += (sender, args) => NavigateSelected("assembly");
            btnOpenFolder.Click += (sender, args) => NavigateSelected("folder");
            btnTechnicalDetails.Click += (sender, args) => ShowTechnicalDetailsDialog();

            UpdateFilterPills();
            DisplayGroups();
        }

        private void ConfigureGrids()
        {
            // Left Master Grid (Groups)
            groupGrid.Columns.Add("Status", "Kết luận");
            groupGrid.Columns.Add("Parts", "Số BOM");
            groupGrid.Columns.Add("Deviation", "Sai lệch");
            groupGrid.Columns[0].Width = 175;
            groupGrid.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            groupGrid.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            groupGrid.Columns[2].Width = 100;
            groupGrid.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            groupGrid.Columns[2].HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;

            // Right Inspector Grid (Parts in selected group)
            partGrid.Columns.Add("BuhinNo", "Số BOM");
            partGrid.Columns.Add("ComponentName", "Tên chi tiết");
            partGrid.Columns.Add("Material", "Vật liệu");
            partGrid.Columns.Add("Thickness", "Bề dày (mm)");
            partGrid.Columns[0].Width = 90;
            partGrid.Columns[0].DefaultCellStyle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            partGrid.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            partGrid.Columns[2].Width = 95;
            partGrid.Columns[3].Width = 110;

            groupGrid.CellPainting += PaintGroupCell;
        }

        private void AddFilterPill(FlowLayoutPanel bar, string filterKey, Color hue, Color fill, Color border)
        {
            int count = displayEntries.Count(group => MatchesFilter(group, filterKey));
            if (filterKey == DiagnosticsFilter && count == 0) return;
            string label = filterKey == null ? "Tất cả kết quả" : FormatStatusLabel(filterKey);
            var pill = new FilterPillButton(label, filterKey == DiagnosticsFilter ? (int?)null : count,
                filterKey, hue, fill, border);
            pill.Click += (s, e) => ApplyFilter(activeFilter == filterKey ? null : filterKey);
            filterPills.Add(pill);
            bar.Controls.Add(pill);
        }

        private void ApplyFilter(string filter)
        {
            if (activeFilter == filter) return;
            activeFilter = filter;
            UpdateFilterPills();
            DisplayGroups();
        }

        private void UpdateFilterPills()
        {
            foreach (FilterPillButton pill in filterPills)
                pill.IsActive = activeFilter == pill.FilterKey;
        }

        internal void PositionOnScreen(Rectangle workingArea)
        {
            StartPosition = FormStartPosition.Manual;
            Width = Math.Min(Width, workingArea.Width);
            Height = Math.Min(Height, workingArea.Height);
            Left = workingArea.Left + Math.Max(0, (workingArea.Width - Width) / 2);
            Top = workingArea.Top + Math.Max(0, (workingArea.Height - Height) / 2);
        }

        private static List<SamePartGroupResult> BuildDisplayEntries(SamePartReportV2Snapshot snapshot)
        {
            var entries = snapshot.Rows.Where(row => row.GroupRef != null)
                .Select(row => row.GroupRef).ToList();
            foreach (string category in new[] { "UNVERIFIED", "ERROR", "NO_MATCH", ExcludedStatus })
            {
                var items = snapshot.Rows.Where(row => row.GroupRef == null && row.StatusCode == category)
                    .SelectMany(row => row.Items).ToList();
                if (items.Count == 0) continue;

                var entry = new SamePartGroupResult { Status = category, Note = FormatStatusDescription(category) };
                entry.Items.AddRange(items);
                entries.Add(entry);
            }
            return entries;
        }

        private static string GetDisplayStatus(SamePartGroupResult group)
        {
            return group.GroupNumber > 0 && group.Status != "SAME FLAT" && group.VerificationStatus != "VERIFIED_SAME"
                ? ReviewStatus : group.Status;
        }

        private static bool MatchesFilter(SamePartGroupResult group, string filter)
        {
            string status = GetDisplayStatus(group);
            bool primary = status == "SAME FULL" || status == "SAME TOLERANCE" || status == "CHECK MIRROR";
            if (filter == null) return primary;
            if (filter == DiagnosticsFilter) return !primary;
            return status == filter;
        }

        private void DisplayGroups()
        {
            selecting = true;
            try
            {
                groupGrid.Rows.Clear();
                foreach (SamePartGroupResult group in displayEntries.Where(group => MatchesFilter(group, activeFilter))
                    .OrderBy(group => DisplayOrder(GetDisplayStatus(group))))
                {
                    string displayStatus = GetDisplayStatus(group);
                    bool isGroup = group.GroupNumber > 0;
                    string partList = isGroup ? FormatBuhinList(group.Items) : group.Items.Count + " chi tiết";
                    int index = groupGrid.Rows.Add(
                        FormatStatusLabel(displayStatus),
                        partList,
                        FormatDeviation(group));
                    DataGridViewRow row = groupGrid.Rows[index];
                    row.Tag = group;
                    row.Cells["Parts"].ToolTipText = partList;
                }

                groupCountBadge.Text = groupGrid.Rows.Count + (activeFilter == DiagnosticsFilter ? " mục" : " cặp");

                if (groupGrid.Rows.Count > 0)
                    groupGrid.CurrentCell = groupGrid.Rows[0].Cells[0];
            }
            finally { selecting = false; }
            SelectGroup();
        }

        private static string FormatBuhinList(IEnumerable<SamePartItemResult> items)
        {
            var byNumber = items.GroupBy(item =>
            {
                string id = (item.BuhinNo ?? "").Trim();
                if (id.Length == 0) id = Path.GetFileName(item.PartPath ?? "");
                return id.Length == 0 ? "?" : id;
            }, StringComparer.OrdinalIgnoreCase);
            return string.Join(" ↔ ", byNumber.Select(group =>
            {
                int records = group.Count();
                if (records == 1) return group.Key;
                int files = group.Select(item => (item.PartPath ?? "").Trim()).Where(path => path.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count();
                return files > 1 ? $"{group.Key} ({files} tệp)" : $"{group.Key} ({records} bản ghi)";
            }));
        }

        private static int DisplayOrder(string status)
        {
            switch (status)
            {
                case "SAME FULL": return 0;
                case "SAME TOLERANCE": return 1;
                case "CHECK MIRROR": return 2;
                default: return 3;
            }
        }

        private static string FormatDeviation(SamePartGroupResult group)
        {
            return group.AppliedToleranceMm.HasValue && group.ActualDeviationMm.HasValue
                ? group.ActualDeviationMm.Value.ToString("0.####") + " mm" : "—";
        }

        private void SelectGroup()
        {
            if (selecting) return;
            SamePartGroupResult group = SelectedGroup;
            selecting = true;
            try
            {
                partGrid.Rows.Clear();
                if (group == null)
                {
                    selectedGroupTitle.Text = string.IsNullOrEmpty(activeFilter)
                        ? "Chưa phát hiện cặp phù hợp"
                        : "Chưa có kết quả ở mục này";
                    selectedGroupSubtext.Text = "";
                }
                else
                {
                    selectedGroupTitle.Text = group.GroupNumber > 0
                        ? "BOM " + FormatBuhinList(group.Items) : FormatStatusLabel(GetDisplayStatus(group));
                    selectedGroupSubtext.Text = group.GroupNumber > 0 ? "" : group.Items.Count + " chi tiết";

                    foreach (SamePartItemResult item in group.Items)
                    {
                        string modelName = GetPartName(item);
                        int index = partGrid.Rows.Add(
                            item.BuhinNo ?? "",
                            modelName,
                            item.Material ?? "",
                            item.Thickness ?? "");
                        DataGridViewRow row = partGrid.Rows[index];
                        row.Tag = item;
                        row.Cells["ComponentName"].ToolTipText = modelName;
                    }

                    if (partGrid.Rows.Count > 0)
                        partGrid.CurrentCell = partGrid.Rows[0].Cells[0];
                }
                detailBanner.Invalidate();
            }
            finally { selecting = false; }

            UpdateDifferenceCallout();
            UpdateActionButtons();
        }

        private static string GetPartName(SamePartItemResult item)
        {
            string path = item.PartPath ?? "";
            int separator = path.LastIndexOfAny(new[] { '\\', '/' });
            string name = path.Substring(separator + 1);
            if (name.EndsWith(".SLDPRT", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - ".SLDPRT".Length);
            if (!string.IsNullOrWhiteSpace(name)) return name;
            return !string.IsNullOrWhiteSpace(item.BomFileName) ? item.BomFileName : item.ComponentName ?? "";
        }

        private void UpdateDifferenceCallout()
        {
            SamePartGroupResult group = SelectedGroup;
            if (group == null)
            {
                calloutHeader.Text = "KẾT QUẢ LẦN QUÉT";
                calloutHeader.ForeColor = TaiTheme.TextMuted;
                calloutBody.Text = filterPills.Any(pill => pill.FilterKey == DiagnosticsFilter)
                    ? "Bấm Chi tiết quét để xem những chi tiết cần đối chiếu thêm." : "";
                calloutFooter.Text = "";
                calloutCard.Invalidate();
                return;
            }

            string status = GetDisplayStatus(group);
            SamePartItemResult selItem = SelectedItem;

            string headerTitle = "THÔNG TIN CHI TIẾT";
            Color headerColor = TaiTheme.Text;

            switch (status)
            {
                case "SAME FULL":
                    headerTitle = "TRÙNG NHAU";
                    headerColor = TaiTheme.Success;
                    break;
                case "SAME TOLERANCE":
                    headerTitle = "LỆCH TRONG DUNG SAI";
                    headerColor = Color.FromArgb(13, 148, 136);
                    break;
                case "SAME GEOMETRY":
                    headerTitle = "TRÙNG HÌNH HỌC 3D";
                    headerColor = TaiTheme.Accent;
                    break;
                case "SAME FLAT":
                    headerTitle = "CHỈ XÁC MINH PHÔI TRẢI";
                    headerColor = TaiTheme.Warning;
                    break;
                case "CHECK MIRROR":
                    headerTitle = "ĐỐI XỨNG GƯƠNG";
                    headerColor = Color.FromArgb(124, 58, 237);
                    break;
                case ReviewStatus:
                    headerTitle = group.FlatCheckStatus == "VERIFIED_SAME"
                        ? "TRÙNG PHÔI TRẢI · 3D CHƯA XÁC MINH"
                        : "CẦN XEM LẠI KẾT QUẢ SO SÁNH";
                    headerColor = TaiTheme.Warning;
                    break;
                case "UNVERIFIED":
                    headerTitle = "CHƯA ĐỦ DỮ LIỆU HÌNH HỌC";
                    headerColor = Color.FromArgb(217, 119, 6);
                    break;
                case "NO_MATCH":
                    headerTitle = "CHƯA TÌM THẤY CẶP PHÙ HỢP";
                    headerColor = Color.FromArgb(100, 116, 139);
                    break;
                case ExcludedStatus:
                    headerTitle = "BỎ QUA NGOÀI PHẠM VI";
                    headerColor = Color.FromArgb(100, 116, 139);
                    break;
                case "ERROR":
                    headerTitle = "LỖI ĐỌC TỆP HOẶC SOLIDWORKS API";
                    headerColor = TaiTheme.Danger;
                    break;
            }

            calloutHeader.Text = headerTitle;
            calloutHeader.ForeColor = headerColor;

            string meaning = status == ReviewStatus || string.IsNullOrWhiteSpace(group.MeaningExplanation)
                ? group.Note : group.MeaningExplanation;
            if (status == "UNVERIFIED" && selItem != null && !string.IsNullOrWhiteSpace(selItem.UnverifiedReasonFriendly))
            {
                meaning = $"BOM {selItem.BuhinNo} · {selItem.UnverifiedReasonFriendly}";
            }
            else if (status == ExcludedStatus && selItem != null)
            {
                meaning = $"BOM {selItem.BuhinNo} · {selItem.Error}";
            }

            calloutBody.Text = meaning;
            calloutFooter.Text = group.AppliedToleranceMm.HasValue && group.ActualDeviationMm.HasValue
                ? $"Sai lệch lớn nhất {FormatDeviation(group)} · Dung sai biên dạng {group.AppliedToleranceMm.Value:0.####} mm"
                : "";

            calloutCard.Invalidate();
        }

        private void UpdateActionButtons()
        {
            SamePartItemResult item = SelectedItem;
            bool hasItem = item != null && item.StatusCode != ExcludedStatus && !string.IsNullOrWhiteSpace(item.PartPath);
            btnOpenPart.Enabled = hasItem && File.Exists(item.PartPath);
            btnOpenAssembly.Enabled = hasItem && item.AssemblyPaths != null && item.AssemblyPaths.Any(p => File.Exists(p));
            btnOpenFolder.Enabled = hasItem;
        }

        private void NavigateSelected(string targetType)
        {
            SamePartItemResult item = SelectedItem;
            if (item == null || item.StatusCode == ExcludedStatus || navigate == null) return;
            try
            {
                navigate(item, targetType);
            }
            catch (Exception ex)
            {
                status.ForeColor = TaiTheme.Warning;
                status.Text = "Không mở được đối tượng: " + ex.Message;
            }
        }

        private void btnExportExcel_Click(object sender, EventArgs e)
        {
            if (reportSnapshot == null) return;
            btnExportExcel.Enabled = false;
            try
            {
                string path;
                if (SamePartReportV2Excel.SaveWithDialog(reportSnapshot, this, excelOutputDirectory, out path))
                {
                    status.ForeColor = TaiTheme.Success;
                    status.Text = "Đã xuất Excel thành công: " + Path.GetFileName(path);
                    MessageBox.Show(this, "Đã xuất Excel thành công:\n" + path,
                        "CHECK SAME PART", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            finally
            {
                btnExportExcel.Enabled = true;
            }
        }

        private static string FormatStatusLabel(string status)
        {
            switch (status)
            {
                case "SAME FULL": return "Trùng nhau";
                case "SAME TOLERANCE": return "Lệch trong dung sai";
                case "SAME GEOMETRY": return "Khác vật liệu/bề dày";
                case "SAME FLAT": return "Chỉ xác minh phôi";
                case "CHECK MIRROR": return "Đối xứng gương";
                case DiagnosticsFilter: return "Chi tiết quét";
                case ReviewStatus: return "Cần xem lại";
                case "UNVERIFIED": return "Thiếu dữ liệu";
                case "ERROR": return "Lỗi";
                case "NO_MATCH": return "Chưa thấy cặp phù hợp";
                case ExcludedStatus: return "Bỏ qua";
                default: return status ?? "";
            }
        }

        private static string FormatStatusDescription(string status)
        {
            switch (status)
            {
                case "UNVERIFIED": return "Chưa đủ dữ liệu hình học để xác minh tự động. Chọn từng bản ghi để xem lý do.";
                case "ERROR": return "Chọn bản ghi và mở Chi tiết kỹ thuật để xem lỗi đọc.";
                case "NO_MATCH": return "Lần quét này chưa phát hiện cặp phù hợp cho các chi tiết trong danh sách.";
                case ExcludedStatus: return "Chọn từng tham chiếu để xem đường dẫn và lý do bỏ qua.";
                default: return "";
            }
        }

        private void PaintBrandHeader(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            Rectangle iconRect = new Rectangle(2, 6, 36, 36);
            TaiTheme.FillRound(g, iconRect, 8, TaiTheme.Accent, TaiTheme.Accent);

            // Draw overlapping squares icon (symbolizing Same / Duplication)
            using (var pen = new Pen(Color.White, 2F))
            {
                pen.LineJoin = LineJoin.Round;
                Rectangle sq1 = new Rectangle(iconRect.X + 7, iconRect.Y + 7, 14, 14);
                Rectangle sq2 = new Rectangle(iconRect.X + 13, iconRect.Y + 13, 14, 14);

                g.DrawRectangle(pen, sq2);
                using (var fillBrush = new SolidBrush(TaiTheme.Accent))
                    g.FillRectangle(fillBrush, sq1);
                g.DrawRectangle(pen, sq1);
            }

            int textLeft = iconRect.Right + 12;
            using (var titleFont = new Font("Segoe UI", 12F, FontStyle.Bold))
            using (var subFont = new Font("Segoe UI", 9F, FontStyle.Regular))
            {
                TextRenderer.DrawText(g, "KẾT QUẢ CHECK SAME PART", titleFont, new Point(textLeft, 6), TaiTheme.Text,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, "So khớp hình học 3D, phôi trải và đối xứng", subFont, new Point(textLeft, 28), TaiTheme.TextMuted,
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
            using (var brush = new SolidBrush(Color.FromArgb(56, 189, 248)))
                g.FillRectangle(brush, pillX, pillY, 3.5F, pillH);

            SamePartGroupResult group = SelectedGroup;
            if (group == null) return;

            Rectangle badgeRect = new Rectangle(detailBanner.Width - 180, (detailBanner.Height - 28) / 2, 168, 28);
            DrawStatusPill(g, badgeRect, GetDisplayStatus(group));
        }

        private void PaintCalloutCard(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);

            SamePartGroupResult group = SelectedGroup;
            string status = group == null ? "NO_MATCH" : GetDisplayStatus(group);

            Color fill = TaiTheme.SuccessSoft;
            Color border = TaiTheme.SuccessBorder;
            Color stripe = TaiTheme.Success;

            if (status == "SAME TOLERANCE")
            {
                fill = Color.FromArgb(204, 251, 241);
                border = Color.FromArgb(153, 246, 228);
                stripe = Color.FromArgb(13, 148, 136);
            }
            else if (status == "SAME GEOMETRY")
            {
                fill = TaiTheme.AccentSoft;
                border = TaiTheme.AccentBorder;
                stripe = TaiTheme.Accent;
            }
            else if (status == "SAME FLAT" || status == ReviewStatus)
            {
                fill = TaiTheme.WarningSoft;
                border = TaiTheme.WarningBorder;
                stripe = TaiTheme.Warning;
            }
            else if (status == "CHECK MIRROR")
            {
                fill = Color.FromArgb(245, 243, 255);
                border = Color.FromArgb(221, 214, 254);
                stripe = Color.FromArgb(124, 58, 237);
            }
            else if (status == "UNVERIFIED")
            {
                fill = Color.FromArgb(254, 243, 199);
                border = Color.FromArgb(253, 230, 138);
                stripe = Color.FromArgb(217, 119, 6);
            }
            else if (status == "NO_MATCH" || status == ExcludedStatus)
            {
                fill = Color.FromArgb(241, 245, 249);
                border = Color.FromArgb(203, 213, 225);
                stripe = Color.FromArgb(100, 116, 139);
            }
            else if (status == "ERROR")
            {
                fill = TaiTheme.DangerSoft;
                border = TaiTheme.DangerBorder;
                stripe = TaiTheme.Danger;
            }

            e.Graphics.Clear(TaiTheme.Surface);
            Rectangle rect = new Rectangle(0, 0, calloutCard.Width - 1, calloutCard.Height - 1);
            TaiTheme.FillRound(g, rect, 8, fill, border);

            using (var stripeBrush = new SolidBrush(stripe))
            {
                g.FillRectangle(stripeBrush, new Rectangle(1, 6, 5, Math.Max(4, calloutCard.Height - 12)));
            }
        }

        private static void PaintGroupCell(object sender, DataGridViewCellPaintingEventArgs e)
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

                object tag = grid.Rows[e.RowIndex].Tag;
                string cellStatus = tag is SamePartGroupResult groupTag ? GetDisplayStatus(groupTag) : "NO_MATCH";

                int pillW = Math.Min(165, e.CellBounds.Width - 10);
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

        private static void DrawStatusPill(Graphics g, Rectangle bounds, string status)
        {
            TaiTheme.Prepare(g);

            Color fill = TaiTheme.SuccessSoft;
            Color border = TaiTheme.SuccessBorder;
            Color fg = TaiTheme.Success;

            if (status == "SAME TOLERANCE")
            {
                fill = Color.FromArgb(204, 251, 241);
                border = Color.FromArgb(153, 246, 228);
                fg = Color.FromArgb(13, 148, 136);
            }
            else if (status == "SAME GEOMETRY")
            {
                fill = TaiTheme.AccentSoft;
                border = TaiTheme.AccentBorder;
                fg = TaiTheme.Accent;
            }
            else if (status == "SAME FLAT" || status == ReviewStatus)
            {
                fill = TaiTheme.WarningSoft;
                border = TaiTheme.WarningBorder;
                fg = TaiTheme.Warning;
            }
            else if (status == "CHECK MIRROR")
            {
                fill = Color.FromArgb(245, 243, 255);
                border = Color.FromArgb(221, 214, 254);
                fg = Color.FromArgb(124, 58, 237);
            }
            else if (status == "UNVERIFIED")
            {
                fill = Color.FromArgb(254, 243, 199);
                border = Color.FromArgb(253, 230, 138);
                fg = Color.FromArgb(217, 119, 6);
            }
            else if (status == "NO_MATCH" || status == ExcludedStatus)
            {
                fill = Color.FromArgb(241, 245, 249);
                border = Color.FromArgb(203, 213, 225);
                fg = Color.FromArgb(100, 116, 139);
            }
            else if (status == "ERROR")
            {
                fill = TaiTheme.DangerSoft;
                border = TaiTheme.DangerBorder;
                fg = TaiTheme.Danger;
            }

            TaiTheme.FillRound(g, bounds, bounds.Height / 2, fill, border);

            int dotSize = 7;
            int dotX = bounds.X + 8;
            int dotY = bounds.Y + (bounds.Height - dotSize) / 2;
            using (var brush = new SolidBrush(fg))
                g.FillEllipse(brush, dotX, dotY, dotSize, dotSize);

            Rectangle textRect = new Rectangle(dotX + dotSize + 4, bounds.Y, bounds.Width - (dotSize + 14), bounds.Height);
            using (var font = new Font("Segoe UI", 8.5F, FontStyle.Bold))
            {
                TextRenderer.DrawText(g, FormatStatusLabel(status), font, textRect, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
        }

        private void ShowTechnicalDetailsDialog()
        {
            SamePartGroupResult group = SelectedGroup;
            SamePartItemResult item = SelectedItem;
            if (group == null && item == null) return;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== THÔNG TIN KỸ THUẬT CHECK SAME PART ===");
            if (group != null && group.GroupNumber > 0)
            {
                sb.AppendLine($"Nhóm: {group.GroupNumber} ({group.Status})");
                sb.AppendLine($"VerificationStatus: {group.VerificationStatus}");
                sb.AppendLine($"AppliedToleranceMm: {(group.AppliedToleranceMm.HasValue ? group.AppliedToleranceMm.Value.ToString() : "N/A")}");
                sb.AppendLine($"ActualDeviationMm: {(group.ActualDeviationMm.HasValue ? group.ActualDeviationMm.Value.ToString() : "N/A")}");
                sb.AppendLine($"FlatCheckStatus: {group.FlatCheckStatus}");
                sb.AppendLine($"FoldedCheckStatus: {group.FoldedCheckStatus}");
                if (!string.IsNullOrWhiteSpace(group.TechnicalDetails))
                    sb.AppendLine($"TechnicalDetails: {group.TechnicalDetails}");
            }
            if (item != null)
            {
                sb.AppendLine();
                sb.AppendLine($"Chi tiết đang chọn: BOM {item.BuhinNo} - {item.ComponentName}");
                sb.AppendLine($"PartPath: {item.PartPath}");
                sb.AppendLine($"Cấu hình 3D: {item.Configuration}");
                sb.AppendLine($"Cấu hình trải: {item.FlatConfiguration}");
                sb.AppendLine($"Material: {item.Material} | Thickness: {item.Thickness}");
                if (!string.IsNullOrWhiteSpace(item.Error))
                    sb.AppendLine($"Lý do: {item.Error}");
                if (!string.IsNullOrWhiteSpace(item.TechnicalDetails) && item.TechnicalDetails != item.Error)
                    sb.AppendLine(item.TechnicalDetails);
                if (item.FoldedBroadMetrics != null)
                {
                    sb.AppendLine($"Folded COM: ({item.FoldedBroadMetrics.CenterOfMassX:F2}, {item.FoldedBroadMetrics.CenterOfMassY:F2}, {item.FoldedBroadMetrics.CenterOfMassZ:F2}) mm");
                    sb.AppendLine($"Folded Volume: {item.FoldedBroadMetrics.VolumeMm3:F2} mm3 | Area: {item.FoldedBroadMetrics.AreaMm2:F2} mm2");
                }
            }

            MessageBox.Show(this, sb.ToString(), "Thông tin kỹ thuật", MessageBoxButtons.OK, MessageBoxIcon.Information);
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

        // Interactive Filter Pill Button
        private sealed class FilterPillButton : Control
        {
            private readonly string label;
            private readonly int? count;
            private readonly Color hue;
            private readonly Color softFill;
            private readonly Color softBorder;
            private bool hovered;
            private bool isActive;

            public string FilterKey { get; }

            public bool IsActive
            {
                get { return isActive; }
                set { if (isActive != value) { isActive = value; Invalidate(); } }
            }

            public FilterPillButton(string label, int? count, string filterKey, Color hue, Color softFill, Color softBorder)
            {
                this.label = label;
                this.count = count;
                FilterKey = filterKey;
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

            private static int MeasureWidth(string text, int? num)
            {
                using (var f1 = new Font("Segoe UI", 9.5F, FontStyle.Regular))
                using (var f2 = new Font("Segoe UI", 10.5F, FontStyle.Bold))
                {
                    int w1 = TextRenderer.MeasureText(text, f1).Width;
                    int w2 = num.HasValue ? TextRenderer.MeasureText(num.Value.ToString(), f2).Width + 11 : 0;
                    return Math.Max(88, w1 + w2 + 40);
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
                    Size lblSize = TextRenderer.MeasureText(g, label, lblFont, Size.Empty, TextFormatFlags.NoPadding);
                    int textY = (Height - lblSize.Height) / 2;
                    TextRenderer.DrawText(g, label, lblFont, new Point(dotX + dotSize + 7, textY), lblColor,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                    if (count.HasValue)
                    {
                        Color cntColor = isActive || count.Value > 0 ? hue : TaiTheme.TextMuted;
                        string cntText = count.Value.ToString();
                        Size cntSize = TextRenderer.MeasureText(g, cntText, cntFont, Size.Empty, TextFormatFlags.NoPadding);
                        int cntY = (Height - cntSize.Height) / 2;
                        TextRenderer.DrawText(g, cntText, cntFont, new Point(Width - cntSize.Width - 13, cntY), cntColor,
                            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                    }
                }
            }
        }
    }
}
