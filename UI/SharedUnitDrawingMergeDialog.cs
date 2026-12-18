using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ADDIN.Commands;

namespace ADDIN.UI
{
    internal sealed class SharedUnitDrawingMergeDialog : Form
    {
        private sealed class GroupSelectionState
        {
            public SharedUnitMergeGroup Group;
            public bool Selected;
            public string SelectedBaseDrawingPath;
        }

        private sealed class BaseDrawingChoice
        {
            public string DisplayText = "";
            public string DrawingPath = "";
            public override string ToString() { return DisplayText; }
        }

        private readonly List<GroupSelectionState> states = new List<GroupSelectionState>();
        private readonly Action<string, string> inspectCallback;
        private readonly DataGridView groupGrid = CreateGrid("groupGrid");
        private readonly DataGridView memberGrid = CreateGrid("memberGrid");
        private readonly DataGridView partsGrid = CreateGrid("partsGrid");
        private readonly DataGridView previewTableGrid = CreateGrid("previewTableGrid");
        private readonly ComboBox cboBaseDrawing = new ComboBox();
        private readonly ModernButton btnInspectBase = CreateButton("Mở bản vẽ để xem", false, 152, 30);
        private readonly ModernButton btnSelectAll = CreateButton("Chọn tất cả", false, 108, 30);
        private readonly ModernButton btnUnselectAll = CreateButton("Bỏ chọn", false, 92, 30);
        private readonly ModernButton btnSkip = CreateButton("Bỏ qua", false, 104, 36);
        private readonly ModernButton btnConfirmMerge = CreateButton("Gom nhóm đã chọn (0)", true, 210, 36);
        private readonly Label lblGroupPaneCount = new Label();
        private readonly Label lblActionSummary = new Label();
        private readonly Label lblPartsHeader = new Label();
        private readonly Label lblFooterNote = new Label();
        private bool updatingSelection;

        internal List<SharedUnitMergeRequest> SelectedRequests { get; } = new List<SharedUnitMergeRequest>();

