using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ADDIN.Commands;

namespace ADDIN.UI
{
    internal sealed class DrawingAibanTableEditorDialog : Form
    {
        private sealed class BomCandidateState
        {
            public SharedUnitMergeMember Member;
            public bool Checked;
            public bool LockedBase;
            public bool Same3D;
            public bool AlreadyOnTable;
            public bool AutoSuggestedFromProperty;
            public int SortPriority;
        }

        private sealed class EditableTableRow
        {
            public string Goban = "";
            public string WeightText = "";
            public string QuantityText = "";
            public bool IsBaseRow;
            public bool AutoSuggestedFromProperty;
            public string SourceLabel = "";
            public SharedUnitMergeMember SourceMember;
        }

        private readonly string targetDrawingPath;
        private readonly string baseComponentName;
        private readonly string baseGoban;
        private readonly string baseComponentSignature;
        private string sourceWeightTemplate;
        private readonly Action<string, string> inspectCallback;
        private readonly List<BomCandidateState> bomCandidates = new List<BomCandidateState>();
        private readonly List<EditableTableRow> editableRows = new List<EditableTableRow>();
        private int autoFilledFromPropertyCount;

        private readonly TextBox txtFilter = new TextBox();
        private readonly DataGridView bomGrid = CreateGrid("bomGrid");
        private readonly DataGridView tableRowsGrid = CreateGrid("tableRowsGrid");
        private readonly CheckBox chkBackupRedundant = new CheckBox();
        private readonly ModernButton btnMoveUp = CreateButton("▲ Lên", false, 70, 28);
        private readonly ModernButton btnMoveDown = CreateButton("▼ Xuống", false, 86, 28);
        private readonly ModernButton btnAddManual = CreateButton("+ Thêm dòng tay", false, 142, 28);
        private readonly ModernButton btnRemoveRow = CreateButton("✕ Xóa dòng", false, 102, 28);
        private readonly ModernButton btnCancel = CreateButton("Hủy", false, 96, 36);
        private readonly ModernButton btnSave = CreateButton("Ghi & Lưu bản vẽ", true, 168, 36);
        private readonly Label lblBannerSub = new Label();
        private readonly Label lblTableCount = new Label();
        private readonly Label lblFooterNote = new Label();
        private bool syncing;

        internal DirectAibanTableEditRequest ResultRequest { get; private set; }

        internal DrawingAibanTableEditorDialog(
            string targetDrawingPath,
            string baseComponentName,
            string baseGoban,
            string baseComponentSignature,
            DrawingAibanTableSnapshot currentTable,
            IList<SharedUnitMergeMember> bomUnitCatalog,
            Action<string, string> openForInspect = null)
        {
            this.targetDrawingPath = targetDrawingPath ?? "";
            this.baseComponentName = baseComponentName ?? "";
            this.baseGoban = !string.IsNullOrWhiteSpace(baseGoban)
                ? baseGoban.Trim()
                : (currentTable?.BaseAssemblyGoban ?? "").Trim();
            this.baseComponentSignature = baseComponentSignature ?? "";
            this.inspectCallback = openForInspect;
            this.sourceWeightTemplate = currentTable?.SourceWeightText ?? "";

            Name = "DrawingAibanTableEditorDialog";
            Text = "TAI TOOL — CHỈNH SỬA BẢNG 合番 / 重量 / 数量 TỪ BOM";
            Size = new Size(1180, 660);
            MinimumSize = new Size(980, 560);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            ForeColor = TaiTheme.Text;
            BackColor = TaiTheme.Page;
            DoubleBuffered = true;
            KeyPreview = true;

            InitializeData(currentTable, bomUnitCatalog);
            BuildLayout();
            ConfigureGrids();
            WireEvents();

            PopulateBomGrid();
            PopulateTableRowsGrid();
            UpdateBackupOptionVisibility();
            UpdateToolbarButtons();
        }

        private void InitializeData(
            DrawingAibanTableSnapshot currentTable,
            IList<SharedUnitMergeMember> bomUnitCatalog)
        {
            var currentGobans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (currentTable != null)
            {
                foreach (DrawingAibanTableRowInput r in currentTable.Rows)
                {
                    if (r != null && !string.IsNullOrWhiteSpace(r.Goban))
                        currentGobans.Add(r.Goban.Trim());
                }
            }

            var catalog = bomUnitCatalog != null
                ? bomUnitCatalog.Where(m => m != null).ToList()
                : new List<SharedUnitMergeMember>();

            SharedUnitMergeMember baseMember = catalog.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.DrawingPath) && PathsEqualSafe(m.DrawingPath, targetDrawingPath));
            if (baseMember == null && !string.IsNullOrWhiteSpace(baseGoban))
            {
                baseMember = catalog.FirstOrDefault(m =>
                    string.Equals((m.Goban ?? "").Trim(), baseGoban, StringComparison.OrdinalIgnoreCase));
            }
            if (baseMember == null && !string.IsNullOrWhiteSpace(baseComponentName))
            {
                baseMember = catalog.FirstOrDefault(m =>
                    string.Equals((m.ComponentName ?? "").Trim(), baseComponentName, StringComparison.OrdinalIgnoreCase));
            }

            string resolvedSig = !string.IsNullOrWhiteSpace(baseComponentSignature)
                ? baseComponentSignature
                : (baseMember?.ComponentSignature ?? "");

            // Build sorted BOM candidate list
            var tempCandidates = new List<BomCandidateState>();
            foreach (SharedUnitMergeMember m in catalog)
            {
                bool isBase = ReferenceEquals(m, baseMember);
                bool same3d = !isBase &&
                    !string.IsNullOrWhiteSpace(resolvedSig) &&
                    !string.IsNullOrWhiteSpace(m.ComponentSignature) &&
                    string.Equals(m.ComponentSignature, resolvedSig, StringComparison.OrdinalIgnoreCase);
                string gTrim = (m.Goban ?? "").Trim();
                bool onTable = !string.IsNullOrWhiteSpace(gTrim) && currentGobans.Contains(gTrim);

                int priority = isBase ? 0 : (same3d || onTable ? 1 : 2);
                tempCandidates.Add(new BomCandidateState
                {
                    Member = m,
                    Checked = isBase || onTable,
                    LockedBase = isBase,
                    Same3D = same3d,
                    AlreadyOnTable = onTable,
                    SortPriority = priority
                });
            }

            bomCandidates.AddRange(tempCandidates
                .OrderBy(c => c.SortPriority)
                .ThenBy(c =>
                {
                    int n;
                    return int.TryParse((c.Member.BomItemNumber ?? "").Trim(), out n) ? n : int.MaxValue;
                })
                .ThenBy(c => c.Member.BomRowIndex)
                .ThenBy(c => c.Member.ComponentName, StringComparer.OrdinalIgnoreCase));

            // Seed editable table rows from currentTable, or single base row if snapshot absent
            if (currentTable != null && currentTable.Rows.Count > 0)
            {
                for (int i = 0; i < currentTable.Rows.Count; i++)
                {
                    DrawingAibanTableRowInput cur = currentTable.Rows[i];
                    if (cur == null) continue;
                    string g = (cur.Goban ?? "").Trim();
                    BomCandidateState matched = bomCandidates.FirstOrDefault(c =>
                        !string.IsNullOrWhiteSpace(c.Member.Goban) &&
                        string.Equals(c.Member.Goban.Trim(), g, StringComparison.OrdinalIgnoreCase));

                    bool isBaseRow = cur.IsBaseRow ||
                        (!string.IsNullOrWhiteSpace(baseGoban) && string.Equals(g, baseGoban, StringComparison.OrdinalIgnoreCase)) ||
                        (matched != null && matched.LockedBase);

                    string srcLabel = isBaseRow
                        ? "Giữ dòng gốc ($PRPSHEET)"
                        : (matched != null
                            ? (matched.Same3D ? "Đã có · Cùng 3D" : "Đã có · Từ BOM")
                            : "Hiện có trên bảng");

                    editableRows.Add(new EditableTableRow
                    {
                        Goban = g,
                        WeightText = cur.WeightText ?? "",
                        QuantityText = !string.IsNullOrWhiteSpace(cur.QuantityText)
                            ? cur.QuantityText.Trim()
                            : (matched?.Member.EffectiveQuantity ?? "1"),
                        IsBaseRow = isBaseRow,
                        SourceLabel = srcLabel,
                        SourceMember = matched?.Member
                    });
                }
            }
            else
            {
                string g0 = !string.IsNullOrWhiteSpace(baseGoban) ? baseGoban : (baseMember?.Goban ?? "");
                string w0 = !string.IsNullOrWhiteSpace(sourceWeightTemplate) ? sourceWeightTemplate : (baseMember?.Weight ?? "");
                string q0 = !string.IsNullOrWhiteSpace(baseMember?.EffectiveQuantity) ? baseMember.EffectiveQuantity : "1";
                editableRows.Add(new EditableTableRow
                {
                    Goban = g0,
                    WeightText = w0,
                    QuantityText = q0,
                    IsBaseRow = true,
                    SourceLabel = "Giữ dòng gốc ($PRPSHEET)",
                    SourceMember = baseMember
                });
            }