        internal SharedUnitDrawingMergeDialog(
            IList<SharedUnitMergeGroup> groups,
            Action<string, string> openForInspect = null)
        {
            inspectCallback = openForInspect;
            if (groups != null)
            {
                foreach (SharedUnitMergeGroup g in groups)
                {
                    if (g == null || g.Members.Count < 2)
                        continue;
                    string defBase = !string.IsNullOrWhiteSpace(g.DefaultBaseDrawingPath)
                        ? g.DefaultBaseDrawingPath
                        : (g.Members.FirstOrDefault(m => m != null && m.HasDrawingPath)?.DrawingPath ?? "");
                    states.Add(new GroupSelectionState
                    {
                        Group = g,
                        Selected = true,
                        SelectedBaseDrawingPath = defBase
                    });
                }
            }

            Name = "SharedUnitDrawingMergeDialog";
            Text = "TAI TOOL — GOM BẢN VẼ DÙNG CHUNG (共通図)";
            Size = new Size(1160, 720);
            MinimumSize = new Size(960, 600);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            ForeColor = TaiTheme.Text;
            BackColor = TaiTheme.Page;
            DoubleBuffered = true;
            KeyPreview = true;

            ConfigureGrids();

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(12, 10, 12, 10),
                BackColor = TaiTheme.Page
            };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));

            // 1. Dark Navy Top Banner
            var banner = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(30, 41, 59),
                Margin = new Padding(0, 0, 0, 10),
                Padding = new Padding(20, 7, 16, 7)
            };
            banner.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                using (var brush = new SolidBrush(Color.FromArgb(56, 189, 248)))
                    e.Graphics.FillRectangle(brush, 10, 11, 4, banner.Height - 22);
            };
            var lblTitle = new Label
            {
                Text = "PHÁT HIỆN ASSEMBLY DÙNG CHUNG BẢN VẼ (共通図)",
                Dock = DockStyle.Top,
                Height = 22,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                UseMnemonic = false
            };
            var lblSub = new Label
            {
                Text = "Kiểm tra đối chiếu từng nhóm có cùng chi tiết con 3D & số lượng trước khi gom bảng và cất bản vẽ thừa.",
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                ForeColor = Color.FromArgb(148, 163, 184),
                BackColor = Color.Transparent,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            banner.Controls.Add(lblSub);
            banner.Controls.Add(lblTitle);
            root.Controls.Add(banner, 0, 0);

            // 2. Main Split Workbench (Left 31% + Right 69%)
            var workbench = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = Padding.Empty,
                BackColor = TaiTheme.Page
            };
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31F));
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 69F));

            // Left Card
            var leftCard = CreateCardPanel(new Padding(1));
            leftCard.Margin = new Padding(0, 0, 10, 0);
            var leftPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            leftPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            leftPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            leftPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));

            var leftHeader = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(245, 247, 250),
                Padding = new Padding(12, 0, 12, 0),
                Margin = Padding.Empty
            };
            leftHeader.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, leftHeader.Height - 1, leftHeader.Width, leftHeader.Height - 1);
            };
            var lblLeftTitle = new Label
            {
                Text = "NHÓM ĐỀ XUẤT GOM",
                Dock = DockStyle.Left,
                Width = 175,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                UseMnemonic = false
            };
            lblGroupPaneCount.Dock = DockStyle.Fill;
            lblGroupPaneCount.TextAlign = ContentAlignment.MiddleRight;
            lblGroupPaneCount.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);
            lblGroupPaneCount.ForeColor = TaiTheme.Accent;
            lblGroupPaneCount.UseMnemonic = false;
            leftHeader.Controls.Add(lblGroupPaneCount);
            leftHeader.Controls.Add(lblLeftTitle);
            leftPane.Controls.Add(leftHeader, 0, 0);

            var groupGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            groupGridWrap.Controls.Add(groupGrid);
            leftPane.Controls.Add(groupGridWrap, 0, 1);

            var leftBtns = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(8, 6, 8, 6),
                BackColor = Color.FromArgb(250, 251, 253),
                Margin = Padding.Empty
            };
            leftBtns.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, 0, leftBtns.Width, 0);
            };
            btnSelectAll.Name = "btnSelectAll";
            btnUnselectAll.Name = "btnUnselectAll";
            leftBtns.Controls.Add(btnSelectAll);
            leftBtns.Controls.Add(btnUnselectAll);
            leftPane.Controls.Add(leftBtns, 0, 2);

            leftCard.Controls.Add(leftPane);
            workbench.Controls.Add(leftCard, 0, 0);

            // Right Card (Side-by-side detail verification)
            var rightCard = CreateCardPanel(new Padding(1));
            var rightPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            rightPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            rightPane.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            rightPane.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));

            // Base Drawing Strip
            var baseStrip = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(245, 247, 250),
                Padding = new Padding(12, 8, 12, 6),
                Margin = Padding.Empty
            };
            baseStrip.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, baseStrip.Height - 1, baseStrip.Width, baseStrip.Height - 1);
            };
            var baseTopRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 32,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            baseTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
            baseTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            baseTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));

            var lblBasePick = new Label
            {
                Text = "Bản vẽ gốc giữ lại:",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold),
                ForeColor = TaiTheme.Text,
                UseMnemonic = false
            };
            cboBaseDrawing.Name = "cboBaseDrawing";
            cboBaseDrawing.Dock = DockStyle.Fill;
            cboBaseDrawing.DropDownStyle = ComboBoxStyle.DropDownList;
            cboBaseDrawing.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            cboBaseDrawing.Margin = new Padding(4, 3, 8, 0);

            btnInspectBase.Name = "btnInspectBase";
            btnInspectBase.Dock = DockStyle.Fill;
            btnInspectBase.Margin = new Padding(4, 1, 0, 1);

            baseTopRow.Controls.Add(lblBasePick, 0, 0);
            baseTopRow.Controls.Add(cboBaseDrawing, 1, 0);
            baseTopRow.Controls.Add(btnInspectBase, 2, 0);

            lblActionSummary.Name = "lblActionSummary";
            lblActionSummary.Dock = DockStyle.Fill;
            lblActionSummary.TextAlign = ContentAlignment.MiddleLeft;
            lblActionSummary.Font = new Font("Segoe UI", 8.5F, FontStyle.Regular);
            lblActionSummary.ForeColor = TaiTheme.Accent;
            lblActionSummary.AutoEllipsis = true;
            lblActionSummary.UseMnemonic = false;

            baseStrip.Controls.Add(lblActionSummary);
            baseStrip.Controls.Add(baseTopRow);
            rightPane.Controls.Add(baseStrip, 0, 0);

            // Top Right: Members Side-by-Side Grid
            var memberPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(8, 6, 8, 4),
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            memberPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            memberPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var lblMemberHeader = new Label
            {
                Text = "SO SÁNH CÁC ASSEMBLY TRONG NHÓM  (nhấp đúp để mở kiểm tra trên SOLIDWORKS)",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                UseMnemonic = false
            };
            memberPanel.Controls.Add(lblMemberHeader, 0, 0);
            memberPanel.Controls.Add(memberGrid, 0, 1);
            rightPane.Controls.Add(memberPanel, 0, 1);

            // Bottom Split (50% Parts / 50% Preview Table)
            var bottomSplit = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(8, 2, 8, 8),
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            bottomSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            bottomSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

            var partsPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0, 0, 6, 0),
                BackColor = TaiTheme.Surface
            };
            partsPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            partsPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            lblPartsHeader.Text = "CHI TIẾT CON 3D TRÙNG KHỚP (0)";
            lblPartsHeader.Dock = DockStyle.Fill;
            lblPartsHeader.TextAlign = ContentAlignment.MiddleLeft;
            lblPartsHeader.Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold);
            lblPartsHeader.ForeColor = Color.FromArgb(30, 41, 59);
            lblPartsHeader.UseMnemonic = false;
            partsPanel.Controls.Add(lblPartsHeader, 0, 0);
            partsPanel.Controls.Add(partsGrid, 0, 1);

            var previewPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(6, 0, 0, 0),
                BackColor = TaiTheme.Surface
            };
            previewPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            previewPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var lblPreviewHeader = new Label
            {
                Text = "XEM TRƯỚC BẢNG 合番 / 重量 / 数量 TRÊN BẢN VẼ GỐC",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                UseMnemonic = false
            };
            previewPanel.Controls.Add(lblPreviewHeader, 0, 0);
            previewPanel.Controls.Add(previewTableGrid, 0, 1);

            bottomSplit.Controls.Add(partsPanel, 0, 0);
            bottomSplit.Controls.Add(previewPanel, 1, 0);
            rightPane.Controls.Add(bottomSplit, 0, 2);

            rightCard.Controls.Add(rightPane);
            workbench.Controls.Add(rightCard, 1, 0);
            root.Controls.Add(workbench, 0, 1);

            // 3. Bottom Action Footer
            var footer = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Page,
                Padding = new Padding(2, 10, 0, 0),
                Margin = Padding.Empty
            };
            lblFooterNote.Text = "Bản vẽ gốc có Undo (Ctrl+Z); file thừa chỉ đổi đuôi .bak & cất vào _Backup_DaGom sau khi lưu xong bản vẽ gốc.";
            lblFooterNote.Dock = DockStyle.Fill;
            lblFooterNote.TextAlign = ContentAlignment.MiddleLeft;
            lblFooterNote.Font = new Font("Segoe UI", 8.5F, FontStyle.Regular);
            lblFooterNote.ForeColor = TaiTheme.TextMuted;
            lblFooterNote.AutoEllipsis = true;
            lblFooterNote.UseMnemonic = false;

            var btnFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.RightToLeft,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            btnSkip.Name = "btnSkip";
            btnConfirmMerge.Name = "btnConfirmMerge";
            btnConfirmMerge.Margin = new Padding(8, 0, 0, 0);
            btnSkip.Margin = new Padding(8, 0, 0, 0);
            btnFlow.Controls.Add(btnConfirmMerge);
            btnFlow.Controls.Add(btnSkip);

            footer.Controls.Add(lblFooterNote);
            footer.Controls.Add(btnFlow);
            root.Controls.Add(footer, 0, 2);

            Controls.Add(root);

            WireEvents();
            PopulateGroups();
        }

        private void ConfigureGrids()
        {
            // groupGrid
            var chkCol = new DataGridViewCheckBoxColumn
            {
                Name = "Selected",
                HeaderText = "Chọn",
                Width = 48,
                ReadOnly = false
            };
            groupGrid.ReadOnly = false;
            groupGrid.Columns.Add(chkCol);
            groupGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Group", HeaderText = "Nhóm", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            groupGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Kind", HeaderText = "Trạng thái", ReadOnly = true, Width = 104 });
            groupGrid.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);

            // memberGrid
            memberGrid.Columns.Add("Bom", "BOM");
            memberGrid.Columns.Add("Name", "Tên Assembly");
            memberGrid.Columns.Add("Goban", "合番");
            memberGrid.Columns.Add("Weight", "Khối lượng");
            memberGrid.Columns.Add("BomQty", "SL BOM (sẽ ghi)");
            memberGrid.Columns.Add("PropQty", "SL Property");
            memberGrid.Columns.Add("Drawing", "Bản vẽ hiện tại");
            memberGrid.Columns.Add("Action", "Thao tác");
            memberGrid.Columns[0].Width = 48;
            memberGrid.Columns[0].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            memberGrid.Columns[1].Width = 135;
            memberGrid.Columns[1].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            memberGrid.Columns[2].Width = 54;
            memberGrid.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            memberGrid.Columns[3].Width = 76;
            memberGrid.Columns[3].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            memberGrid.Columns[4].Width = 98;
            memberGrid.Columns[4].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            memberGrid.Columns[4].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            memberGrid.Columns[5].Width = 76;
            memberGrid.Columns[5].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            memberGrid.Columns[6].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            memberGrid.Columns[7].Width = 148;
            memberGrid.Columns[7].DefaultCellStyle.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);

            // partsGrid
            partsGrid.Columns.Add("FileName", "Tên file (.SLDPRT)");
            partsGrid.Columns.Add("Config", "Cấu hình");
            partsGrid.Columns.Add("Count", "SL");
            partsGrid.Columns[0].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            partsGrid.Columns[1].Width = 105;
            partsGrid.Columns[2].Width = 44;
            partsGrid.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            partsGrid.Columns[2].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);

            // previewTableGrid
            previewTableGrid.Columns.Add("Goban", "合番");
            previewTableGrid.Columns.Add("Weight", "重量");
            previewTableGrid.Columns.Add("Qty", "数量 (BOM)");
            previewTableGrid.Columns.Add("RowState", "Trạng thái dòng");
            previewTableGrid.Columns[0].Width = 62;
            previewTableGrid.Columns[0].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            previewTableGrid.Columns[1].Width = 68;
            previewTableGrid.Columns[2].Width = 82;
            previewTableGrid.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            previewTableGrid.Columns[2].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            previewTableGrid.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        }

        private void WireEvents()
        {
            groupGrid.CurrentCellChanged += (s, e) =>
            {
                if (!updatingSelection) DisplaySelectedGroup();
            };
            groupGrid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (groupGrid.IsCurrentCellDirty && groupGrid.CurrentCell?.ColumnIndex == 0)
                    groupGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            groupGrid.CellValueChanged += (s, e) =>
            {
                if (updatingSelection || e.RowIndex < 0 || e.ColumnIndex != 0) return;
                var state = groupGrid.Rows[e.RowIndex].Tag as GroupSelectionState;
                if (state != null)
                {
                    state.Selected = Convert.ToBoolean(groupGrid.Rows[e.RowIndex].Cells[0].Value ?? false);
                    UpdateSelectedCount();
                }
            };

            cboBaseDrawing.SelectedIndexChanged += (s, e) =>
            {
                if (updatingSelection) return;
                GroupSelectionState state = SelectedGroupState;
                var choice = cboBaseDrawing.SelectedItem as BaseDrawingChoice;
                if (state != null && choice != null)
                {
                    state.SelectedBaseDrawingPath = choice.DrawingPath;
                    RefreshMembersAndPreview(state);
                }
            };

            btnSelectAll.Click += (s, e) => SetAllGroupsChecked(true);
            btnUnselectAll.Click += (s, e) => SetAllGroupsChecked(false);
            btnInspectBase.Click += (s, e) =>
            {
                GroupSelectionState st = SelectedGroupState;
                if (st == null || inspectCallback == null) return;
                SharedUnitMergeMember baseM = st.Group.Members.FirstOrDefault(m =>
                    PathsEqualSafe(m.DrawingPath, st.SelectedBaseDrawingPath));
                InvokeInspect(st.SelectedBaseDrawingPath, baseM?.AssemblyPath);
            };
            memberGrid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex < 0 || inspectCallback == null) return;
                var m = memberGrid.Rows[e.RowIndex].Tag as SharedUnitMergeMember;
                if (m != null) InvokeInspect(m.DrawingPath, m.AssemblyPath);
            };

            btnSkip.Click += (s, e) =>
            {
                SelectedRequests.Clear();
                DialogResult = DialogResult.Cancel;
                Close();
            };
            btnConfirmMerge.Click += (s, e) =>
            {
                SelectedRequests.Clear();
                foreach (GroupSelectionState st in states)
                {
                    if (st.Selected && !string.IsNullOrWhiteSpace(st.SelectedBaseDrawingPath))
                    {
                        SelectedRequests.Add(new SharedUnitMergeRequest
                        {
                            Group = st.Group,
                            SelectedBaseDrawingPath = st.SelectedBaseDrawingPath
                        });
                    }
                }
                DialogResult = DialogResult.OK;
                Close();
            };
        }

        private void InvokeInspect(string drawingPath, string assemblyPath)
        {
            if (inspectCallback == null) return;
            try { inspectCallback(drawingPath, assemblyPath); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Không mở được trong SOLIDWORKS:\n" + ex.Message,
                    "KIỂM TRA BẢN VẼ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private GroupSelectionState SelectedGroupState => groupGrid.CurrentRow?.Tag as GroupSelectionState;

        private void PopulateGroups()
        {
            updatingSelection = true;
            try
            {
                groupGrid.Rows.Clear();
                foreach (GroupSelectionState st in states)
                {
                    string gobans = string.Join(", ", st.Group.Members.Select(m => string.IsNullOrWhiteSpace(m.Goban) ? m.ComponentName : m.Goban));
                    string boms = string.Join(", ", st.Group.Members.Select(m => m.BomItemNumber).Where(b => !string.IsNullOrWhiteSpace(b)));
                    string label = string.IsNullOrWhiteSpace(boms) ? gobans : (gobans + "  ·  BOM " + boms);
                    int drwCount = st.Group.Members.Where(m => m.HasDrawingPath).Select(m => m.DrawingPath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                    string kindText = st.Group.Kind == SharedUnitMergeGroupKind.SeparateDrawings
                        ? ("Tách " + drwCount.ToString(CultureInfo.InvariantCulture) + " bản vẽ")
                        : "Thiếu dòng bảng";

                    int idx = groupGrid.Rows.Add(st.Selected, label, kindText);
                    groupGrid.Rows[idx].Tag = st;
                    groupGrid.Rows[idx].Height = 36;
                    groupGrid.Rows[idx].Cells[2].Style.ForeColor = st.Group.Kind == SharedUnitMergeGroupKind.SeparateDrawings
                        ? TaiTheme.Warning : TaiTheme.Accent;
                }

                lblGroupPaneCount.Text = states.Count.ToString(CultureInfo.InvariantCulture) + " nhóm";
                if (groupGrid.Rows.Count > 0)
                    groupGrid.CurrentCell = groupGrid.Rows[0].Cells[1];
            }
            finally { updatingSelection = false; }

            UpdateSelectedCount();
            DisplaySelectedGroup();
        }

        private void SetAllGroupsChecked(bool value)
        {
            updatingSelection = true;
            try
            {
                foreach (DataGridViewRow row in groupGrid.Rows)
                {
                    var st = row.Tag as GroupSelectionState;
                    if (st != null)
                    {
                        st.Selected = value;
                        row.Cells[0].Value = value;
                    }
                }
            }
            finally { updatingSelection = false; }
            UpdateSelectedCount();
        }

        private void UpdateSelectedCount()
        {
            int count = states.Count(s => s.Selected);
            btnConfirmMerge.Text = "Gom nhóm đã chọn (" + count.ToString(CultureInfo.InvariantCulture) + ")";
            btnConfirmMerge.Enabled = count > 0;
        }

        private void DisplaySelectedGroup()
        {
            GroupSelectionState st = SelectedGroupState;
            updatingSelection = true;
            try
            {
                cboBaseDrawing.Items.Clear();
                partsGrid.Rows.Clear();
                memberGrid.Rows.Clear();
                previewTableGrid.Rows.Clear();

                if (st == null)
                {
                    lblPartsHeader.Text = "CHI TIẾT CON 3D TRÙNG KHỚP (0)";
                    lblActionSummary.Text = "";
                    btnInspectBase.Enabled = false;
                    return;
                }

                var seenDrw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int selectIdx = -1;
                foreach (SharedUnitMergeMember m in st.Group.Members)
                {
                    if (m == null || !m.HasDrawingPath || !seenDrw.Add(m.DrawingPath))
                        continue;

                    string disp = (string.IsNullOrWhiteSpace(m.BomItemNumber) ? "" : "BOM " + m.BomItemNumber + " · ")
                        + Path.GetFileName(m.DrawingPath)
                        + (string.IsNullOrWhiteSpace(m.Goban) ? "" : " (" + m.Goban + ")");
                    int itemIdx = cboBaseDrawing.Items.Add(new BaseDrawingChoice
                    {
                        DisplayText = disp,
                        DrawingPath = m.DrawingPath
                    });
                    if (PathsEqualSafe(m.DrawingPath, st.SelectedBaseDrawingPath))
                        selectIdx = itemIdx;
                }

                if (selectIdx < 0 && cboBaseDrawing.Items.Count > 0)
                {
                    selectIdx = 0;
                    st.SelectedBaseDrawingPath = ((BaseDrawingChoice)cboBaseDrawing.Items[0]).DrawingPath;
                }
                if (selectIdx >= 0)
                    cboBaseDrawing.SelectedIndex = selectIdx;

                btnInspectBase.Enabled = inspectCallback != null && cboBaseDrawing.Items.Count > 0;

                foreach (SharedUnitPartCount pc in st.Group.SharedParts)
                {
                    int rIdx = partsGrid.Rows.Add(pc.FileName, string.IsNullOrWhiteSpace(pc.Configuration) ? "—" : pc.Configuration, pc.Count);
                    partsGrid.Rows[rIdx].Height = 30;
                }
                lblPartsHeader.Text = "CHI TIẾT CON 3D TRÙNG KHỚP (" + st.Group.SharedParts.Count.ToString(CultureInfo.InvariantCulture) + " loại)";
            }
            finally { updatingSelection = false; }

            if (st != null)
                RefreshMembersAndPreview(st);
        }

        private void RefreshMembersAndPreview(GroupSelectionState st)
        {
            memberGrid.Rows.Clear();
            previewTableGrid.Rows.Clear();

            SharedUnitMergeMember baseMember = st.Group.Members.FirstOrDefault(m =>
                m != null && PathsEqualSafe(m.DrawingPath, st.SelectedBaseDrawingPath));
            string baseDrwFile = Path.GetFileName(st.SelectedBaseDrawingPath ?? "");
            string previewWeight = !string.IsNullOrWhiteSpace(baseMember?.Weight)
                ? baseMember.Weight
                : (st.Group.Members.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Weight))?.Weight ?? "—");

            int redundantDrwCount = 0;
            foreach (SharedUnitMergeMember m in st.Group.Members)
            {
                bool isBase = baseMember != null
                    ? ReferenceEquals(m, baseMember)
                    : PathsEqualSafe(m.DrawingPath, st.SelectedBaseDrawingPath);
                bool hasSeparateRedundant = !isBase && m.HasDrawingPath && !PathsEqualSafe(m.DrawingPath, st.SelectedBaseDrawingPath);
                if (hasSeparateRedundant)
                    redundantDrwCount++;

                string drwText = m.HasDrawingPath ? Path.GetFileName(m.DrawingPath) : "(Chưa có bản vẽ)";
                string actionText = isBase
                    ? "Bản vẽ gốc (giữ)"
                    : (hasSeparateRedundant ? "Gộp → _Backup_DaGom\\*.bak" : "Ghi vào bảng chung");

                int idx = memberGrid.Rows.Add(
                    m.BomItemNumber,
                    m.ComponentName,
                    m.Goban,
                    string.IsNullOrWhiteSpace(m.Weight) ? "—" : m.Weight,
                    string.IsNullOrWhiteSpace(m.EffectiveQuantity) ? "—" : m.EffectiveQuantity,
                    string.IsNullOrWhiteSpace(m.PropertyQuantity) ? "—" : m.PropertyQuantity,
                    drwText,
                    actionText);
                memberGrid.Rows[idx].Tag = m;
                memberGrid.Rows[idx].Height = 32;

                if (isBase)
                {
                    memberGrid.Rows[idx].DefaultCellStyle.BackColor = TaiTheme.SuccessSoft;
                    memberGrid.Rows[idx].Cells[7].Style.ForeColor = TaiTheme.Success;
                }
                else
                {
                    memberGrid.Rows[idx].Cells[7].Style.ForeColor = hasSeparateRedundant ? TaiTheme.Warning : TaiTheme.Accent;
                }

                if (m.HasQuantityMismatch)
                {
                    memberGrid.Rows[idx].Cells[5].Style.ForeColor = TaiTheme.Warning;
                    memberGrid.Rows[idx].Cells[5].Style.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
                    memberGrid.Rows[idx].Cells[5].ToolTipText = "Khác với SL BOM (" + m.BomQuantity + "); sẽ ghi SL BOM.";
                }

                string rowState = isBase ? "Giữ dòng gốc ($PRPSHEET)" : "Thêm / đồng bộ dòng";
                int pIdx = previewTableGrid.Rows.Add(
                    m.Goban,
                    previewWeight,
                    string.IsNullOrWhiteSpace(m.EffectiveQuantity) ? "—" : m.EffectiveQuantity,
                    rowState);
                previewTableGrid.Rows[pIdx].Height = 30;
                if (isBase)
                    previewTableGrid.Rows[pIdx].DefaultCellStyle.BackColor = TaiTheme.SuccessSoft;
            }

            if (redundantDrwCount > 0)
            {
                lblActionSummary.Text = "→ Cập nhật bảng 合番 / 重量 / 数量 trên " + baseDrwFile +
                    " (lấy SL theo BOM) và chuyển " + redundantDrwCount.ToString(CultureInfo.InvariantCulture) +
                    " file bản vẽ thừa vào _Backup_DaGom\\*.SLDDRW.bak";
                lblActionSummary.ForeColor = TaiTheme.Accent;
            }
            else
            {
                lblActionSummary.Text = "→ Đồng bộ đủ dòng bảng 合番 / 重量 / 数量 trên " + baseDrwFile + " (lấy SL theo BOM).";
                lblActionSummary.ForeColor = TaiTheme.Accent;
            }
        }

        private static bool PathsEqualSafe(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
                return false;
            try
            {
                return string.Equals(Path.GetFullPath(a.Trim()), Path.GetFullPath(b.Trim()), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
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
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, card.Width - 1, card.Height - 1), 8, TaiTheme.Surface, TaiTheme.Border);
            };
            card.Resize += (s, e) => card.Invalidate();
            return card;
        }

        private static DataGridView CreateGrid(string name)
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
                ColumnHeadersHeight = 32,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                RowTemplate = { Height = 32 },
                Margin = Padding.Empty,
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(245, 247, 250),
                    ForeColor = Color.FromArgb(30, 41, 59),
                    Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold),
                    SelectionBackColor = Color.FromArgb(245, 247, 250),
                    Padding = new Padding(6, 0, 6, 0)
                },
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    ForeColor = TaiTheme.Text,
                    BackColor = TaiTheme.Surface,
                    SelectionBackColor = TaiTheme.AccentSoft,
                    SelectionForeColor = TaiTheme.Text,
                    Padding = new Padding(6, 2, 6, 2),
                    Font = new Font("Segoe UI", 9F, FontStyle.Regular)
                }
            };
            UIHelper.EnableDoubleBuffer(grid);
            return grid;
        }

        private static ModernButton CreateButton(string text, bool primary, int width, int height)
        {
            return new ModernButton
            {
                Text = text,
                Width = width,
                Height = height,
                Kind = primary ? ModernButtonKind.Primary : ModernButtonKind.Standard,
                BorderRadius = 6,
                NormalColor = primary ? TaiTheme.Accent : TaiTheme.Surface,
                HoverColor = primary ? TaiTheme.AccentHover : TaiTheme.AccentSoft,
                PressColor = primary ? TaiTheme.AccentPressed : TaiTheme.SurfacePressed,
                BorderColor = primary ? TaiTheme.Accent : TaiTheme.BorderStrong,
                ForeColor = primary ? Color.White : TaiTheme.Text,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold)
            };
        }
    }
}