            // Guarantee exact 1 base row at index 0
            int baseIdx = editableRows.FindIndex(r => r.IsBaseRow);
            if (baseIdx > 0)
            {
                EditableTableRow br = editableRows[baseIdx];
                editableRows.RemoveAt(baseIdx);
                editableRows.Insert(0, br);
            }
            else if (baseIdx < 0 && editableRows.Count > 0)
            {
                editableRows[0].IsBaseRow = true;
                editableRows[0].SourceLabel = "Giữ dòng gốc ($PRPSHEET)";
            }

            if (editableRows.Count > 0 && string.IsNullOrWhiteSpace(editableRows[0].Goban))
            {
                string fallbackG0 = !string.IsNullOrWhiteSpace(baseGoban) ? baseGoban : (baseMember?.Goban ?? "");
                if (!string.IsNullOrWhiteSpace(fallbackG0))
                    editableRows[0].Goban = fallbackG0;
            }

            if (string.IsNullOrWhiteSpace(sourceWeightTemplate) && editableRows.Count > 0)
                sourceWeightTemplate = editableRows[0].WeightText ?? "";

            // Track existing Gobans on table (case-insensitive)
            var existingRowGobans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (EditableTableRow r in editableRows)
            {
                if (r != null && !string.IsNullOrWhiteSpace(r.Goban))
                    existingRowGobans.Add(r.Goban.Trim());
            }

            // Auto-fill Pass A: Same-3D BOM siblings from Assembly Custom Property 合番
            foreach (BomCandidateState cand in bomCandidates)
            {
                if (cand.LockedBase || !cand.Same3D || cand.AlreadyOnTable)
                    continue;

                string g = (cand.Member.Goban ?? "").Trim();
                if (string.IsNullOrWhiteSpace(g) || existingRowGobans.Contains(g))
                    continue;
                if (editableRows.Any(r => ReferenceEquals(r.SourceMember, cand.Member)))
                    continue;

                cand.Checked = true;
                cand.AutoSuggestedFromProperty = true;
                existingRowGobans.Add(g);
                editableRows.Add(new EditableTableRow
                {
                    Goban = g,
                    WeightText = SharedUnitDrawingMerger.FormatWeightMatchingTemplate(cand.Member.Weight, sourceWeightTemplate),
                    QuantityText = !string.IsNullOrWhiteSpace(cand.Member.EffectiveQuantity)
                        ? cand.Member.EffectiveQuantity : "1",
                    IsBaseRow = false,
                    AutoSuggestedFromProperty = true,
                    SourceLabel = "Tự điền từ Property · Cùng 3D",
                    SourceMember = cand.Member
                });
                autoFilledFromPropertyCount++;
            }

            // Auto-fill Pass B: Intersected Custom Property 合番 from base assembly's 3D child Parts
            if (currentTable?.PropertySuggestedRows != null)
            {
                string effectiveBaseGoban = editableRows.Count > 0
                    ? (editableRows[0].Goban ?? "").Trim()
                    : baseGoban;

                foreach (PropertyGobanHint hint in currentTable.PropertySuggestedRows)
                {
                    string g = (hint?.Goban ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(g))
                        continue;
                    if (!string.IsNullOrWhiteSpace(effectiveBaseGoban) &&
                        string.Equals(g, effectiveBaseGoban, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (existingRowGobans.Contains(g))
                        continue;

                    BomCandidateState matchedCand = bomCandidates.FirstOrDefault(c =>
                        !string.IsNullOrWhiteSpace(c.Member.Goban) &&
                        string.Equals(c.Member.Goban.Trim(), g, StringComparison.OrdinalIgnoreCase));

                    // Fail closed if catalog provides a conflicting 3D ComponentSignature
                    if (matchedCand != null &&
                        (matchedCand.LockedBase ||
                         (!string.IsNullOrWhiteSpace(resolvedSig) &&
                          !string.IsNullOrWhiteSpace(matchedCand.Member.ComponentSignature) &&
                          !matchedCand.Same3D)))
                    {
                        continue;
                    }

                    if (matchedCand != null)
                    {
                        matchedCand.Checked = true;
                        matchedCand.AutoSuggestedFromProperty = true;
                        existingRowGobans.Add(g);
                        editableRows.Add(new EditableTableRow
                        {
                            Goban = matchedCand.Member.Goban.Trim(),
                            WeightText = SharedUnitDrawingMerger.FormatWeightMatchingTemplate(matchedCand.Member.Weight, sourceWeightTemplate),
                            QuantityText = !string.IsNullOrWhiteSpace(matchedCand.Member.EffectiveQuantity)
                                ? matchedCand.Member.EffectiveQuantity
                                : (!string.IsNullOrWhiteSpace(hint.QuantityText) ? hint.QuantityText.Trim() : "1"),
                            IsBaseRow = false,
                            AutoSuggestedFromProperty = true,
                            SourceLabel = "Tự điền từ Property (Part + BOM)",
                            SourceMember = matchedCand.Member
                        });
                    }
                    else
                    {
                        existingRowGobans.Add(g);
                        editableRows.Add(new EditableTableRow
                        {
                            Goban = g,
                            WeightText = sourceWeightTemplate,
                            QuantityText = !string.IsNullOrWhiteSpace(hint.QuantityText) ? hint.QuantityText.Trim() : "1",
                            IsBaseRow = false,
                            AutoSuggestedFromProperty = true,
                            SourceLabel = "Tự điền từ Property (Part con)",
                            SourceMember = null
                        });
                    }
                    autoFilledFromPropertyCount++;
                }
            }
        }

        private void BuildLayout()
        {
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
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

            // 1. Dark Navy Header Banner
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
                Text = "CHỈNH SỬA BẢNG 合番 / 重量 / 数量 TỪ BOM",
                Dock = DockStyle.Top,
                Height = 22,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                UseMnemonic = false
            };
            string drwFile = Path.GetFileName(targetDrawingPath);
            string baseInfo = string.IsNullOrWhiteSpace(baseGoban)
                ? baseComponentName
                : (baseComponentName + " (合番 gốc: " + baseGoban + ")");
            lblBannerSub.Text = "Bản vẽ: " + drwFile + "   ·   Assem-ファイル名: " + baseInfo;
            lblBannerSub.Dock = DockStyle.Fill;
            lblBannerSub.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            lblBannerSub.ForeColor = Color.FromArgb(148, 163, 184);
            lblBannerSub.BackColor = Color.Transparent;
            lblBannerSub.AutoEllipsis = true;
            lblBannerSub.UseMnemonic = false;

            banner.Controls.Add(lblBannerSub);
            banner.Controls.Add(lblTitle);
            root.Controls.Add(banner, 0, 0);

            // 2. Main Split Workbench (Left 55% BOM Picker | Right 45% Editable Drawing Table)
            var workbench = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = Padding.Empty,
                BackColor = TaiTheme.Page
            };
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55F));
            workbench.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45F));

            // Left Card: BOM Assembly List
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
            leftPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            leftPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            leftPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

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
                Text = "DANH SÁCH ASSEMBLY TRONG BOM  (tick để thêm vào bảng)",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                UseMnemonic = false
            };
            leftHeader.Controls.Add(lblLeftTitle);
            leftPane.Controls.Add(leftHeader, 0, 0);

            var filterBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(10, 6, 10, 4),
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var lblFilter = new Label
            {
                Text = "Tìm BOM / 合番 / Tên:",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                ForeColor = TaiTheme.TextMuted,
                UseMnemonic = false
            };
            txtFilter.Name = "txtFilter";
            txtFilter.Dock = DockStyle.Fill;
            txtFilter.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            filterBar.Controls.Add(lblFilter, 0, 0);
            filterBar.Controls.Add(txtFilter, 1, 0);
            leftPane.Controls.Add(filterBar, 0, 1);

            var bomGridWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 2, 8, 8), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            bomGridWrap.Controls.Add(bomGrid);
            leftPane.Controls.Add(bomGridWrap, 0, 2);

            leftCard.Controls.Add(leftPane);
            workbench.Controls.Add(leftCard, 0, 0);

            // Right Card: Editable Table Preview
            var rightCard = CreateCardPanel(new Padding(1));
            var rightPane = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            rightPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            rightPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            rightPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            rightPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

            var rightHeader = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(245, 247, 250),
                Padding = new Padding(12, 0, 12, 0),
                Margin = Padding.Empty
            };
            rightHeader.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, rightHeader.Height - 1, rightHeader.Width, rightHeader.Height - 1);
            };
            var lblRightTitle = new Label
            {
                Text = "BẢNG 合番 / 重量 / 数量 SẼ GHI VÀO BẢN VẼ",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                AutoEllipsis = true,
                UseMnemonic = false
            };
            lblTableCount.Dock = DockStyle.Right;
            lblTableCount.Width = 165;
            lblTableCount.TextAlign = ContentAlignment.MiddleRight;
            lblTableCount.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);
            lblTableCount.ForeColor = TaiTheme.Accent;
            lblTableCount.UseMnemonic = false;
            rightHeader.Controls.Add(lblRightTitle);
            rightHeader.Controls.Add(lblTableCount);
            rightPane.Controls.Add(rightHeader, 0, 0);

            var tableWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 4), BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            tableWrap.Controls.Add(tableRowsGrid);
            rightPane.Controls.Add(tableWrap, 0, 1);

            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Padding = new Padding(8, 6, 8, 4),
                BackColor = Color.FromArgb(250, 251, 253),
                Margin = Padding.Empty
            };
            toolbar.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Divider))
                    e.Graphics.DrawLine(pen, 0, 0, toolbar.Width, 0);
            };
            btnMoveUp.Name = "btnMoveUp";
            btnMoveDown.Name = "btnMoveDown";
            btnAddManual.Name = "btnAddManual";
            btnRemoveRow.Name = "btnRemoveRow";
            btnMoveUp.Margin = new Padding(0, 0, 6, 0);
            btnMoveDown.Margin = new Padding(0, 0, 6, 0);
            btnAddManual.Margin = new Padding(0, 0, 6, 0);
            toolbar.Controls.Add(btnMoveUp);
            toolbar.Controls.Add(btnMoveDown);
            toolbar.Controls.Add(btnAddManual);
            toolbar.Controls.Add(btnRemoveRow);
            rightPane.Controls.Add(toolbar, 0, 2);

            var backupStrip = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(10, 4, 10, 6),
                BackColor = Color.FromArgb(250, 251, 253),
                Margin = Padding.Empty
            };
            chkBackupRedundant.Name = "chkBackupRedundant";
            chkBackupRedundant.Dock = DockStyle.Fill;
            chkBackupRedundant.Checked = true;
            chkBackupRedundant.Font = new Font("Segoe UI", 8.5F, FontStyle.Regular);
            chkBackupRedundant.ForeColor = TaiTheme.Text;
            chkBackupRedundant.Text = "Cất file bản vẽ riêng của các mục đã thêm vào _Backup_DaGom\\*.SLDDRW.bak sau khi lưu";
            backupStrip.Controls.Add(chkBackupRedundant);
            rightPane.Controls.Add(backupStrip, 0, 3);

            rightCard.Controls.Add(rightPane);
            workbench.Controls.Add(rightCard, 1, 0);
            root.Controls.Add(workbench, 0, 1);

            // 3. Bottom Footer
            var footer = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Page,
                Padding = new Padding(2, 10, 0, 0),
                Margin = Padding.Empty
            };
            lblFooterNote.Text = "Giữ nguyên liên kết $PRPSHEET dòng gốc, copy định dạng & căn bảng tự động (có Undo Ctrl+Z).";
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
            btnCancel.Name = "btnCancel";
            btnSave.Name = "btnSave";
            btnSave.Margin = new Padding(8, 0, 0, 0);
            btnCancel.Margin = new Padding(8, 0, 0, 0);
            btnFlow.Controls.Add(btnSave);
            btnFlow.Controls.Add(btnCancel);

            footer.Controls.Add(lblFooterNote);
            footer.Controls.Add(btnFlow);
            root.Controls.Add(footer, 0, 2);

            Controls.Add(root);
        }

        private void ConfigureGrids()
        {
            // bomGrid
            bomGrid.ReadOnly = false;
            bomGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Selected", HeaderText = "Chọn", Width = 52, ReadOnly = false });
            bomGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Bom", HeaderText = "BOM", Width = 50, ReadOnly = true });
            bomGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Tên Assembly", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 140, ReadOnly = true });
            bomGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Goban", HeaderText = "合番", Width = 58, ReadOnly = true });
            bomGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Weight", HeaderText = "Khối lượng", Width = 86, ReadOnly = true });
            bomGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "BomQty", HeaderText = "SL BOM", Width = 66, ReadOnly = true });
            bomGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Hint", HeaderText = "Gợi ý", Width = 126, ReadOnly = true });

            bomGrid.Columns[1].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bomGrid.Columns[2].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            bomGrid.Columns[3].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bomGrid.Columns[3].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            bomGrid.Columns[4].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            bomGrid.Columns[5].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bomGrid.Columns[5].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            bomGrid.Columns[6].DefaultCellStyle.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);

            // tableRowsGrid (editable cells)
            tableRowsGrid.ReadOnly = false;
            tableRowsGrid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            tableRowsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Goban", HeaderText = "合番", Width = 68 });
            tableRowsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Weight", HeaderText = "重量", Width = 82 });
            tableRowsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Qty", HeaderText = "数量 (BOM)", Width = 94 });
            tableRowsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Source", HeaderText = "Nguồn / Ghi chú", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 150, ReadOnly = true });

            tableRowsGrid.Columns[0].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            tableRowsGrid.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            tableRowsGrid.Columns[2].DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            tableRowsGrid.Columns[3].DefaultCellStyle.ForeColor = TaiTheme.TextMuted;
        }

        private void WireEvents()
        {
            txtFilter.TextChanged += (s, e) => PopulateBomGrid();

            bomGrid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (bomGrid.IsCurrentCellDirty && bomGrid.CurrentCell?.ColumnIndex == 0)
                    bomGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            bomGrid.CellValueChanged += (s, e) =>
            {
                if (syncing || e.RowIndex < 0 || e.ColumnIndex != 0)
                    return;
                var cand = bomGrid.Rows[e.RowIndex].Tag as BomCandidateState;
                if (cand == null) return;
                bool desired = Convert.ToBoolean(bomGrid.Rows[e.RowIndex].Cells[0].Value ?? false);
                if (cand.LockedBase && !desired)
                {
                    syncing = true;
                    try { bomGrid.Rows[e.RowIndex].Cells[0].Value = true; }
                    finally { syncing = false; }
                    return;
                }
                cand.Checked = desired;
                ApplyBomCandidateToggle(cand, desired);
            };
            bomGrid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex == 0 || inspectCallback == null)
                    return;
                var cand = bomGrid.Rows[e.RowIndex].Tag as BomCandidateState;
                if (cand == null) return;
                try { inspectCallback(cand.Member.DrawingPath, cand.Member.AssemblyPath); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Không mở được trong SOLIDWORKS:\n" + ex.Message,
                        "KIỂM TRA CHI TIẾT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };

            tableRowsGrid.CurrentCellChanged += (s, e) => UpdateToolbarButtons();
            tableRowsGrid.CellValueChanged += (s, e) =>
            {
                if (syncing || e.RowIndex < 0) return;
                var entry = tableRowsGrid.Rows[e.RowIndex].Tag as EditableTableRow;
                if (entry == null) return;
                if (e.ColumnIndex == 0) entry.Goban = Convert.ToString(tableRowsGrid.Rows[e.RowIndex].Cells[0].Value ?? "").Trim();
                else if (e.ColumnIndex == 1) entry.WeightText = Convert.ToString(tableRowsGrid.Rows[e.RowIndex].Cells[1].Value ?? "").Trim();
                else if (e.ColumnIndex == 2) entry.QuantityText = Convert.ToString(tableRowsGrid.Rows[e.RowIndex].Cells[2].Value ?? "").Trim();
            };

            btnMoveUp.Click += (s, e) => MoveSelectedTableRow(-1);
            btnMoveDown.Click += (s, e) => MoveSelectedTableRow(1);
            btnAddManual.Click += (s, e) => AddManualRow();
            btnRemoveRow.Click += (s, e) => RemoveSelectedTableRow();

            btnCancel.Click += (s, e) =>
            {
                ResultRequest = null;
                DialogResult = DialogResult.Cancel;
                Close();
            };
            btnSave.Click += (s, e) => CommitAndClose();
        }

        private void PopulateBomGrid()
        {
            syncing = true;
            try
            {
                bomGrid.Rows.Clear();
                string filter = (txtFilter.Text ?? "").Trim();
                foreach (BomCandidateState cand in bomCandidates)
                {
                    if (!string.IsNullOrEmpty(filter))
                    {
                        bool match =
                            (cand.Member.BomItemNumber ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (cand.Member.Goban ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (cand.Member.ComponentName ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!match) continue;
                    }

                    string hint = cand.LockedBase ? "Bản vẽ gốc"
                        : (cand.Same3D && cand.AlreadyOnTable) ? "Đã có · Cùng 3D"
                        : (cand.AutoSuggestedFromProperty && cand.Checked) ? "Tự điền · Property"
                        : cand.Same3D ? "Cùng 3D"
                        : cand.AlreadyOnTable ? "Đã có trên bảng"
                        : "";

                    int idx = bomGrid.Rows.Add(
                        cand.Checked,
                        cand.Member.BomItemNumber,
                        cand.Member.ComponentName,
                        cand.Member.Goban,
                        string.IsNullOrWhiteSpace(cand.Member.Weight) ? "—" : cand.Member.Weight,
                        string.IsNullOrWhiteSpace(cand.Member.EffectiveQuantity) ? "—" : cand.Member.EffectiveQuantity,
                        hint);

                    DataGridViewRow row = bomGrid.Rows[idx];
                    row.Tag = cand;
                    row.Height = 30;
                    if (cand.LockedBase)
                    {
                        row.DefaultCellStyle.BackColor = TaiTheme.SuccessSoft;
                        row.Cells[0].ReadOnly = true;
                        row.Cells[6].Style.ForeColor = TaiTheme.Success;
                    }
                    else if (cand.AutoSuggestedFromProperty && cand.Checked)
                    {
                        row.DefaultCellStyle.BackColor = Color.FromArgb(239, 246, 255);
                        row.Cells[6].Style.ForeColor = TaiTheme.Accent;
                    }
                    else if (cand.Same3D)
                    {
                        row.Cells[6].Style.ForeColor = TaiTheme.Accent;
                    }
                    else if (cand.AlreadyOnTable)
                    {
                        row.Cells[6].Style.ForeColor = TaiTheme.Success;
                    }
                }
            }
            finally { syncing = false; }
        }

        private void ApplyBomCandidateToggle(BomCandidateState cand, bool isChecked)
        {
            string g = !string.IsNullOrWhiteSpace(cand.Member.Goban)
                ? cand.Member.Goban.Trim()
                : cand.Member.ComponentName.Trim();

            if (isChecked)
            {
                bool exists = editableRows.Any(r =>
                    ReferenceEquals(r.SourceMember, cand.Member) ||
                    (!string.IsNullOrWhiteSpace(g) && string.Equals(r.Goban, g, StringComparison.OrdinalIgnoreCase)));
                if (!exists)
                {
                    editableRows.Add(new EditableTableRow
                    {
                        Goban = g,
                        WeightText = SharedUnitDrawingMerger.FormatWeightMatchingTemplate(cand.Member.Weight, sourceWeightTemplate),
                        QuantityText = !string.IsNullOrWhiteSpace(cand.Member.EffectiveQuantity)
                            ? cand.Member.EffectiveQuantity : "1",
                        IsBaseRow = false,
                        SourceLabel = cand.Same3D ? "Từ BOM · Cùng 3D" : "Từ BOM",
                        SourceMember = cand.Member
                    });
                }
            }
            else
            {
                cand.AutoSuggestedFromProperty = false;
                editableRows.RemoveAll(r =>
                    !r.IsBaseRow &&
                    (ReferenceEquals(r.SourceMember, cand.Member) ||
                     (!string.IsNullOrWhiteSpace(g) && string.Equals(r.Goban, g, StringComparison.OrdinalIgnoreCase))));
            }

            PopulateBomGrid();
            PopulateTableRowsGrid();
            UpdateBackupOptionVisibility();
            UpdateToolbarButtons();
        }

        private void PopulateTableRowsGrid()
        {
            syncing = true;
            try
            {
                tableRowsGrid.Rows.Clear();
                foreach (EditableTableRow entry in editableRows)
                {
                    int idx = tableRowsGrid.Rows.Add(
                        entry.Goban,
                        entry.WeightText,
                        entry.QuantityText,
                        entry.SourceLabel);

                    DataGridViewRow row = tableRowsGrid.Rows[idx];
                    row.Tag = entry;
                    row.Height = 30;
                    if (entry.IsBaseRow)
                    {
                        row.DefaultCellStyle.BackColor = TaiTheme.SuccessSoft;
                        row.Cells[0].ReadOnly = true;
                        row.Cells[1].ReadOnly = true;
                        row.Cells[0].ToolTipText = "Giữ nguyên dòng gốc trên bản vẽ ($PRPSHEET).";
                        row.Cells[1].ToolTipText = "Giữ nguyên liên kết $PRPSHEET:\"重量\" trên dòng gốc.";
                    }
                    else if (entry.AutoSuggestedFromProperty)
                    {
                        row.DefaultCellStyle.BackColor = Color.FromArgb(239, 246, 255);
                        row.Cells[3].Style.ForeColor = TaiTheme.Accent;
                        if (entry.SourceMember != null)
                            row.Cells[0].ReadOnly = true;
                    }
                    else if (entry.SourceMember != null)
                    {
                        row.Cells[0].ReadOnly = true;
                    }
                }

                int activeAutoCount = editableRows.Count(r => r != null && r.AutoSuggestedFromProperty);
                lblTableCount.Text = activeAutoCount > 0
                    ? (editableRows.Count.ToString(CultureInfo.InvariantCulture) + " dòng (+" + activeAutoCount.ToString(CultureInfo.InvariantCulture) + " Property)")
                    : (editableRows.Count.ToString(CultureInfo.InvariantCulture) + " dòng");

                if (activeAutoCount > 0)
                {
                    lblFooterNote.Text =
                        "Đã tự điền " + activeAutoCount.ToString(CultureInfo.InvariantCulture) +
                        " dòng 合番 từ Property (màu xanh). Bỏ tick nếu không muốn ghi; bấm Ghi & Lưu bản vẽ để áp dụng.";
                    lblFooterNote.ForeColor = TaiTheme.Accent;
                }
                else
                {
                    lblFooterNote.Text = "Giữ nguyên liên kết $PRPSHEET dòng gốc, copy định dạng & căn bảng tự động (có Undo Ctrl+Z).";
                    lblFooterNote.ForeColor = TaiTheme.TextMuted;
                }
            }
            finally { syncing = false; }
        }

        private void MoveSelectedTableRow(int delta)
        {
            int idx = tableRowsGrid.CurrentRow?.Index ?? -1;
            if (idx <= 0) return; // Base row stays at index 0
            int target = idx + delta;
            if (target <= 0 || target >= editableRows.Count) return;

            EditableTableRow item = editableRows[idx];
            editableRows.RemoveAt(idx);
            editableRows.Insert(target, item);
            PopulateTableRowsGrid();
            if (target < tableRowsGrid.Rows.Count)
                tableRowsGrid.CurrentCell = tableRowsGrid.Rows[target].Cells[0];
            UpdateToolbarButtons();
        }

        private void AddManualRow()
        {
            tableRowsGrid.EndEdit();
            var entry = new EditableTableRow
            {
                Goban = "",
                WeightText = sourceWeightTemplate,
                QuantityText = "1",
                IsBaseRow = false,
                SourceLabel = "Nhập tay",
                SourceMember = null
            };
            editableRows.Add(entry);
            PopulateTableRowsGrid();
            int newIdx = tableRowsGrid.Rows.Count - 1;
            if (newIdx >= 0)
            {
                tableRowsGrid.CurrentCell = tableRowsGrid.Rows[newIdx].Cells[0];
                tableRowsGrid.BeginEdit(true);
            }
            UpdateToolbarButtons();
        }

        private void RemoveSelectedTableRow()
        {
            int idx = tableRowsGrid.CurrentRow?.Index ?? -1;
            if (idx < 0 || idx >= editableRows.Count) return;
            EditableTableRow entry = editableRows[idx];
            if (entry.IsBaseRow) return;

            editableRows.RemoveAt(idx);
            // Uncheck corresponding BOM candidate if linked
            foreach (BomCandidateState cand in bomCandidates)
            {
                if (!cand.LockedBase &&
                    (ReferenceEquals(entry.SourceMember, cand.Member) ||
                     (!string.IsNullOrWhiteSpace(entry.Goban) &&
                      string.Equals((cand.Member.Goban ?? "").Trim(), entry.Goban.Trim(), StringComparison.OrdinalIgnoreCase))))
                {
                    cand.Checked = false;
                    cand.AutoSuggestedFromProperty = false;
                }
            }
            PopulateBomGrid();
            PopulateTableRowsGrid();
            UpdateBackupOptionVisibility();
            UpdateToolbarButtons();
        }

        private void UpdateToolbarButtons()
        {
            int idx = tableRowsGrid.CurrentRow?.Index ?? -1;
            bool isNonBase = idx > 0 && idx < editableRows.Count && !editableRows[idx].IsBaseRow;
            btnMoveUp.Enabled = isNonBase && idx > 1;
            btnMoveDown.Enabled = isNonBase && idx < editableRows.Count - 1;
            btnRemoveRow.Enabled = isNonBase;
        }

        private void UpdateBackupOptionVisibility()
        {
            bool hasRedundantSeparateDrawings = editableRows.Any(r =>
                !r.IsBaseRow &&
                r.SourceMember != null &&
                r.SourceMember.HasDrawingPath &&
                !PathsEqualSafe(r.SourceMember.DrawingPath, targetDrawingPath));
            chkBackupRedundant.Visible = hasRedundantSeparateDrawings;
            chkBackupRedundant.Enabled = hasRedundantSeparateDrawings;
        }

        private void CommitAndClose()
        {
            tableRowsGrid.EndEdit();
            if (editableRows.Count == 0)
            {
                MessageBox.Show(this, "Bảng phải có ít nhất 1 dòng.", "CHỈNH SỬA BẢNG 合番",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var req = new DirectAibanTableEditRequest
            {
                TargetDrawingPath = targetDrawingPath,
                BaseComponentName = baseComponentName,
                BaseGoban = baseGoban,
                BackupRedundantDrawings = chkBackupRedundant.Visible && chkBackupRedundant.Checked
            };

            foreach (EditableTableRow entry in editableRows)
            {
                string g = (entry.Goban ?? "").Trim();
                string w = (entry.WeightText ?? "").Trim();
                string q = (entry.QuantityText ?? "").Trim();

                if (string.IsNullOrWhiteSpace(g))
                {
                    MessageBox.Show(this, "Có dòng chưa nhập 合番.", "CHỈNH SỬA BẢNG 合番",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!seen.Add(g))
                {
                    MessageBox.Show(this, "Bị trùng mã 合番 '" + g + "'.", "CHỈNH SỬA BẢNG 合番",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (string.IsNullOrWhiteSpace(q))
                {
                    MessageBox.Show(this, "Dòng '" + g + "' chưa có số lượng (数量).", "CHỈNH SỬA BẢNG 合番",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                req.Rows.Add(new DrawingAibanTableRowInput
                {
                    Goban = g,
                    WeightText = w,
                    QuantityText = q,
                    IsBaseRow = entry.IsBaseRow,
                    SourceMember = entry.SourceMember
                });
            }

            ResultRequest = req;
            DialogResult = DialogResult.OK;
            Close();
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
                RowTemplate = { Height = 30 },
                Margin = Padding.Empty,
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(245, 247, 250),
                    ForeColor = Color.FromArgb(30, 41, 59),
                    Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold),
                    SelectionBackColor = Color.FromArgb(245, 247, 250),
                    Padding = new Padding(3, 0, 3, 0)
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
