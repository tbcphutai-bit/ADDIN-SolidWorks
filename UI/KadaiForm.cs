using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using ADDIN.Commands;
using ADDIN.Commands.Kadai;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.UI
{
    internal sealed class KadaiForm : Form
    {
        private enum StatusTone { Neutral, Accent, Success, Warning, Danger }

        // SOLIDWORKS swCommands_e values from swcommands, without a new interop dependency.
        private const int NewDocumentCommand = 1;
        private const int EditMaterialCommand = 501;

        // Semantic palette for Longitudinal (L), Transverse (C) and Ura (ウラ)
        private static readonly Color LongColor = Color.FromArgb(22, 125, 76);
        private static readonly Color LongSoft = Color.FromArgb(229, 244, 236);
        private static readonly Color LongBorder = Color.FromArgb(160, 212, 183);

        private static readonly Color CrossColor = Color.FromArgb(194, 94, 14);
        private static readonly Color CrossSoft = Color.FromArgb(255, 243, 224);
        private static readonly Color CrossBorder = Color.FromArgb(245, 198, 134);

        private static readonly Color UraColor = Color.FromArgb(190, 24, 93);
        private static readonly Color UraSoft = Color.FromArgb(253, 232, 240);
        private static readonly Color UraBorder = Color.FromArgb(244, 180, 204);

        private readonly ISldWorks app;
        private readonly KadaiPreviewBackend backend;
        private readonly Timer lifecycle = new Timer { Interval = 300 };
        private readonly NumericUpDown countL = Number(1, 100, 7, 0);
        private readonly NumericUpDown countC = Number(1, 100, 4, 0);
        private readonly NumericUpDown startClearance = Number(0, 99999, 50, 1);
        private readonly NumericUpDown endClearance = Number(0, 99999, 50, 1);
        private readonly NumericUpDown fixedHeight = Number(.1m, 99999, 170, 1);
        private readonly NumericUpDown jointHeight = Number(.1m, 99999, 100, 1);
        private double longThicknessMm = 1.6, crossThicknessMm = 1.6;
        private bool panelVNotch;
        private double longFootMm, crossFootMm;
        private bool reverseLongFoot, reverseCrossFoot;
        private string lastBendTable;
        private KadaiOrientationHoleSettings orientationHole = new KadaiOrientationHoleSettings(6, 15, 15, false, false);
        private bool orientationHoleEnabled = true;
        private readonly Timer placementTimer = new Timer { Interval = 300 };
        private readonly List<(PointF A, PointF B, string Id)> ribHitLines = new List<(PointF, PointF, string)>();
        private KadaiPlan placementPlan;
        private List<KadaiProfile3D> placementRibs;
        private KadaiTubeOptionsPanel tubeOptions;
        private Action readOrientation;
        private Action readFabrication;
        private bool updatingPlacement;
        private string selectedRib;
        private readonly ComboBox stationMode = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Chia pitch tấm bám panel"
        };
        private readonly ModernButton chooseStations = new ModernButton
        {
            Dock = DockStyle.Fill, Kind = ModernButtonKind.Standard, Icon = TaiIcon.Cube,
            Tone = ModernButtonTone.Accent, Margin = new Padding(0, 2, 8, 2)
        };
        private Control marginInputs, pointInputs;
        private Label stationSummary;
        private readonly ComboBox panelDirection = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill,
            Font = TaiTheme.Body,
            ForeColor = TaiTheme.Text,
            FlatStyle = FlatStyle.Standard
        };

        private readonly ModernButton capture = new ModernButton
        {
            Text = "Chọn mặt…",
            Kind = ModernButtonKind.Standard,
            Icon = TaiIcon.Cube,
            Tone = ModernButtonTone.Accent,
            Dock = DockStyle.Fill,
            Height = 32,
            Margin = new Padding(0, 0, 8, 0)
        };

        private readonly ToolTip referenceNames = new ToolTip();
        private readonly Label panelName = FaceLabel();
        private readonly Label baseName = FaceLabel();
        private readonly Panel panelBadgeHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(26, 4, 10, 4) };
        private readonly Panel baseBadgeHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(26, 4, 10, 4) };

        private readonly ModernCard cardSelection = new ModernCard
        {
            Text = "Tham chiếu",
            HeaderStyle = ModernCardHeaderStyle.Standard,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(10, 34, 10, 8)
        };

        private readonly ModernCard cardParams = new ModernCard
        {
            Text = "Thông số",
            HeaderStyle = ModernCardHeaderStyle.Standard,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(10, 34, 10, 8)
        };

        private readonly ModernCard cardPreview = new ModernCard
        {
            Text = "Bố trí 2D",
            HeaderStyle = ModernCardHeaderStyle.Standard,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(10, 34, 10, 8)
        };

        private readonly Panel map = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(248, 250, 252), Margin = new Padding(0, 0, 0, 8) };
        private readonly Panel statusBanner = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(32, 6, 10, 6) };
        private readonly Label status = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            UseMnemonic = false,
            Font = TaiTheme.SmallStrong,
            ForeColor = TaiTheme.Text,
            BackColor = Color.Transparent
        };

        private readonly ModernButton clear = new ModernButton
        {
            Text = "Xóa Preview",
            Kind = ModernButtonKind.Standard,
            Icon = TaiIcon.Eraser,
            Tone = ModernButtonTone.Neutral,
            Size = new Size(122, 34),
            Margin = Padding.Empty
        };

        private readonly ModernButton preview = new ModernButton
        {
            Text = "Kiểm tra 3D",
            Kind = ModernButtonKind.Primary,
            Icon = TaiIcon.Cube,
            Tone = ModernButtonTone.Accent,
            Size = new Size(132, 34),
            Enabled = false,
            Margin = new Padding(0, 0, 8, 0)
        };

        private readonly ModernButton apply = new ModernButton
        {
            Text = "Tạo Part",
            Kind = ModernButtonKind.Success,
            Icon = TaiIcon.Check,
            Tone = ModernButtonTone.Success,
            Size = new Size(146, 34),
            Enabled = false,
            Margin = Padding.Empty
        };

        private KadaiPanelSource source;
        private KadaiBaseDatum baseDatum;
        private KadaiPreviewBackend.SlottedLayout layout;
        private NativeCommandPropertyManagerPage selectionPage;
        private KadaiStationPoints stationPoints;
        private bool UsesStationPoints => stationMode.SelectedIndex == 1;
        private bool CanPlace => source != null && baseDatum != null && (!UsesStationPoints || stationPoints != null);
        private KadaiRibDirection SelectedPanelDirection => panelDirection.SelectedIndex == 0
            ? KadaiRibDirection.Longitudinal : KadaiRibDirection.Transverse;
        private double PanelThicknessMm => SelectedPanelDirection == KadaiRibDirection.Longitudinal ? longThicknessMm : crossThicknessMm;
        private bool applying;
        internal bool IsApplying => applying || updatingPlacement;
        private PartNamesDialog partOptions;
        private StatusTone currentStatusTone = StatusTone.Neutral;

        private bool CanApply => layout != null && source?.DocumentTransient is AssemblyDoc && selectionPage == null;

        internal KadaiForm(ISldWorks app)
        {
            this.app = app;
            backend = new KadaiPreviewBackend(app);
            Text = "TAI TOOL — KADAI (架台)";
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = TaiTheme.Page;
            ForeColor = TaiTheme.Text;
            Font = TaiTheme.Body;
            DoubleBuffered = true;

            var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            int targetWidth = 570;
            int targetHeight = Math.Min(720, Math.Max(610, workArea.Height - 56));
            ClientSize = new Size(targetWidth, targetHeight);
            MinimumSize = new Size(510, Math.Min(620, workArea.Height - 40));
            StartPosition = FormStartPosition.Manual;
            Location = new Point(
                Math.Max(workArea.Left, workArea.Right - Width - 10),
                Math.Max(workArea.Top + 12, workArea.Top + (workArea.Height - Height) / 2));

            UIHelper.EnableDoubleBuffer(map);
            UIHelper.EnableDoubleBuffer(statusBanner);
            UIHelper.EnableDoubleBuffer(panelBadgeHost);
            UIHelper.EnableDoubleBuffer(baseBadgeHost);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = TaiTheme.Page,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

            var body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = TaiTheme.Page,
                Padding = new Padding(10, 8, 10, 6),
                Margin = Padding.Empty
            };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 130));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 264));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            BuildSelectionCard();
            BuildParametersCard();
            BuildPreviewCard();

            body.Controls.Add(cardSelection, 0, 0);
            body.Controls.Add(cardParams, 0, 1);
            body.Controls.Add(cardPreview, 0, 2);
            root.Controls.Add(body, 0, 0);

            // 3. Bottom Action Footer Bar
            var footer = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Surface,
                Padding = new Padding(12, 9, 12, 9),
                Margin = Padding.Empty
            };
            footer.Paint += (s, e) =>
            {
                using (var pen = new Pen(TaiTheme.Border, 1f))
                    e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
            };

            var footerLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            rightActions.Controls.Add(apply);
            rightActions.Controls.Add(preview);

            footerLayout.Controls.Add(clear, 0, 0);
            footerLayout.Controls.Add(rightActions, 1, 0);
            footer.Controls.Add(footerLayout);
            root.Controls.Add(footer, 0, 1);

            Controls.Add(root);

            // Event Wiring
            capture.Click += (s, e) => OpenSelectionPage();
            preview.Click += (s, e) => Preview3D();
            apply.Click += (s, e) => RunApply();
            clear.Click += (s, e) =>
            {
                ClearPreview();
                UpdateSelectionStatus();
            };
            placementTimer.Tick += (s, e) => UpdatePlacement();
            map.MouseClick += SelectPreviewRib;
            map.Paint += DrawLayout;
            map.Resize += (s, e) => map.Invalidate();

            foreach (var input in new[] { countL, countC, startClearance, endClearance, fixedHeight, jointHeight })
                WatchNumber(input);
            panelDirection.SelectedIndexChanged += (s, e) => ResetPreview();

            status.TextChanged += (s, e) =>
            {
                RefreshStatusToneFromText();
                statusBanner.Invalidate();
            };

            UpdateSelectionStatus();
            lifecycle.Tick += (s, e) => CheckSourceLifecycle();
            lifecycle.Start();
        }

        private void BuildSelectionCard()
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

            panelBadgeHost.Controls.Add(panelName);
            panelBadgeHost.Margin = new Padding(0, 1, 0, 2);
            panelBadgeHost.Paint += (s, e) => PaintSelectionBadge(e.Graphics, panelBadgeHost, source != null);
            baseBadgeHost.Controls.Add(baseName);
            baseBadgeHost.Margin = new Padding(0, 1, 0, 1);
            baseBadgeHost.Paint += (s, e) => PaintSelectionBadge(e.Graphics, baseBadgeHost, baseDatum != null);

            grid.Controls.Add(Caption("Panel", true), 0, 0);
            grid.Controls.Add(panelBadgeHost, 1, 0);
            grid.Controls.Add(Caption("Đế", true), 0, 1);
            grid.Controls.Add(baseBadgeHost, 1, 1);

            capture.Dock = DockStyle.None;
            capture.Top = 5;
            capture.Size = new Size(124, 27);
            cardSelection.Resize += (s, e) => capture.Left = cardSelection.ClientSize.Width - capture.Width - 10;
            cardSelection.Controls.Add(grid);
            cardSelection.Controls.Add(capture);
            capture.BringToFront();
        }

        private void BuildParametersCard()
        {
            panelDirection.Items.AddRange(new object[] { "Dọc", "Ngang" });
            panelDirection.SelectedIndex = 0;
            TaiComboFrame.Attach(panelDirection);
            TaiComboFrame.Attach(stationMode);

            var layoutGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty };
            layoutGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < layoutGrid.RowCount; row++)
                layoutGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 20));

            var directionRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            directionRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            directionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            directionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            directionRow.Controls.Add(Caption("Tấm bám panel", true), 0, 0);
            directionRow.Controls.Add(panelDirection, 1, 0);
            layoutGrid.Controls.Add(directionRow, 0, 0);

            Control Pair(Control left, Control right)
            {
                var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
                row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
                row.Controls.Add(left, 0, 0);
                row.Controls.Add(right, 1, 0);
                return row;
            }

            layoutGrid.Controls.Add(Pair(CreateParamCell("Số tấm dọc", countL, LongColor, true),
                CreateParamCell("Số tấm ngang", countC, CrossColor, false)), 0, 1);
            layoutGrid.Controls.Add(BuildStationModeRow(), 0, 2);
            layoutGrid.Controls.Add(BuildStationInputs(Pair(CreateParamCell("Chừa đầu (mm)", startClearance, Color.Empty, true),
                CreateParamCell("Chừa cuối (mm)", endClearance, Color.Empty, false))), 0, 3);
            layoutGrid.Controls.Add(Pair(CreateParamCell("Cao thanh (mm)", fixedHeight, Color.Empty, true),
                CreateParamCell("Cao rãnh (mm)", jointHeight, Color.Empty, false)), 0, 4);
            cardParams.Controls.Add(BuildParameterTabs(layoutGrid));
        }

        private void BuildPreviewCard()
        {
            var previewGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            previewGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            previewGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            previewGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

            statusBanner.Controls.Add(status);
            statusBanner.Paint += PaintStatusBanner;
            statusBanner.Resize += (s, e) => statusBanner.Invalidate();

            previewGrid.Controls.Add(map, 0, 0);
            previewGrid.Controls.Add(statusBanner, 0, 1);
            cardPreview.Controls.Add(previewGrid);
        }

        private static Control CreateParamCell(string title, NumericUpDown input, Color labelColor, bool isLeftColumn)
        {
            var cell = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = isLeftColumn ? new Padding(0, 2, 4, 2) : new Padding(4, 2, 0, 2)
            };
            cell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            cell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
            cell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var label = Caption(title);
            label.ForeColor = labelColor.IsEmpty ? TaiTheme.Text : labelColor;
            input.AccessibleName = title;
            input.Margin = new Padding(0, 2, 0, 0);
            cell.Controls.Add(label, 0, 0);
            cell.Controls.Add(input, 1, 0);
            return cell;
        }

        private static void PaintSelectionBadge(Graphics g, Control host, bool isSelected)
        {
            TaiTheme.Prepare(g);
            g.Clear(TaiTheme.Surface);
            var rect = new Rectangle(0, 0, host.Width - 1, host.Height - 1);
            TaiTheme.FillRound(g, rect, 5, TaiTheme.Sunken, TaiTheme.Border);
            using (var brush = new SolidBrush(isSelected ? TaiTheme.Success : TaiTheme.TextDisabled))
                g.FillEllipse(brush, 11, (host.Height - 7) / 2, 7, 7);
        }

        private void PaintStatusBanner(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);
            g.Clear(TaiTheme.Surface);

            Color fill, border, iconColor;
            TaiIcon icon;
            switch (currentStatusTone)
            {
                case StatusTone.Accent:
                    fill = TaiTheme.AccentSoft;
                    border = TaiTheme.AccentBorder;
                    iconColor = TaiTheme.Accent;
                    icon = TaiIcon.Info;
                    break;
                case StatusTone.Success:
                    fill = TaiTheme.SuccessSoft;
                    border = TaiTheme.SuccessBorder;
                    iconColor = TaiTheme.Success;
                    icon = TaiIcon.Check;
                    break;
                case StatusTone.Warning:
                    fill = TaiTheme.WarningSoft;
                    border = TaiTheme.WarningBorder;
                    iconColor = TaiTheme.Warning;
                    icon = TaiIcon.Info;
                    break;
                case StatusTone.Danger:
                    fill = TaiTheme.DangerSoft;
                    border = TaiTheme.DangerBorder;
                    iconColor = TaiTheme.Danger;
                    icon = TaiIcon.Close;
                    break;
                default:
                    fill = Color.FromArgb(245, 247, 250);
                    border = TaiTheme.Border;
                    iconColor = TaiTheme.TextMuted;
                    icon = TaiIcon.Info;
                    break;
            }

            Rectangle box = new Rectangle(0, 0, statusBanner.Width - 1, statusBanner.Height - 1);
            TaiTheme.FillRound(g, box, 6, fill, border);
            int iconSize = 16;
            TaiIcons.Draw(g, icon, new Rectangle(10, (statusBanner.Height - iconSize) / 2, iconSize, iconSize), iconColor);
        }

        private void RefreshStatusToneFromText()
        {
            string msg = status.Text ?? string.Empty;
            if (selectionPage != null)
            {
                currentStatusTone = StatusTone.Accent;
                status.ForeColor = TaiTheme.Accent;
            }
            else if (msg.IndexOf("không", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("lỗi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("mất", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("thay đổi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("trùng", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("cắt qua", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("nghiêng", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                currentStatusTone = StatusTone.Danger;
                status.ForeColor = TaiTheme.Danger;
            }
            else if (msg.IndexOf("ngoài biên", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     msg.IndexOf("cần Assembly", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                currentStatusTone = StatusTone.Warning;
                status.ForeColor = TaiTheme.Warning;
            }
            else if (msg.StartsWith("Đã tạo Preview", StringComparison.OrdinalIgnoreCase) ||
                     msg.StartsWith("Đã chèn", StringComparison.OrdinalIgnoreCase) ||
                     msg.StartsWith("Đã chọn hai mặt", StringComparison.OrdinalIgnoreCase))
            {
                currentStatusTone = StatusTone.Success;
                status.ForeColor = TaiTheme.Success;
            }
            else if (applying)
            {
                currentStatusTone = StatusTone.Accent;
                status.ForeColor = TaiTheme.Accent;
            }
            else
            {
                currentStatusTone = StatusTone.Neutral;
                status.ForeColor = TaiTheme.Text;
            }
        }

        private void UpdatePreviewCardBadge()
        {
            cardPreview.BadgeText = layout == null ? "" : layout.JoinedCrossings + "/" + layout.Plan.CrossingCount + " khớp";
            cardPreview.BadgeTone = layout != null && layout.JoinedCrossings == layout.Plan.CrossingCount
                ? ModernButtonTone.Success : ModernButtonTone.Warning;
        }

        private Control BuildStationModeRow()
        {
            stationMode.Items.AddRange(new object[] { "Theo khoảng chừa base", "Theo 2 điểm trên panel" });
            stationMode.SelectedIndex = 0;
            stationMode.SelectedIndexChanged += (s, e) =>
            {
                ClearPreview();
                UpdateSelectionStatus();
                SchedulePlacement();
            };
            chooseStations.Click += (s, e) => OpenStationSelection();

            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.Controls.Add(Caption("Chia pitch"), 0, 0);
            row.Controls.Add(stationMode, 1, 0);
            return row;
        }

        private Control BuildStationInputs(Control margins)
        {
            marginInputs = margins;
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            stationSummary = Caption("");
            row.Controls.Add(chooseStations, 0, 0);
            row.Controls.Add(stationSummary, 1, 0);
            pointInputs = row;

            var host = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            host.Controls.Add(marginInputs);
            host.Controls.Add(pointInputs);
            return host;
        }

        private void OpenStationSelection()
        {
            if (source == null || baseDatum == null || !UsesStationPoints) return;
            readFabrication();
            OpenReferenceSelector(() => new KadaiStationSelectionPage(app, backend, source, baseDatum,
                SelectedPanelDirection, PanelThicknessMm, stationPoints, AcceptStationPoints, SelectionPageClosed));
        }

        private void AcceptStationPoints(KadaiStationPoints points)
        {
            if (IsDisposed || Disposing) return;
            stationPoints = points;
            source.DocumentTransient.ClearSelection2(true);
            ClearPreview();
            UpdateSelectionStatus();
            SchedulePlacement();
        }

        private void UpdateStationControls()
        {
            marginInputs.Visible = !UsesStationPoints;
            pointInputs.Visible = UsesStationPoints;
            chooseStations.Enabled = source != null && baseDatum != null;
            chooseStations.Text = stationPoints == null ? "Chọn 2 điểm…" : "Chọn lại 2 điểm…";
            referenceNames.SetToolTip(stationMode, UsesStationPoints
                ? "Phương còn lại dùng các giá trị ở chế độ Theo khoảng chừa base." : null);
            if (!UsesStationPoints) return;
            if (!CanPlace)
            {
                stationSummary.Text = "Chưa chọn";
                return;
            }
            int count = SelectedPanelDirection == KadaiRibDirection.Longitudinal ? (int)countL.Value : (int)countC.Value;
            if (count < 2)
            {
                stationSummary.Text = "Cần ít nhất 2 tấm";
                return;
            }
            try
            {
                readFabrication();
                var range = KadaiPreviewBackend.ProjectPanelStations(source, baseDatum, SelectedPanelDirection, stationPoints, PanelThicknessMm);
                stationSummary.Text = $"Pitch {(Math.Abs(range.Last - range.First) - PanelThicknessMm) / (count - 1):0.###} mm";
            }
            catch (InvalidOperationException)
            {
                stationSummary.Text = "Chọn lại điểm";
            }
        }

        private void OpenSelectionPage() =>
            OpenReferenceSelector(() => new KadaiSelectionPage(app, backend, source, baseDatum, AcceptReferences, SelectionPageClosed));

        private void OpenReferenceSelector(Func<NativeCommandPropertyManagerPage> create)
        {
            if (updatingPlacement || applying || selectionPage != null) return;
            var page = create();
            selectionPage = page;
            placementTimer.Stop();
            Hide();
            try { page.Show(); }
            catch (Exception ex)
            {
                Trace.WriteLine("[KADAI] PropertyManager · " + ex);
                page.Dismiss();
                SelectionPageClosed(page);
                status.Text = ex.Message;
            }
        }

        private void SelectionPageClosed(NativeCommandPropertyManagerPage page)
        {
            if (selectionPage != page || IsDisposed || Disposing) return;
            selectionPage = null;
            UpdateSelectionStatus();
            Show();
            if (layout == null) SchedulePlacement();
        }

        private void AcceptReferences(KadaiPanelSource panel, KadaiBaseDatum datum)
        {
            if (IsDisposed || Disposing) return;
            source = panel;
            baseDatum = datum;
            stationPoints = null;
            panel.DocumentTransient.ClearSelection2(true);
            ClearPreview();
            UpdateSelectionStatus();
            SchedulePlacement();
        }

        private void UpdateSelectionStatus()
        {
            panelName.Text = SourceName(source);
            baseName.Text = SourceName(baseDatum?.Source);
            referenceNames.SetToolTip(panelName, source == null ? null : panelName.Text);
            referenceNames.SetToolTip(baseName, baseDatum == null ? null : baseName.Text);
            panelName.ForeColor = source != null ? TaiTheme.Text : TaiTheme.TextMuted;
            baseName.ForeColor = baseDatum != null ? TaiTheme.Text : TaiTheme.TextMuted;
            panelBadgeHost.Invalidate();
            baseBadgeHost.Invalidate();

            UpdateStationControls();
            preview.Enabled = CanPlace && selectionPage == null;
            apply.Enabled = CanApply;

            if (layout == null)
                status.Text = baseDatum == null ? "Chọn mặt panel và đế."
                    : CanPlace ? "Bấm Kiểm tra 3D để kiểm tra rãnh và lỗ."
                    : "Chọn điểm đầu và cuối trên panel.";

            UpdatePreviewCardBadge();
        }

        private KadaiRequest ReadRequest(bool includeTubes)
        {
            readOrientation();
            readFabrication();
            const double slotClearanceMm = .2;
            return new KadaiRequest
            {
                LongRibCount = (int)countL.Value, CrossRibCount = (int)countC.Value,
                StartClearanceMm = (double)startClearance.Value, EndClearanceMm = (double)endClearance.Value,
                FixedHeightMm = (double)fixedHeight.Value,
                JointHeightMm = (double)jointHeight.Value,
                OrientationHole = orientationHoleEnabled ? orientationHole : null,
                PanelVNotch = panelVNotch,
                Tubes = includeTubes ? tubeOptions.ReadSettings() : null,
                PanelRibDirection = SelectedPanelDirection,
                PanelStationRangeMm = UsesStationPoints
                    ? KadaiPreviewBackend.ProjectPanelStations(source, baseDatum, SelectedPanelDirection, stationPoints, PanelThicknessMm)
                    : ((double First, double Last)?)null,
                LongThicknessMm = longThicknessMm, CrossThicknessMm = crossThicknessMm,
                LongFootWidthMm = longFootMm, CrossFootWidthMm = crossFootMm,
                ReverseLongFoot = reverseLongFoot, ReverseCrossFoot = reverseCrossFoot,
                LongSlotExtraMm = slotClearanceMm, CrossSlotExtraMm = slotClearanceMm
            };
        }

        private void Preview3D()
        {
            if (updatingPlacement || applying || selectionPage != null || !CanPlace) return;
            placementTimer.Stop();
            updatingPlacement = true;
            layout = null;
            apply.Enabled = false;
            try
            {
                if (source == null) throw new InvalidOperationException("Chọn mặt panel trước.");
                var request = ReadRequest(true);
                SetApplyStatus("Đang chuẩn bị Preview 3D…");
                UseWaitCursor = true;
                var result = backend.BuildBaseLayout(request, source, baseDatum, SetApplyStatus);
                SetApplyStatus("Đang hiển thị Preview 3D…");
                backend.ShowTemporaryPreview(source, result);
                layout = result;
                placementPlan = result.Plan;
                placementRibs = result.Blanks;
                if (selectedRib != null && placementRibs.Exists(rib => rib.RibId == selectedRib))
                    backend.SetHighlightedRib(selectedRib, KadaiUraSide.Unset);
                else
                    selectedRib = null;
                apply.Enabled = CanApply;
                UpdatePreviewCardBadge();
                map.Invalidate();
                int outside = layout.Plan.CrossingCount - layout.JoinedCrossings;
                status.Text = outside == 0 ? "Đã tạo Preview." : "Đã tạo Preview. " + outside + " giao điểm nằm ngoài biên thanh.";
                if (layout.Tubes != null)
                {
                    var tubes = layout.Tubes;
                    int shortCount = tubes.Settings.ShortCount;
                    status.Text += tubes.Settings.AlignToBase
                        ? $" {shortCount} × {tubes.Axes[0].Length * 1000:0.0} mm và {tubes.Axes.Length - shortCount} × {tubes.Axes[shortCount].Length * 1000:0.0} mm."
                        : $" {tubes.Axes.Length} ống.";
                }
                if (!CanApply) status.Text += " Apply cần Assembly.";
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[KADAI] Preview 3D · " + ex);
                status.Text = ex.Message;
            }
            finally { updatingPlacement = false; UseWaitCursor = false; }
        }

        private async void RunApply()
        {
            if (applying || !CanApply) return;
            string previousStatus = status.Text;
            var ready = layout;
            var sourceDocument = source;
            string step = "Chọn Template Part";
            applying = true;
            apply.Enabled = false;
            Enabled = false;
            try
            {
                string partTemplate = SelectTemplate(".prtdot", "Part", "Kadai · 1/5 · Template Part gân", "Part gân");
                if (partTemplate == null) return;
                step = "Chọn Bend Table gân";
                string bendTable = ChooseBendTable(partTemplate);
                if (bendTable == null) return;
                string tubeTemplate = null;
                if (ready.Tubes != null)
                {
                    step = "Chọn template Part ống";
                    tubeTemplate = SelectTemplate(".prtdot", "Part", "Kadai · 1/5 · Template Part ống", "Part ống");
                    if (tubeTemplate == null) return;
                }
                step = "Chọn vật liệu";
                string materialDatabase;
                string material = SelectMaterial(partTemplate, out materialDatabase);
                if (material == null) return;
                string tubeMaterial = null, tubeDatabase = null;
                if (ready.Tubes != null)
                {
                    step = "Chọn vật liệu ống";
                    tubeMaterial = SelectMaterialFor(tubeTemplate, out tubeDatabase, "2. Chọn vật liệu ống, bấm Apply rồi đóng hộp thoại Material.", false);
                    if (tubeMaterial == null) return;
                }
                int activateError = 0;
                app.ActivateDoc3(sourceDocument.DocumentTransient.GetTitle(), false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateError);

                step = "Đặt tên Part và chọn mặt ウラ";
                // Switching to the material Part may discard the displayed bodies.
                backend.ShowTemporaryPreview(sourceDocument, ready);
                var choices = await ChoosePartNamesAsync(ready.Blanks, material, sourceDocument);
                if (choices.Names == null || IsDisposed) return;
                if (!backend.IsSourceCurrent(sourceDocument) || baseDatum == null || !backend.IsSourceCurrent(baseDatum.Source))
                    throw new InvalidOperationException("Assembly đã thay đổi. Hãy tạo lại Preview trước khi tiếp tục.");
                step = "Chọn Template Drawing";
                string drawingTemplate = SelectTemplate(".drwdot", "Draw", "Kadai · 4/5 · Template bản vẽ");
                if (drawingTemplate == null) return;

                step = "Chọn thư mục lưu";
                using (var folder = new FolderBrowserDialog
                {
                    Description = "5. Chọn nơi lưu bộ chi tiết Kadai",
                    SelectedPath = Path.GetDirectoryName(sourceDocument.DocumentPath) ?? string.Empty
                })
                {
                    if (folder.ShowDialog(this) != DialogResult.OK) return;
                    var options = new KadaiApplyOptions(partTemplate, drawingTemplate, material, materialDatabase,
                        choices.Names, choices.UraSides, tubeTemplate, tubeMaterial, tubeDatabase, bendTable);
                    step = "Tạo gói Kadai";
                    ApplyToFolder(folder.SelectedPath, options);
                }
            }
            catch (Exception ex)
            {
                previousStatus = step + " · " + ex.Message;
                Trace.WriteLine("[KADAI] " + step + System.Environment.NewLine + ex);
                if (!IsDisposed) MessageBox.Show(this, previousStatus, "Kadai", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                applying = false;
                if (!IsDisposed)
                {
                    status.Text = previousStatus;
                    Enabled = true;
                    apply.Enabled = CanApply;
                }
            }
        }

        private async Task<(Dictionary<string, string> Names, Dictionary<string, KadaiUraSide> UraSides)>
            ChoosePartNamesAsync(IReadOnlyList<KadaiProfile3D> ribs, string material, KadaiPanelSource assembly)
        {
            var workArea = Screen.FromControl(this).WorkingArea;
            bool wasVisible = Visible;
            var currentLayout = layout;
            Func<Dictionary<string, KadaiUraSide>, Dictionary<string, string>> shareParts =
                currentLayout != null && ReferenceEquals(currentLayout.Blanks, ribs)
                    ? sides => KadaiJointGeometry.SharedParts(currentLayout.Blanks, currentLayout.Joints,
                        currentLayout.Plan.Settings.BottomMm, id => sides[id])
                    : (Func<Dictionary<string, KadaiUraSide>, Dictionary<string, string>>)null;
            using (var inspection = backend.BeginInspection(assembly))
            using (var dialog = new PartNamesDialog(ribs, material, backend.SetHighlightedRib,
                inspection.LookAt, inspection.VisibleSide, backend.SetInspectionIsolation,
                () => backend.IsSourceCurrent(assembly) && baseDatum != null && backend.IsSourceCurrent(baseDatum.Source), shareParts))
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                dialog.FormClosed += (s, e) => done.TrySetResult(dialog.Names != null);
                dialog.StartPosition = FormStartPosition.Manual;
                dialog.Location = new Point(Math.Max(workArea.Left, workArea.Right - dialog.Width - 16),
                    Math.Max(workArea.Top, workArea.Top + (workArea.Height - dialog.Height) / 2));
                Hide();
                partOptions = dialog;
                try
                {
                    var frame = app.Frame() as Frame;
                    if (frame == null || frame.GetHWndx64() == 0) dialog.Show();
                    else dialog.Show(new SolidWorksWindow(new IntPtr(frame.GetHWndx64())));
                    return await done.Task ? (dialog.Names, dialog.UraSides) : (null, null);
                }
                finally
                {
                    partOptions = null;
                    try
                    {
                        if (!IsDisposed && backend.IsSourceCurrent(assembly))
                        {
                            backend.SetInspectionIsolation(null);
                            backend.SetHighlightedRib(null, KadaiUraSide.Unset);
                        }
                    }
                    catch (COMException ex) { Trace.WriteLine("[KADAI] Reset naming highlight: " + ex); }
                    catch (InvalidOperationException ex) { Trace.WriteLine("[KADAI] Reset naming highlight: " + ex); }
                    if (wasVisible && !IsDisposed) Show();
                }
            }
        }

        private sealed class SolidWorksWindow : IWin32Window
        {
            public IntPtr Handle { get; }
            internal SolidWorksWindow(IntPtr handle) { Handle = handle; }
        }

        private Control BuildParameterTabs(Control layoutInputs)
        {
            var tabs = new TabControl { Dock = DockStyle.Fill };
            void AddTab(string label, Control content)
            {
                var page = new TabPage(label) { BackColor = SystemColors.Window, Padding = new Padding(8) };
                page.Controls.Add(content);
                tabs.TabPages.Add(page);
            }
            tubeOptions = new KadaiTubeOptionsPanel();
            tubeOptions.OptionsChanged += (s, e) => ResetPreview();
            AddTab("Bố trí", layoutInputs);
            AddTab("Lỗ định hướng", BuildOrientationInputs());
            AddTab("Ống", tubeOptions);
            AddTab("Tấm / Cánh L", BuildFabricationInputs());
            return tabs;
        }

        private static TableLayoutPanel OptionsGrid(params float[] widths)
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = widths.Length };
            foreach (float width in widths) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, width));
            return grid;
        }

        private static Control ScrollOptions(Control fields)
        {
            var host = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            host.Controls.Add(fields);
            return host;
        }

        private void WatchNumber(NumericUpDown input)
        {
            input.TextChanged += (s, e) => ResetPreview();
            input.ValueChanged += (s, e) => ResetPreview();
        }

        private Control BuildFabricationInputs()
        {
            var fields = OptionsGrid(40, 30, 30);
            var longThick = Number(.1m, 50m, (decimal)longThicknessMm, 2);
            var crossThick = Number(.1m, 50m, (decimal)crossThicknessMm, 2);
            var useLong = new CheckBox { Checked = longFootMm > 0, Text = "Bật", AutoSize = true };
            var useCross = new CheckBox { Checked = crossFootMm > 0, Text = "Bật", AutoSize = true };
            var longFoot = Number(1, 500, (decimal)(longFootMm > 0 ? longFootMm : 20), 1);
            var crossFoot = Number(1, 500, (decimal)(crossFootMm > 0 ? crossFootMm : 20), 1);
            var longReverse = new CheckBox { Checked = reverseLongFoot, Text = "Đảo hướng", AutoSize = true };
            var crossReverse = new CheckBox { Checked = reverseCrossFoot, Text = "Đảo hướng", AutoSize = true };
            fields.Controls.Add(new Label { Text = "Dọc (xanh)", AutoSize = true }, 1, 0);
            fields.Controls.Add(new Label { Text = "Ngang (cam)", AutoSize = true }, 2, 0);
            void Row(int row, string label, Control longitudinal, Control transverse)
            {
                fields.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
                fields.Controls.Add(longitudinal, 1, row);
                fields.Controls.Add(transverse, 2, row);
            }
            Row(1, "Bề dày (mm)", longThick, crossThick);
            Row(2, "Bẻ L tỳ base", useLong, useCross);
            Row(3, "Rộng cánh (mm)", longFoot, crossFoot);
            Row(4, "Hướng bẻ", longReverse, crossReverse);
            var vNotch = new CheckBox { Text = "Rãnh V tại mép panel", Checked = panelVNotch, AutoSize = true };
            fields.Controls.Add(vNotch, 0, 5);
            fields.SetColumnSpan(vNotch, 3);
            referenceNames.SetToolTip(vNotch, "Rộng 3 mm về phía ngoài panel, sâu 5 mm từ điểm giao.");
            vNotch.CheckedChanged += (s, e) => ResetPreview();
            void RefreshInputs()
            {
                longFoot.Enabled = longReverse.Enabled = useLong.Checked;
                crossFoot.Enabled = crossReverse.Enabled = useCross.Checked;
            }
            foreach (var input in new[] { longThick, crossThick, longFoot, crossFoot }) WatchNumber(input);
            foreach (var input in new[] { useLong, useCross, longReverse, crossReverse })
                input.CheckedChanged += (s, e) => { RefreshInputs(); ResetPreview(); };
            RefreshInputs();
            readFabrication = () =>
            {
                longThicknessMm = (double)longThick.Value;
                crossThicknessMm = (double)crossThick.Value;
                longFootMm = useLong.Checked ? (double)longFoot.Value : 0;
                crossFootMm = useCross.Checked ? (double)crossFoot.Value : 0;
                reverseLongFoot = longReverse.Checked;
                reverseCrossFoot = crossReverse.Checked;
                panelVNotch = vNotch.Checked;
            };
            return ScrollOptions(fields);
        }

        private Control BuildOrientationInputs()
        {
            var fields = OptionsGrid(59, 41);
            var enabled = new CheckBox { Text = "Tạo lỗ định hướng", Checked = orientationHoleEnabled, AutoSize = true };
            var diameter = Number(.1m, 1000, (decimal)orientationHole.DiameterMm, 2);
            var end = Number(.1m, 99999, (decimal)orientationHole.FromEndMm, 2);
            var bottom = Number(.1m, 99999, (decimal)orientationHole.FromBaseMm, 2);
            var longitudinal = HoleEndChoice(orientationHole.LongitudinalAtFinish);
            var transverse = HoleEndChoice(orientationHole.TransverseAtFinish);
            fields.Controls.Add(enabled, 0, 0);
            fields.SetColumnSpan(enabled, 2);
            var inputs = new Control[] { diameter, end, bottom, longitudinal, transverse };
            var labels = new[] { "Đường kính Ø (mm)", "Từ đầu thanh đến tâm (mm)", "Từ đáy đến tâm (mm)",
                "Góc dưới · Dọc", "Góc dưới · Ngang" };
            for (int i = 0; i < inputs.Length; i++)
            {
                fields.Controls.Add(new Label { Text = labels[i], AutoSize = true, Anchor = AnchorStyles.Left }, 0, i + 1);
                fields.Controls.Add(inputs[i], 1, i + 1);
                inputs[i].Enabled = enabled.Checked;
            }
            enabled.CheckedChanged += (s, e) =>
            {
                foreach (var input in inputs) input.Enabled = enabled.Checked;
                ResetPreview();
            };
            foreach (var input in new[] { diameter, end, bottom }) WatchNumber(input);
            longitudinal.SelectedIndexChanged += (s, e) => ResetPreview();
            transverse.SelectedIndexChanged += (s, e) => ResetPreview();
            readOrientation = () =>
            {
                orientationHoleEnabled = enabled.Checked;
                orientationHole = new KadaiOrientationHoleSettings((double)diameter.Value, (double)end.Value,
                    (double)bottom.Value, longitudinal.SelectedIndex == 1, transverse.SelectedIndex == 1);
            };
            return ScrollOptions(fields);
        }

        private string ChooseBendTable(string template)
        {
            string fromTemplate = null;
            var scratch = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
            if (scratch == null) throw new InvalidOperationException("Không đọc được Bend Table trong template Part gân.");
            try
            {
                for (var feature = scratch.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                {
                    if (feature.GetDefinition() is SheetMetalFeatureData settings)
                    {
                        string value = settings.GetCustomBendAllowance()?.BendTableFile;
                        if (File.Exists(value)) { fromTemplate = value; break; }
                    }
                }
            }
            finally { app.CloseDoc(scratch.GetTitle()); }
            string initial = fromTemplate ?? lastBendTable ?? KadaiApplyOptions.CompanyBendTable;
            SetApplyStatus("Chọn Bend Table Excel dùng để tính phôi 展開 của gân.");
            using (var dialog = new OpenFileDialog
            {
                Title = "Kadai · Chọn Bend Table của gân",
                Filter = "Bend Table Excel (*.xlsx;*.xls)|*.xlsx;*.xls|Bend Table SolidWorks (*.btl)|*.btl",
                InitialDirectory = Directory.Exists(Path.GetDirectoryName(initial)) ? Path.GetDirectoryName(initial) : "",
                FileName = File.Exists(initial) ? Path.GetFileName(initial) : ""
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return null;
                lastBendTable = dialog.FileName;
                return lastBendTable;
            }
        }

        private static ComboBox HoleEndChoice(bool finish)
        {
            var input = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Dock = DockStyle.Fill,
                Font = TaiTheme.Body,
                ForeColor = TaiTheme.Text,
                FlatStyle = FlatStyle.Standard
            };
            input.Items.AddRange(new[] { "Đầu thanh", "Cuối thanh" });
            input.SelectedIndex = finish ? 1 : 0;
            TaiComboFrame.Attach(input);
            return input;
        }

        private string ApplyToFolder(string parentDirectory, KadaiApplyOptions options)
        {
            string directory;
            try
            {
                directory = backend.ApplyBaseLayout(layout, source, baseDatum, parentDirectory, options, SetApplyStatus,
                    DimensionFlatView, CreateDimensionedSection);
                source = null;
                baseDatum = null;
                stationPoints = null;
                UpdateSelectionStatus();
            }
            finally { ClearPreview(); }
            Close();
            return directory;
        }

        private SolidWorks.Interop.sldworks.View CreateDimensionedSection(ModelDoc2 drawing,
            SolidWorks.Interop.sldworks.View folded, SketchSegment cutLine)
        {
            var section = new AutoVCutSectionCommand(app).CreateNormalPartSection(drawing, folded, cutLine);
            var drawingDoc = (DrawingDoc)drawing;
            string name = section.GetName2();
            if (!drawingDoc.ActivateView(name))
                throw new InvalidOperationException("Không kích hoạt được Section để ghi kích thước.");
            drawing.ClearSelection2(true);
            var selection = (SelectionMgr)drawing.SelectionManager;
            var data = (SelectData)selection.CreateSelectData();
            data.View = section;

            var symbols = section.GetSFSymbols() as object[] ?? new object[0];
            var omoteEdge = symbols.OfType<SFSymbol>().Select(symbol => symbol.GetAnnotation() as Annotation)
                .Where(annotation => (annotation?.GetName() ?? "").StartsWith("TAI_OMOTE_SURFACE_", StringComparison.Ordinal))
                .SelectMany(annotation => annotation.GetAttachedEntities3() as object[] ?? new object[0])
                .OfType<Edge>().FirstOrDefault();
            var nativeEdges = section.GetPolylines7(1, out _) as object[] ?? new object[0];
            var seed = omoteEdge ?? nativeEdges.OfType<Edge>().OrderByDescending(SectionLineLengthSquared)
                .FirstOrDefault(edge => SectionLineLengthSquared(edge) > 0);
            if (!(seed is Entity entity) || !entity.Select4(false, data) ||
                selection.GetSelectedObjectsDrawingView2(1, -1)?.GetName2() != name)
                throw new InvalidOperationException("Không chọn được cạnh thân Section để chạy DIM mặt cắt.");

            new LenhDimCanhSongSong(app).RunForKadaiSection(6);
            section = ((object[])drawingDoc.GetViews()).OfType<object[]>().SelectMany(items => items)
                .OfType<SolidWorks.Interop.sldworks.View>().Single(view => view.GetName2() == name);
            var dimensions = new List<DisplayDimension>();
            for (var dimension = section.GetFirstDisplayDimension5(); dimension != null; dimension = dimension.GetNext5())
                if (dimension.GetType() == (int)swDimensionType_e.swLinearDimension) dimensions.Add(dimension);
            if (dimensions.Count < 2) throw new InvalidOperationException("Section chưa đủ kích thước hai cạnh chữ L.");
            int inputPreference = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
            bool previousInput = app.GetUserPreferenceToggle(inputPreference);
            try
            {
                app.SetUserPreferenceToggle(inputPreference, false);
                DimensionSectionEnvelope(drawing, drawingDoc, section, folded, dimensions);
            }
            finally { app.SetUserPreferenceToggle(inputPreference, previousInput); }
            return section;
        }

        private void DimensionSectionEnvelope(ModelDoc2 drawing, DrawingDoc drawingDoc,
            SolidWorks.Interop.sldworks.View section, SolidWorks.Interop.sldworks.View folded, List<DisplayDimension> dimensions)
        {
            if (!drawingDoc.ActivateView(section.GetName2()))
                throw new InvalidOperationException("Không kích hoạt được Section để ghi chiều rộng và chiều cao.");
            var selection = (SelectData)((SelectionMgr)drawing.SelectionManager).CreateSelectData();
            selection.View = section;
            var math = (MathUtility)app.GetMathUtility();
            var transform = section.ModelToViewTransform;
            var vertices = (section.GetPolylines7(1, out _) as object[] ?? new object[0]).OfType<Edge>()
                .SelectMany(edge => new[] { edge.GetStartVertex() as Vertex, edge.GetEndVertex() as Vertex })
                .Where(vertex => vertex != null)
                .Select(vertex => (Entity: (Entity)vertex, Point: (double[])((MathPoint)
                    ((MathPoint)math.CreatePoint(vertex.GetPoint())).MultiplyTransform(transform)).ArrayData)).ToArray();
            if (vertices.Length < 4)
                throw new InvalidOperationException("Không đo được biên mặt cắt cho kích thước tổng.");
            var bounds = (double[])section.GetOutline();
            var parent = (double[])folded.Position;
            bool leftOfParent = (bounds[0] + bounds[2]) / 2 < parent[0];
            for (int axis = 0; axis < 2; axis++)
            {
                int across = 1 - axis;
                var first = vertices.OrderBy(vertex => vertex.Point[axis]).ThenBy(vertex => vertex.Point[across]).First();
                var last = vertices.OrderByDescending(vertex => vertex.Point[axis]).ThenBy(vertex => vertex.Point[across]).First();
                double expected = (last.Point[axis] - first.Point[axis]) / section.ScaleDecimal;
                int axisType = axis == 0 ? (int)swDimensionType_e.swHorLinearDimension : (int)swDimensionType_e.swVertLinearDimension;
                var same = dimensions.FirstOrDefault(dim => (dim.Type2 == axisType || dim.Type2 == (int)swDimensionType_e.swLinearDimension) &&
                    Math.Abs(dim.GetDimension2(0).SystemValue - expected) <= .00002);
                if (same != null) { dimensions.Remove(same); continue; }
                drawing.ClearSelection2(true);
                if (!first.Entity.Select4(false, selection) || !last.Entity.Select4(true, selection))
                    throw new InvalidOperationException("Không chọn được hai đỉnh biên của Section.");
                const double offset = .012;
                var dimension = axis == 0
                    ? drawing.AddHorizontalDimension2((first.Point[0] + last.Point[0]) / 2, bounds[1] - offset, 0) as DisplayDimension
                    : drawing.AddVerticalDimension2(leftOfParent ? bounds[0] - offset : bounds[2] + offset,
                        (first.Point[1] + last.Point[1]) / 2, 0) as DisplayDimension;
                if (dimension == null || Math.Abs(dimension.GetDimension2(0).SystemValue - expected) > .00002)
                    throw new InvalidOperationException("SolidWorks chưa ghi đúng kích thước tổng của Section.");
            }
            drawing.ClearSelection2(true);
            drawing.EditRebuild3();
        }

        private static double SectionLineLengthSquared(Edge edge)
        {
            if (!(edge.GetCurve() is Curve curve) || !curve.IsLine() ||
                !(edge.GetStartVertex() is Vertex start) || !(edge.GetEndVertex() is Vertex end)) return 0;
            return ((double[])start.GetPoint()).Zip((double[])end.GetPoint(), (a, b) => (a - b) * (a - b)).Sum();
        }

        private void DimensionFlatView(ModelDoc2 drawing, SolidWorks.Interop.sldworks.View view)
        {
            if (app.IsSame(app.ActiveDoc, drawing) != (int)swObjectEquality.swObjectSame)
                throw new InvalidOperationException("Hãy kích hoạt Drawing vừa tạo để chạy DIM Kegaki.");
            drawing.ClearSelection2(true);
            if (!drawing.Extension.SelectByID2(view.GetName2(), "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0))
                throw new InvalidOperationException("Không chọn được hình chiếu 展開 để chạy DIM Kegaki.");
            new TaoDimKegaki(app).RunNative(10, false);
            var holeDimensions = new DimKichThuocLo(app);
            if (!holeDimensions.HasVisibleHoles(view)) return;
            drawing.ClearSelection2(true);
            if (!drawing.Extension.SelectByID2(view.GetName2(), "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0))
                throw new InvalidOperationException("Không chọn được hình chiếu 展開 để ghi kích thước lỗ.");
            holeDimensions.RunNative(7, 5, false);
        }

        private void SetApplyStatus(string message)
        {
            status.Text = message;
            status.Refresh();
            statusBanner.Refresh();
        }

        private string SelectTemplate(string extension, string tab, string caption, string purpose = null)
        {
            string instruction = "Trong hộp thoại SolidWorks, mở tab " + tab + " và chọn mẫu " + extension +
                (purpose == null ? "." : " cho " + purpose + ".");
            SetApplyStatus(instruction);
            if (MessageBox.Show(this, instruction, caption, MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information) != DialogResult.OK)
                return null;

            while (true)
            {
                string selected = CaptureTemplateSelection(() => app.RunCommand(NewDocumentCommand, ""));
                if (selected == null) return null;
                if (selected.Length == 0)
                {
                    Trace.WriteLine("[KADAI] The new document command did not report the template path.");
                    return BrowseTemplateFile(extension);
                }
                if (!string.Equals(Path.GetExtension(selected), extension, StringComparison.OrdinalIgnoreCase))
                {
                    Trace.WriteLine("[KADAI] Expected " + extension + ", selected: " + selected);
                    if (MessageBox.Show(this, instruction + "\nMục đã chọn là " + Path.GetFileName(selected) + ".",
                        caption, MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) != DialogResult.Retry)
                        return null;
                    continue;
                }
                KadaiApplyOptions.RequireTemplate(selected, extension);
                return selected;
            }
        }

        private string CaptureTemplateSelection(Action invoke)
        {
            var events = (DSldWorksEvents_Event)app;
            var selection = new TemplateSelection();
            ModelDoc2 scratch = null;
            DSldWorksEvents_FileNewPreNotifyEventHandler beforeCreate = (type, path) =>
            {
                Trace.WriteLine("[KADAI] FileNewPreNotify " + type + ": " + path);
                return selection.BeforeCreate(path);
            };
            DSldWorksEvents_FileNewNotify2EventHandler afterCreate = (document, type, path) =>
            {
                Trace.WriteLine("[KADAI] FileNewNotify2 " + type + ": " + path);
                if (scratch == null) scratch = document as ModelDoc2;
                selection.AfterCreate(path);
                return 0;
            };
            events.FileNewPreNotify += beforeCreate;
            try
            {
                events.FileNewNotify2 += afterCreate;
                try { invoke(); }
                finally { events.FileNewNotify2 -= afterCreate; }
            }
            finally
            {
                events.FileNewPreNotify -= beforeCreate;
                if (scratch != null && string.IsNullOrEmpty(scratch.GetPathName()))
                    app.CloseDoc(scratch.GetTitle());
            }
            return selection.Result;
        }

        private sealed class TemplateSelection
        {
            private string path;
            private bool created;

            // An extension-only pre-notification can be followed by cancellation.
            public string Result => path ?? (created ? string.Empty : null);

            public int BeforeCreate(string template)
            {
                if (!IsTemplatePath(template)) return 0;
                path = template;
                return 1; // A known template path can be used without creating a scratch document.
            }

            public void AfterCreate(string template)
            {
                created = true;
                if (IsTemplatePath(template)) path = template;
            }
        }

        private static bool IsTemplatePath(string path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return false;
            string extension = Path.GetExtension(path);
            return string.Equals(extension, ".prtdot", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".drwdot", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".asmdot", StringComparison.OrdinalIgnoreCase);
        }

        private string BrowseTemplateFile(string extension)
        {
            var setting = extension == ".prtdot" ? swUserPreferenceStringValue_e.swDefaultTemplatePart :
                swUserPreferenceStringValue_e.swDefaultTemplateDrawing;
            string defaultPath = app.GetUserPreferenceStringValue((int)setting);
            string templateFolders = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsDocumentTemplates);
            string initialFolder = (templateFolders ?? "").Split(';').Select(path => path.Trim()).FirstOrDefault(Directory.Exists)
                ?? Path.GetDirectoryName(defaultPath);
            using (var dialog = new OpenFileDialog
            {
                Title = "Kadai · Chọn file template " + extension,
                InitialDirectory = initialFolder ?? string.Empty,
                Filter = "SolidWorks template (*" + extension + ")|*" + extension
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return null;
                KadaiApplyOptions.RequireTemplate(dialog.FileName, extension);
                return dialog.FileName;
            }
        }

        private string SelectMaterial(string partTemplate, out string databasePath) =>
            SelectMaterialFor(partTemplate, out databasePath, "2. Chọn vật liệu gân, bấm Apply rồi đóng hộp thoại Material.", true);

        private string SelectMaterialFor(string partTemplate, out string databasePath, string instruction, bool useBaseMaterial)
        {
            databasePath = null;
            SetApplyStatus(instruction);
            var scratch = app.NewDocument(partTemplate, 0, 0, 0) as ModelDoc2;
            if (scratch == null)
                throw new InvalidOperationException("SolidWorks không mở được Part tạm từ template đã chọn.");
            try
            {
                var part = (PartDoc)scratch;
                string config = scratch.ConfigurationManager.ActiveConfiguration.Name;
                string templateMaterial = part.GetMaterialPropertyName2(config, out string templateDatabase);
                if (useBaseMaterial && (string.IsNullOrWhiteSpace(templateMaterial) || backend.ResolveMaterialDatabase(templateDatabase) == null))
                {
                    string baseDatabase = backend.ResolveMaterialDatabase(baseDatum.MaterialDatabase);
                    if (!string.IsNullOrEmpty(baseDatabase) && !string.IsNullOrWhiteSpace(baseDatum.MaterialName))
                        part.SetMaterialPropertyName2(config, baseDatabase, baseDatum.MaterialName);
                }
                if (!app.RunCommand(EditMaterialCommand, ""))
                    throw new InvalidOperationException("SolidWorks không mở được hộp thoại Material cho Part tạm.");
                string database;
                string material = part.GetMaterialPropertyName2(config, out database);
                if (string.IsNullOrWhiteSpace(material)) return null;
                databasePath = backend.ResolveMaterialDatabase(database);
                if (databasePath == null)
                    throw new InvalidOperationException("Không tìm thấy thư viện của vật liệu đã chọn: " + database);
                return material;
            }
            finally { app.CloseDoc(scratch.GetTitle()); }
        }

        private sealed class PartNamesDialog : Form
        {
            private sealed class UraChoice
            {
                public string Text { get; }
                public KadaiUraSide Side { get; }

                internal UraChoice(string text, KadaiUraSide side)
                {
                    Text = text;
                    Side = side;
                }
            }

            private sealed class UraSelectionGrid : DataGridView
            {
                private const int WmMouseMove = 0x0200;
                private const int WmLeftButtonDown = 0x0201;
                private const int WmLeftButtonUp = 0x0202;
                private const int WmMouseLeave = 0x02A3;
                private const int MkLeftButton = 0x0001;
                private readonly Timer scrollDuringDrag = new Timer { Interval = 70 };
                private int anchorRow = -1;
                private int endRow = -1;
                private bool selecting;
                private DataGridViewRow[] batch;
                private int clickedColumn;

                internal DataGridViewRow[] SelectedRibs() => batch ?? SelectedRows.Cast<DataGridViewRow>().ToArray();

                internal void SelectAllRibs()
                {
                    if (!EndEdit()) return;
                    SetBatch(0, Rows.Count - 1);
                }

                protected override bool ProcessCmdKey(ref Message message, Keys keyData)
                {
                    if (keyData == (Keys.Control | Keys.A) && !IsCurrentCellInEditMode)
                    {
                        SelectAllRibs();
                        return true;
                    }
                    return base.ProcessCmdKey(ref message, keyData);
                }

                protected override bool ProcessDataGridViewKey(KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down || e.KeyCode == Keys.Home ||
                        e.KeyCode == Keys.End || e.KeyCode == Keys.PageUp || e.KeyCode == Keys.PageDown ||
                        e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
                        batch = null;
                    return base.ProcessDataGridViewKey(e);
                }
                private Rectangle dragStartArea;
                private Point pointer;
                private int selectionColumnX;
                private Message pendingMouseDown;

                internal UraSelectionGrid()
                {
                    scrollDuringDrag.Tick += (s, e) => ExtendSelection(true);
                }

                private bool BeginDrag(Message message)
                {
                    StopDrag();
                    if (ModifierKeys != Keys.None)
                    {
                        batch = null;
                        return false;
                    }
                    var point = MousePoint(message);
                    var hit = HitTest(point.X, point.Y);
                    if (hit.Type != DataGridViewHitTestType.Cell) return false;
                    if (!ContainsFocus) Focus();
                    anchorRow = hit.RowIndex;
                    clickedColumn = hit.ColumnIndex;
                    selectionColumnX = point.X;
                    pendingMouseDown = message;
                    Size threshold = SystemInformation.DragSize;
                    dragStartArea = new Rectangle(point.X - threshold.Width / 2, point.Y - threshold.Height / 2,
                        threshold.Width, threshold.Height);
                    Capture = true;
                    return true;
                }

                protected override void WndProc(ref Message message)
                {
                    if (message.Msg == WmLeftButtonDown && BeginDrag(message)) return;
                    if (anchorRow < 0)
                    {
                        base.WndProc(ref message);
                        return;
                    }
                    if (message.Msg == WmMouseLeave) return;
                    if (message.Msg == WmLeftButtonUp)
                    {
                        bool wasDrag = endRow >= 0;
                        if (!wasDrag)
                        {
                            var selected = SelectedRibs();
                            // The dropdown takes focus in one cell. Keep the selected ribs when editing that cell.
                            batch = clickedColumn == 2 && selected.Length > 1 && selected.Contains(Rows[anchorRow])
                                ? selected : null;
                        }
                        Message click = pendingMouseDown;
                        StopDrag();
                        Capture = false;
                        // A normal click still reaches the native Part name or face editor.
                        if (!wasDrag)
                        {
                            base.WndProc(ref click);
                            base.WndProc(ref message);
                            if (batch != null) PaintBatch();
                        }
                        return;
                    }
                    if (message.Msg != WmMouseMove)
                    {
                        base.WndProc(ref message);
                        return;
                    }
                    if ((message.WParam.ToInt64() & MkLeftButton) == 0)
                    {
                        StopDrag();
                        Capture = false;
                        base.WndProc(ref message);
                        return;
                    }
                    pointer = MousePoint(message);
                    if (endRow < 0)
                    {
                        if (dragStartArea.Contains(pointer) || !EndEdit() || anchorRow < 0) return;
                        batch = null;
                        CurrentCell = Rows[anchorRow].Cells[0];
                    }
                    ExtendSelection(false);
                    scrollDuringDrag.Start();
                }

                private static Point MousePoint(Message message)
                {
                    long position = message.LParam.ToInt64();
                    return new Point(unchecked((short)position), unchecked((short)(position >> 16)));
                }

                private void ExtendSelection(bool scroll)
                {
                    int first = FirstDisplayedScrollingRowIndex;
                    if (anchorRow < 0 || first < 0) return;
                    const int edge = 8;
                    int top = GetRowDisplayRectangle(first, true).Top;
                    if (scroll)
                    {
                        int step = pointer.Y < top + edge ? -1 : pointer.Y >= ClientSize.Height - edge ? 1 : 0;
                        if (step == 0 || (step < 0 && first == 0) ||
                            (step > 0 && Rows[Rows.Count - 1].Displayed &&
                             GetRowDisplayRectangle(Rows.Count - 1, false).Bottom <= ClientSize.Height))
                            return;
                        int increment = pointer.Y < top || pointer.Y >= ClientSize.Height ? 3 : 1;
                        FirstDisplayedScrollingRowIndex = Math.Max(0, Math.Min(Rows.Count - 1, first + step * increment));
                        first = FirstDisplayedScrollingRowIndex;
                    }

                    int last = Math.Min(Rows.Count - 1, first + DisplayedRowCount(true) - 1);
                    int row = HitTest(selectionColumnX, pointer.Y).RowIndex;
                    if (row < 0) row = pointer.Y < top ? first : last;
                    if (row < 0 || endRow == row) return;

                    endRow = row;
                    SetBatch(Math.Min(anchorRow, row), Math.Max(anchorRow, row));
                }

                private void SetBatch(int start, int end)
                {
                    batch = Enumerable.Range(start, end - start + 1).Select(index => Rows[index]).ToArray();
                    PaintBatch();
                }

                private void PaintBatch()
                {
                    var selectedRows = new HashSet<DataGridViewRow>(batch);
                    selecting = true;
                    try
                    {
                        foreach (DataGridViewRow item in Rows)
                        {
                            bool selected = selectedRows.Contains(item);
                            if (item.Selected != selected) item.Selected = selected;
                        }
                    }
                    finally { selecting = false; }
                    OnSelectionChanged(EventArgs.Empty);
                }

                protected override void OnSelectionChanged(EventArgs e)
                {
                    if (!selecting) base.OnSelectionChanged(e);
                }

                protected override void OnMouseCaptureChanged(EventArgs e)
                {
                    if (!Capture && anchorRow >= 0) StopDrag();
                    base.OnMouseCaptureChanged(e);
                }

                private void StopDrag()
                {
                    anchorRow = endRow = -1;
                    scrollDuringDrag.Stop();
                }

                protected override void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        StopDrag();
                        scrollDuringDrag.Dispose();
                    }
                    base.Dispose(disposing);
                }
            }

            private readonly UraSelectionGrid grid = new UraSelectionGrid
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                BorderStyle = BorderStyle.None,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                BackgroundColor = TaiTheme.Surface,
                GridColor = TaiTheme.Divider,
                EnableHeadersVisualStyles = false,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ColumnHeadersHeight = 36,
                Font = TaiTheme.Body
            };

            private readonly Label validation = new Label
            {
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = TaiTheme.Danger,
                Font = TaiTheme.SmallStrong,
                BackColor = Color.Transparent
            };

            private readonly Action refreshInspection;
            internal Dictionary<string, string> Names { get; private set; }
            internal Dictionary<string, KadaiUraSide> UraSides { get; private set; }

            internal PartNamesDialog(IReadOnlyList<KadaiProfile3D> ribs, string material,
                Action<string, KadaiUraSide> highlight, Action<KadaiProfile3D, KadaiUraSide> lookAt,
                Func<KadaiProfile3D, KadaiUraSide> visibleSide, Action<string> isolate, Func<bool> sourceIsCurrent,
                Func<Dictionary<string, KadaiUraSide>, Dictionary<string, string>> shareParts)
            {
                Text = "Kadai · 3/5 · Tên Part và mặt ウラ";
                AutoScaleMode = AutoScaleMode.Dpi;
                BackColor = TaiTheme.Page;
                ForeColor = TaiTheme.Text;
                Font = TaiTheme.Body;
                DoubleBuffered = true;
                ClientSize = new Size(650, 680);
                MinimumSize = new Size(600, 560);
                ShowInTaskbar = false;

                UIHelper.EnableDoubleBuffer(grid);

                var root = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 3,
                    BackColor = TaiTheme.Page,
                    Padding = Padding.Empty,
                    Margin = Padding.Empty
                };
                root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
                root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

                // 1. Top Dialog Header Band
                var dialogHeader = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
                UIHelper.EnableDoubleBuffer(dialogHeader);
                dialogHeader.Paint += (s, e) =>
                {
                    Graphics g = e.Graphics;
                    TaiTheme.Prepare(g);
                    g.Clear(TaiTheme.Surface);
                    using (var topBrush = new SolidBrush(TaiTheme.Accent))
                        g.FillRectangle(topBrush, 0, 0, dialogHeader.Width, 3);

                    Rectangle iconChip = new Rectangle(12, 13, 34, 34);
                    TaiTheme.FillRound(g, iconChip, 8, UraSoft, UraBorder);
                    TaiIcons.Draw(g, TaiIcon.Tag, new Rectangle(iconChip.X + 7, iconChip.Y + 7, 20, 20), UraColor);

                    string matBadge = "Vật liệu: " + (string.IsNullOrWhiteSpace(material) ? "—" : material);
                    int pillW = TextRenderer.MeasureText(g, matBadge, TaiTheme.SmallStrong, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width + 20;
                    Rectangle pillRect = new Rectangle(Math.Max(240, dialogHeader.Width - pillW - 12), 17, pillW, 24);
                    TaiTheme.FillRound(g, pillRect, 12, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
                    TextRenderer.DrawText(g, matBadge, TaiTheme.SmallStrong, pillRect, TaiTheme.Accent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                    int textLeft = iconChip.Right + 10;
                    int textWidth = Math.Max(80, pillRect.Left - textLeft - 8);
                    TextRenderer.DrawText(g, "BƯỚC 3/5 · TÊN PART & CHỌN MẶT ウラ", TaiTheme.Title,
                        new Rectangle(textLeft, 10, textWidth, 21), TaiTheme.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    TextRenderer.DrawText(g, "Đặt tên dãy Part · Xoay 3D kiểm tra và gán mặt ウラ (màu hồng)", TaiTheme.Small,
                        new Rectangle(textLeft, 31, textWidth, 18), TaiTheme.TextMuted,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                    using (var borderPen = new Pen(TaiTheme.Border, 1f))
                        g.DrawLine(borderPen, 0, dialogHeader.Height - 1, dialogHeader.Width, dialogHeader.Height - 1);
                };
                dialogHeader.Resize += (s, e) => dialogHeader.Invalidate();
                root.Controls.Add(dialogHeader, 0, 0);

                // 2. Main Body (2 ModernCards)
                var body = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = TaiTheme.Page,
                    Padding = new Padding(10, 8, 10, 6),
                    Margin = Padding.Empty
                };
                body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
                body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                // Card 1: Auto Naming Seeds
                int longCount = ribs.Count(r => r.Direction == KadaiRibDirection.Longitudinal);
                int crossCount = ribs.Count(r => r.Direction == KadaiRibDirection.Transverse);
                var cardSeeds = new ModernCard
                {
                    Text = "1. Đặt tên Part tự động theo dãy",
                    HeaderStyle = ModernCardHeaderStyle.DarkNavy,
                    BadgeText = longCount + " thanh dọc · " + crossCount + " thanh ngang",
                    BadgeTone = ModernButtonTone.Accent,
                    Dock = DockStyle.Fill,
                    Margin = new Padding(0, 0, 0, 8),
                    Padding = new Padding(10, 40, 10, 10)
                };

                var longSeed = new TextBox { Text = "L-001", Dock = DockStyle.Fill, Font = TaiTheme.BodyStrong, ForeColor = TaiTheme.Text, BackColor = TaiTheme.Surface };
                var crossSeed = new TextBox { Text = "C-001", Dock = DockStyle.Fill, Font = TaiTheme.BodyStrong, ForeColor = TaiTheme.Text, BackColor = TaiTheme.Surface };
                TaiInputFrame.Attach(longSeed);
                TaiInputFrame.Attach(crossSeed);

                var seedGrid = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 2,
                    RowCount = 1,
                    BackColor = TaiTheme.Surface,
                    Margin = Padding.Empty
                };
                seedGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
                seedGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
                seedGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                seedGrid.Controls.Add(CreateSeedField("Tên bắt đầu · Dọc (L)", longSeed, LongColor, true), 0, 0);
                seedGrid.Controls.Add(CreateSeedField("Tên bắt đầu · Ngang (C)", crossSeed, CrossColor, false), 1, 0);
                cardSeeds.Controls.Add(seedGrid);
                body.Controls.Add(cardSeeds, 0, 0);

                // Card 2: Rib Table & 3D Inspection Controls
                var cardTable = new ModernCard
                {
                    Text = "2. Bảng danh sách thanh & Mặt ウラ",
                    HeaderStyle = ModernCardHeaderStyle.DarkNavy,
                    BadgeText = "0/" + ribs.Count + " đã chọn ウラ",
                    BadgeTone = ModernButtonTone.Warning,
                    Dock = DockStyle.Fill,
                    Margin = Padding.Empty,
                    Padding = new Padding(10, 40, 10, 10)
                };

                ConfigureTableGrid(ribs);

                var tableCardLayout = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 5,
                    BackColor = TaiTheme.Surface,
                    Margin = Padding.Empty
                };
                tableCardLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                tableCardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
                tableCardLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                tableCardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
                tableCardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
                tableCardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));

                var selectionGuide = new Label
                {
                    Text = "Kéo qua các dòng ở bất kỳ cột nào · Ctrl+A chọn tất cả",
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Font = TaiTheme.Small,
                    ForeColor = TaiTheme.TextMuted,
                    BackColor = TaiTheme.Surface
                };
                tableCardLayout.Controls.Add(selectionGuide, 0, 0);

                var gridWrap = new Panel
                {
                    Dock = DockStyle.Fill,
                    Padding = new Padding(1),
                    BackColor = TaiTheme.Border,
                    Margin = new Padding(0, 2, 0, 6)
                };
                gridWrap.Controls.Add(grid);
                tableCardLayout.Controls.Add(gridWrap, 0, 1);

                // Row 2: 3D View Controls
                var look = new ModernButton
                {
                    Text = "Xem rõ thanh",
                    Kind = ModernButtonKind.Standard,
                    Icon = TaiIcon.FitView,
                    Size = new Size(134, 32),
                    Margin = new Padding(0, 0, 6, 0)
                };
                var opposite = new ModernButton
                {
                    Text = "Xem mặt đối diện",
                    Kind = ModernButtonKind.Standard,
                    Icon = TaiIcon.RotateCw,
                    Size = new Size(154, 32),
                    Margin = new Padding(0, 0, 10, 0)
                };
                var isolation = new CheckBox
                {
                    Text = "Ẩn thanh Preview khác",
                    AutoSize = true,
                    Font = TaiTheme.Body,
                    ForeColor = TaiTheme.Text,
                    BackColor = Color.Transparent,
                    Margin = new Padding(4, 6, 0, 0)
                };
                var views = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    WrapContents = false,
                    BackColor = TaiTheme.Surface,
                    Margin = Padding.Empty,
                    Padding = new Padding(0, 2, 0, 2)
                };
                var selectAll = new ModernButton
                {
                    Text = "Chọn tất cả",
                    Kind = ModernButtonKind.Standard,
                    Size = new Size(110, 32),
                    Margin = Padding.Empty
                };
                views.Controls.AddRange(new Control[] { look, opposite, selectAll, isolation });
                tableCardLayout.Controls.Add(views, 0, 2);

                // Row 3: Ura Assignment Controls
                var choose = new ModernButton
                {
                    Text = "Chọn mặt đang xem làm ウラ",
                    Kind = ModernButtonKind.Primary,
                    Icon = TaiIcon.Check,
                    Size = new Size(242, 32),
                    Margin = new Padding(0, 0, 6, 0)
                };
                var reverse = new ModernButton
                {
                    Text = "Đảo mặt ウラ",
                    Kind = ModernButtonKind.Standard,
                    Icon = TaiIcon.Compare,
                    Size = new Size(132, 32),
                    Enabled = false,
                    Margin = new Padding(0, 0, 6, 0)
                };
                var group = new ModernButton
                {
                    Text = "Áp dụng cùng phương",
                    Kind = ModernButtonKind.Standard,
                    Icon = TaiIcon.SameParts,
                    Size = new Size(192, 32),
                    Enabled = false,
                    Margin = Padding.Empty
                };
                var sideActions = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    WrapContents = false,
                    BackColor = TaiTheme.Surface,
                    Margin = Padding.Empty,
                    Padding = new Padding(0, 2, 0, 2)
                };
                sideActions.Controls.AddRange(new Control[] { choose, reverse, group });
                tableCardLayout.Controls.Add(sideActions, 0, 3);

                // Row 4: Live Inspection Status & Validation Callout
                var hint = new Label
                {
                    Text = "Chọn thanh trong bảng. Xoay và zoom Assembly để xem hai mặt.",
                    Dock = DockStyle.Top,
                    Height = 24,
                    TextAlign = ContentAlignment.MiddleLeft,
                    AutoEllipsis = true,
                    Font = TaiTheme.BodyStrong,
                    ForeColor = TaiTheme.Text,
                    BackColor = Color.Transparent
                };
                var progress = new Label
                {
                    Text = "",
                    Dock = DockStyle.Right,
                    Width = 225,
                    TextAlign = ContentAlignment.MiddleRight,
                    AutoEllipsis = true,
                    Font = TaiTheme.SmallStrong,
                    ForeColor = TaiTheme.TextMuted,
                    BackColor = Color.Transparent
                };

                var calloutBanner = new Panel
                {
                    Dock = DockStyle.Fill,
                    Padding = new Padding(12, 6, 12, 6),
                    Margin = new Padding(0, 4, 0, 0),
                    BackColor = TaiTheme.Surface
                };
                UIHelper.EnableDoubleBuffer(calloutBanner);
                calloutBanner.Paint += (s, e) =>
                {
                    TaiTheme.Prepare(e.Graphics);
                    bool hasError = !string.IsNullOrWhiteSpace(validation.Text);
                    bool isUraPink = hint.Text.IndexOf("ウラ · màu hồng", StringComparison.OrdinalIgnoreCase) >= 0;
                    Color fill = hasError ? TaiTheme.DangerSoft : (isUraPink ? UraSoft : Color.FromArgb(245, 247, 250));
                    Color border = hasError ? TaiTheme.DangerBorder : (isUraPink ? UraBorder : TaiTheme.Border);
                    TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, calloutBanner.Width - 1, calloutBanner.Height - 1), 6, fill, border);
                };

                var bottomCalloutRow = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
                bottomCalloutRow.Controls.Add(validation);
                bottomCalloutRow.Controls.Add(progress);
                calloutBanner.Controls.Add(bottomCalloutRow);
                calloutBanner.Controls.Add(hint);
                tableCardLayout.Controls.Add(calloutBanner, 0, 4);

                cardTable.Controls.Add(tableCardLayout);
                body.Controls.Add(cardTable, 0, 1);
                root.Controls.Add(body, 0, 1);

                // 3. Bottom Dialog Footer Bar
                var next = new ModernButton
                {
                    Text = "Tiếp tục",
                    Kind = ModernButtonKind.Success,
                    Icon = TaiIcon.Check,
                    Size = new Size(132, 34),
                    Margin = Padding.Empty
                };
                var cancel = new ModernButton
                {
                    Text = "Hủy",
                    Kind = ModernButtonKind.Standard,
                    Icon = TaiIcon.Close,
                    Size = new Size(100, 34),
                    Margin = new Padding(0, 0, 8, 0)
                };
                var footer = new Panel
                {
                    Dock = DockStyle.Fill,
                    BackColor = TaiTheme.Surface,
                    Padding = new Padding(12, 9, 12, 9),
                    Margin = Padding.Empty
                };
                footer.Paint += (s, e) =>
                {
                    using (var pen = new Pen(TaiTheme.Border, 1f))
                        e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
                };
                var actions = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty
                };
                actions.Controls.AddRange(new Control[] { next, cancel });
                footer.Controls.Add(actions);
                root.Controls.Add(footer, 0, 2);

                Controls.Add(root);
                AcceptButton = next;
                CancelButton = cancel;

                var viewing = KadaiUraSide.Unset;
                var visibleSides = new Dictionary<KadaiRibDirection, KadaiUraSide>();
                bool settingSides = false;
                DataGridViewRow[] SelectedRibs() => grid.SelectedRibs();

                var rowsByRib = grid.Rows.Cast<DataGridViewRow>().ToDictionary(row => ((KadaiProfile3D)row.Tag).RibId);
                Dictionary<string, string> shared = null;
                Dictionary<string, KadaiUraSide> ReadUra() => rowsByRib.ToDictionary(pair => pair.Key,
                    pair => (KadaiUraSide)pair.Value.Cells[2].Value, StringComparer.Ordinal);
                void RefreshSharedNames()
                {
                    if (shareParts == null) return;
                    shared = shareParts(ReadUra());
                    foreach (var pair in shared)
                    {
                        var cell = rowsByRib[pair.Key].Cells[1];
                        cell.ReadOnly = pair.Key != pair.Value;
                        cell.ToolTipText = cell.ReadOnly ? "Dùng tên Part của " + pair.Value : "";
                    }
                    grid.Invalidate();
                }
                grid.CellFormatting += (s, e) =>
                {
                    if (e.RowIndex < 0 || e.ColumnIndex != 1 || shared == null) return;
                    var id = ((KadaiProfile3D)grid.Rows[e.RowIndex].Tag).RibId;
                    if (shared[id] != id) e.Value = rowsByRib[shared[id]].Cells[1].Value;
                };

                void RefreshInspection(bool draw)
                {
                    if (!(grid.CurrentRow?.Tag is KadaiProfile3D rib)) return;
                    var side = (KadaiUraSide)grid.CurrentRow.Cells[2].Value;
                    var selection = SelectedRibs();
                    try
                    {
                        bool available = sourceIsCurrent();
                        if (available && draw)
                        {
                            isolate(isolation.Checked ? rib.RibId : null);
                            highlight(rib.RibId, side);
                        }
                        viewing = available ? visibleSide(rib) : KadaiUraSide.Unset;
                        visibleSides.Clear();
                        if (available)
                        {
                            visibleSides[rib.Direction] = viewing;
                            foreach (var row in selection)
                            {
                                var target = (KadaiProfile3D)row.Tag;
                                if (!visibleSides.ContainsKey(target.Direction))
                                    visibleSides[target.Direction] = visibleSide(target);
                            }
                        }
                        look.Enabled = isolation.Enabled = next.Enabled = available;
                        opposite.Enabled = available && viewing != KadaiUraSide.Unset;
                        choose.Enabled = available && selection.Length != 0 &&
                            selection.All(row => visibleSides[((KadaiProfile3D)row.Tag).Direction] != KadaiUraSide.Unset);
                        reverse.Enabled = available && selection.Length != 0 &&
                            selection.All(row => (KadaiUraSide)row.Cells[2].Value != KadaiUraSide.Unset);
                        group.Enabled = available && selection.Length == 1 && grid.CurrentRow.Selected && side != KadaiUraSide.Unset;
                        if (!available)
                        {
                            hint.Text = "Quay lại Assembly đã Preview. Nếu nó đã thay đổi, tạo lại Preview.";
                            hint.ForeColor = TaiTheme.Warning;
                        }
                        else if (viewing == KadaiUraSide.Unset)
                        {
                            hint.Text = rib.RibId + " · Hãy xoay để thấy mặt rộng, hoặc bấm Xem rõ thanh.";
                            hint.ForeColor = TaiTheme.TextMuted;
                        }
                        else if (selection.Length > 1 && !choose.Enabled)
                        {
                            hint.Text = "Xoay Assembly để thấy mặt rộng của mọi thanh đã chọn.";
                            hint.ForeColor = TaiTheme.Warning;
                        }
                        else
                        {
                            string face = viewing == KadaiUraSide.First ? "Mặt 1" : "Mặt 2";
                            string role = side == KadaiUraSide.Unset ? "chưa chọn ウラ" : side == viewing ? "ウラ · màu hồng" : "表 · mặt lên bản vẽ";
                            hint.Text = rib.RibId + " · Đang xem " + face + " · " + role;
                            hint.ForeColor = side == viewing && side != KadaiUraSide.Unset ? UraColor : TaiTheme.Text;
                        }

                        int assignedCount = grid.Rows.Cast<DataGridViewRow>().Count(row => (KadaiUraSide)row.Cells[2].Value != KadaiUraSide.Unset);
                        progress.Text = (selection.Length > 1 ? "Đang chọn " + selection.Length + " thanh · " : "") +
                            assignedCount + "/" + ribs.Count + " thanh đã chọn mặt ウラ";
                        progress.ForeColor = assignedCount == ribs.Count ? TaiTheme.Success : TaiTheme.TextMuted;

                        cardTable.BadgeText = assignedCount + "/" + ribs.Count + " đã chọn ウラ";
                        cardTable.BadgeTone = assignedCount == ribs.Count ? ModernButtonTone.Success : ModernButtonTone.Warning;
                        calloutBanner.Invalidate();
                        grid.Invalidate();
                    }
                    catch (Exception ex) when (ex is COMException || ex is InvalidOperationException)
                    {
                        choose.Enabled = opposite.Enabled = reverse.Enabled = group.Enabled = next.Enabled = false;
                        hint.Text = "Không thể xem thanh " + rib.RibId + " trong Assembly.";
                        hint.ForeColor = TaiTheme.Danger;
                        calloutBanner.Invalidate();
                        Trace.WriteLine("[KADAI] Naming highlight: " + ex);
                    }
                }

                void SetSides(IEnumerable<DataGridViewRow> rows, Func<DataGridViewRow, KadaiUraSide> getSide)
                {
                    settingSides = true;
                    try
                    {
                        foreach (var row in rows) row.Cells[2].Value = getSide(row);
                    }
                    finally { settingSides = false; }
                    RefreshSharedNames();
                    validation.Text = "";
                    RefreshInspection(true);
                }

                refreshInspection = () => RefreshInspection(false);
                void FocusFace(bool flip)
                {
                    if (!(grid.CurrentRow?.Tag is KadaiProfile3D rib)) return;
                    try
                    {
                        var side = viewing == KadaiUraSide.Unset ? KadaiUraSide.First : viewing;
                        lookAt(rib, flip ? Opposite(side) : side);
                        RefreshInspection(false);
                    }
                    catch (Exception ex) when (ex is COMException || ex is InvalidOperationException)
                    {
                        validation.Text = ex.Message;
                        calloutBanner.Invalidate();
                    }
                }
                selectAll.Click += (s, e) => grid.SelectAllRibs();
                look.Click += (s, e) => FocusFace(false);
                opposite.Click += (s, e) => FocusFace(true);
                isolation.CheckedChanged += (s, e) => RefreshInspection(true);
                choose.Click += (s, e) =>
                {
                    RefreshInspection(false);
                    if (choose.Enabled)
                        SetSides(SelectedRibs(), row => visibleSides[((KadaiProfile3D)row.Tag).Direction]);
                };
                grid.CurrentCellChanged += (s, e) => RefreshInspection(true);
                grid.SelectionChanged += (s, e) => RefreshInspection(false);
                void AssignSelectedFace(object sender, EventArgs e)
                {
                    var rows = SelectedRibs();
                    if (rows.Length > 1 && ((ComboBox)sender).SelectedValue is KadaiUraSide side)
                        SetSides(rows, row => side);
                }

                grid.EditingControlShowing += (s, e) =>
                {
                    if (e.Control is ComboBox editor)
                    {
                        editor.SelectionChangeCommitted -= AssignSelectedFace;
                        editor.SelectionChangeCommitted += AssignSelectedFace;
                    }
                };
                grid.CurrentCellDirtyStateChanged += (s, e) =>
                {
                    if (grid.IsCurrentCellDirty && grid.CurrentCell is DataGridViewComboBoxCell)
                        grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
                };
                grid.CellValueChanged += (s, e) =>
                {
                    if (e.ColumnIndex == 1) grid.Invalidate();
                    if (!settingSides && e.ColumnIndex == 2) RefreshSharedNames();
                    if (!settingSides && e.ColumnIndex == 2)
                    {
                        validation.Text = "";
                        RefreshInspection(e.RowIndex == grid.CurrentCell?.RowIndex);
                    }
                };
                reverse.Click += (s, e) =>
                {
                    RefreshInspection(false);
                    if (reverse.Enabled)
                        SetSides(SelectedRibs(), row => Opposite((KadaiUraSide)row.Cells[2].Value));
                };
                group.Click += (s, e) =>
                {
                    RefreshInspection(false);
                    if (!group.Enabled) return;
                    var selected = (KadaiProfile3D)grid.CurrentRow.Tag;
                    var side = (KadaiUraSide)grid.CurrentRow.Cells[2].Value;
                    SetSides(grid.Rows.Cast<DataGridViewRow>().Where(row => ((KadaiProfile3D)row.Tag).Direction == selected.Direction), row => side);
                };
                Shown += (s, e) => RefreshInspection(true);
                cancel.Click += (s, e) => Close();
                longSeed.TextChanged += (s, e) => { SetSeries(longSeed.Text, KadaiRibDirection.Longitudinal); calloutBanner.Invalidate(); };
                crossSeed.TextChanged += (s, e) => { SetSeries(crossSeed.Text, KadaiRibDirection.Transverse); calloutBanner.Invalidate(); };
                next.Click += (s, e) =>
                {
                    try
                    {
                        KadaiApplyOptions.NumberedNames(longSeed.Text, ribs.Count(rib => rib.Direction == KadaiRibDirection.Longitudinal));
                        KadaiApplyOptions.NumberedNames(crossSeed.Text, ribs.Count(rib => rib.Direction == KadaiRibDirection.Transverse));
                        grid.EndEdit();
                        var names = grid.Rows.Cast<DataGridViewRow>().ToDictionary(row => ((KadaiProfile3D)row.Tag).RibId,
                            row => (Convert.ToString(row.Cells[1].Value) ?? "").Trim(), StringComparer.Ordinal);
                        KadaiApplyOptions.ValidateNames(names.Values);
                        var uraSides = grid.Rows.Cast<DataGridViewRow>().ToDictionary(row => ((KadaiProfile3D)row.Tag).RibId,
                            row => (KadaiUraSide)row.Cells[2].Value, StringComparer.Ordinal);
                        var missing = uraSides.FirstOrDefault(entry => entry.Value == KadaiUraSide.Unset).Key;
                        if (missing != null)
                            throw new InvalidOperationException("Chọn mặt ウラ cho thanh " + missing + ".");
                        Names = names;
                        UraSides = uraSides;
                        Close();
                    }
                    catch (InvalidOperationException ex)
                    {
                        validation.Text = ex.Message;
                        calloutBanner.Invalidate();
                    }
                };
            }

            private void ConfigureTableGrid(IReadOnlyList<KadaiProfile3D> ribs)
            {
                grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(245, 247, 250);
                grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(30, 41, 59);
                grid.ColumnHeadersDefaultCellStyle.Font = TaiTheme.SmallStrong;
                grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
                grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 0, 8, 0);
                grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(245, 247, 250);
                grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Color.FromArgb(30, 41, 59);

                grid.DefaultCellStyle.BackColor = TaiTheme.Surface;
                grid.DefaultCellStyle.ForeColor = TaiTheme.Text;
                grid.DefaultCellStyle.Font = TaiTheme.Body;
                grid.DefaultCellStyle.SelectionBackColor = TaiTheme.AccentSoft;
                grid.DefaultCellStyle.SelectionForeColor = TaiTheme.Text;
                grid.DefaultCellStyle.Padding = new Padding(8, 0, 8, 0);

                grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(249, 250, 252);
                grid.AlternatingRowsDefaultCellStyle.ForeColor = TaiTheme.Text;
                grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = TaiTheme.AccentSoft;
                grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = TaiTheme.Text;

                grid.RowTemplate.Height = 34;

                var colRib = new DataGridViewTextBoxColumn
                {
                    HeaderText = "Thanh / Hướng",
                    ReadOnly = true,
                    SortMode = DataGridViewColumnSortMode.NotSortable,
                    FillWeight = 34
                };
                colRib.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;

                var colName = new DataGridViewTextBoxColumn
                {
                    HeaderText = "Tên Part (Sửa trực tiếp)",
                    SortMode = DataGridViewColumnSortMode.NotSortable,
                    FillWeight = 40
                };
                colName.DefaultCellStyle.Font = TaiTheme.BodyStrong;

                var sides = new DataGridViewComboBoxColumn
                {
                    HeaderText = "Mặt ウラ (Mặt hồng)",
                    SortMode = DataGridViewColumnSortMode.NotSortable,
                    FlatStyle = FlatStyle.Flat,
                    DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
                    DataSource = new[]
                    {
                        new UraChoice("Chưa chọn", KadaiUraSide.Unset),
                        new UraChoice("Mặt 1 (ウラ)", KadaiUraSide.First),
                        new UraChoice("Mặt 2 (ウラ)", KadaiUraSide.Second)
                    },
                    DisplayMember = "Text",
                    ValueMember = "Side",
                    FillWeight = 34
                };

                grid.Columns.Add(colRib);
                grid.Columns.Add(colName);
                grid.Columns.Add(sides);

                foreach (var rib in ribs)
                    grid.Rows[grid.Rows.Add(rib.RibId, rib.RibId, KadaiUraSide.Unset)].Tag = rib;

                grid.CellPainting += PaintRibTableCell;
            }

            private void PaintRibTableCell(object sender, DataGridViewCellPaintingEventArgs e)
            {
                if (e.RowIndex < 0 || e.ColumnIndex != 0) return;
                e.PaintBackground(e.CellBounds, true);
                e.Paint(e.CellBounds, DataGridViewPaintParts.Border);

                var row = grid.Rows[e.RowIndex];
                var rib = row.Tag as KadaiProfile3D;
                string id = Convert.ToString(e.FormattedValue) ?? "";
                bool isLong = rib == null
                    ? id.StartsWith("L", StringComparison.OrdinalIgnoreCase)
                    : rib.Direction == KadaiRibDirection.Longitudinal;

                Color fill = isLong ? LongSoft : CrossSoft;
                Color border = isLong ? LongBorder : CrossBorder;
                Color text = isLong ? LongColor : CrossColor;
                string label = id + (isLong ? " · Dọc" : " · Ngang");

                int pillH = 22;
                int pillW = Math.Min(e.CellBounds.Width - 12, 108);
                Rectangle pill = new Rectangle(
                    e.CellBounds.X + (e.CellBounds.Width - pillW) / 2,
                    e.CellBounds.Y + (e.CellBounds.Height - pillH) / 2,
                    Math.Max(24, pillW),
                    pillH);

                GraphicsState state = e.Graphics.Save();
                try
                {
                    TaiTheme.Prepare(e.Graphics);
                    TaiTheme.FillRound(e.Graphics, pill, 11, fill, border);
                    TextRenderer.DrawText(e.Graphics, label, TaiTheme.SmallStrong, pill, text,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
                finally
                {
                    e.Graphics.Restore(state);
                }
                e.Handled = true;
            }

            private static Control CreateSeedField(string labelText, TextBox input, Color dotColor, bool isLeft)
            {
                var panel = new Panel
                {
                    Dock = DockStyle.Fill,
                    BackColor = Color.FromArgb(248, 250, 252),
                    Margin = isLeft ? new Padding(0, 0, 5, 0) : new Padding(5, 0, 0, 0),
                    Padding = new Padding(10, 6, 10, 6)
                };
                UIHelper.EnableDoubleBuffer(panel);

                var boxHost = new Panel
                {
                    Dock = DockStyle.Right,
                    Width = 90,
                    Padding = new Padding(0, 2, 0, 2),
                    BackColor = Color.Transparent
                };
                boxHost.Controls.Add(input);
                panel.Controls.Add(boxHost);

                panel.Paint += (s, e) =>
                {
                    TaiTheme.Prepare(e.Graphics);
                    bool focused = input.Focused;
                    TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, panel.Width - 1, panel.Height - 1), 6,
                        focused ? TaiTheme.AccentSoftHover : Color.FromArgb(248, 250, 252),
                        focused ? TaiTheme.Accent : TaiTheme.Border);
                    using (var b = new SolidBrush(dotColor))
                        e.Graphics.FillEllipse(b, 10, (panel.Height - 7) / 2, 7, 7);
                    int textLeft = 22;
                    int textWidth = Math.Max(10, panel.Width - boxHost.Width - textLeft - 10);
                    TextRenderer.DrawText(e.Graphics, labelText, TaiTheme.SmallStrong,
                        new Rectangle(textLeft, 0, textWidth, panel.Height), TaiTheme.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                };

                input.Enter += (s, e) => panel.Invalidate();
                input.Leave += (s, e) => panel.Invalidate();
                return panel;
            }

            private static KadaiUraSide Opposite(KadaiUraSide side)
            { return side == KadaiUraSide.First ? KadaiUraSide.Second : KadaiUraSide.First; }

            internal void RefreshInspectionState() { if (Visible) refreshInspection(); }

            private void SetSeries(string seed, KadaiRibDirection direction)
            {
                try
                {
                    var group = grid.Rows.Cast<DataGridViewRow>()
                        .Where(row => ((KadaiProfile3D)row.Tag).Direction == direction).ToArray();
                    var names = KadaiApplyOptions.NumberedNames(seed, group.Length);
                    for (int i = 0; i < group.Length; i++) group[i].Cells[1].Value = names[i];
                    validation.Text = "";
                }
                catch (InvalidOperationException ex) { validation.Text = ex.Message; }
            }
        }

        private void ResetPreview()
        {
            if (updatingPlacement || applying) return;
            layout = null;
            apply.Enabled = false;
            if (!CanPlace || UsesStationPoints) ClearPreview();
            UpdateStationControls();
            if (!CanPlace)
            {
                UpdateSelectionStatus();
                return;
            }
            SchedulePlacement();
        }

        private void SchedulePlacement()
        {
            placementTimer.Stop();
            if (!CanPlace || selectionPage != null || applying) return;
            status.Text = "Đang cập nhật bố trí 3D…";
            UpdatePreviewCardBadge();
            placementTimer.Start();
        }

        private void UpdatePlacement()
        {
            placementTimer.Stop();
            if (updatingPlacement || applying || selectionPage != null || !CanPlace) return;
            updatingPlacement = true;
            try
            {
                var result = backend.BuildPlacement(ReadRequest(false), source, baseDatum);
                backend.ShowPlacementPreview(source, result.Blanks);
                placementPlan = result.Plan;
                placementRibs = result.Blanks;
                if (selectedRib != null && placementRibs.Exists(rib => rib.RibId == selectedRib))
                    backend.SetHighlightedRib(selectedRib, KadaiUraSide.Unset);
                else
                    selectedRib = null;
                status.Text = "Bấm Kiểm tra 3D để xem rãnh và lỗ.";
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[KADAI] Bố trí 3D · " + ex);
                status.Text = ex.Message;
            }
            finally
            {
                updatingPlacement = false;
                UpdatePreviewCardBadge();
                map.Invalidate();
            }
        }

        private void SelectPreviewRib(object sender, MouseEventArgs e)
        {
            if (applying || updatingPlacement || placementPlan == null || e.Button != MouseButtons.Left) return;
            string nearest = null;
            float limit = 64;
            foreach (var line in ribHitLines)
            {
                float dx = line.B.X - line.A.X, dy = line.B.Y - line.A.Y;
                float lengthSquared = dx * dx + dy * dy;
                if (lengthSquared <= 0) continue;
                float x = e.X - line.A.X, y = e.Y - line.A.Y;
                float t = Math.Max(0, Math.Min(1, (x * dx + y * dy) / lengthSquared));
                float distanceSquared = (x - t * dx) * (x - t * dx) + (y - t * dy) * (y - t * dy);
                if (distanceSquared >= limit) continue;
                limit = distanceSquared;
                nearest = line.Id;
            }
            try
            {
                backend.SetHighlightedRib(nearest, KadaiUraSide.Unset);
                selectedRib = nearest;
                if (nearest != null) status.Text = "Đang xem thanh " + nearest + " trong vùng 3D.";
                map.Invalidate();
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidOperationException) { status.Text = ex.Message; }
        }

        private void ClearPreview()
        {
            placementTimer.Stop();
            placementPlan = null;
            placementRibs = null;
            selectedRib = null;
            ribHitLines.Clear();
            backend.ClearTemporaryPreview(null);
            layout = null;
            apply.Enabled = false;
            UpdatePreviewCardBadge();
            map.Invalidate();
        }

        private void CheckSourceLifecycle()
        {
            partOptions?.RefreshInspectionState();
            if (applying || updatingPlacement || selectionPage != null) return;
            try
            {
                if (source != null && !backend.IsSourceCurrent(source))
                {
                    source = null; baseDatum = null; stationPoints = null;
                    ResetPreview();
                }
                else if (baseDatum != null && !backend.IsSourceCurrent(baseDatum.Source))
                {
                    baseDatum = null;
                    stationPoints = null;
                    ResetPreview();
                }
            }
            catch (COMException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                selectionPage?.Dismiss();
                selectionPage = null;
                referenceNames.Dispose();
                lifecycle.Stop();
                lifecycle.Dispose();
                placementTimer.Dispose();
                partOptions?.Close();
                backend.Dispose();
            }
            base.Dispose(disposing);
        }

        private void DrawLayout(object sender, PaintEventArgs e)
        {
            ribHitLines.Clear();
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);
            Rectangle client = map.ClientRectangle;
            if (client.Width <= 4 || client.Height <= 4) return;

            // Background & frame
            Color canvasBg = Color.FromArgb(248, 250, 252);
            g.Clear(TaiTheme.Surface);
            TaiTheme.FillRound(g, new Rectangle(0, 0, client.Width - 1, client.Height - 1), 6, canvasBg, TaiTheme.Border);

            // Subtle technical grid lines
            using (var gridPen = new Pen(Color.FromArgb(238, 242, 246), 1f))
            {
                const int step = 24;
                for (int x = step; x < client.Width - 2; x += step)
                    g.DrawLine(gridPen, x, 2, x, client.Height - 3);
                for (int y = step; y < client.Height - 2; y += step)
                    g.DrawLine(gridPen, 2, y, client.Width - 3, y);
            }

            var plan = placementPlan;
            if (plan == null)
            {
                TextRenderer.DrawText(g, "Chưa có bố trí", TaiTheme.Small, client, TaiTheme.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                return;
            }

            var settings = plan.Settings;
            int u = KadaiPreviewBackend.UAxis(settings.HeightAxis), v = KadaiPreviewBackend.VAxis(settings.HeightAxis);

            const int legendBarHeight = 26;
            Rectangle plotArea = new Rectangle(
                client.X + 36,
                client.Y + 12,
                Math.Max(10, client.Width - 72),
                Math.Max(10, client.Height - legendBarHeight - 20));

            var box = FitPreviewBounds(plotArea, settings.LengthXmm, settings.LengthZmm);
            if (box.IsEmpty) return;

            double pixelsPerMm = box.Width / settings.LengthXmm;
            PointF Project(double[] p) => new PointF(
                box.Left + (float)((p[u] * 1000 - settings.OriginUmm) * pixelsPerMm),
                box.Bottom - (float)((p[v] * 1000 - settings.OriginVmm) * pixelsPerMm));

            // Base plate card
            using (var baseFill = new SolidBrush(Color.White))
            using (var border = new Pen(Color.FromArgb(148, 163, 184), 1.5f))
            {
                g.FillRectangle(baseFill, box.X, box.Y, box.Width, box.Height);
                g.DrawRectangle(border, box.X, box.Y, box.Width, box.Height);
            }

            // Draw Longitudinal & Transverse Ribs
            using (var longitudinal = new Pen(LongColor, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var transverse = new Pen(CrossColor, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var labelFont = new Font("Segoe UI", 7.5f, FontStyle.Bold))
            {
                var longLines = new List<(PointF A, PointF B, string Id)>();
                var crossLines = new List<(PointF A, PointF B, string Id)>();

                using (var selected = new Pen(Color.DeepPink, 4f))
                foreach (var rib in placementRibs)
                {
                    PointF p1 = Project(rib.PointsWorldMeters[0]);
                    PointF p2 = Project(rib.PointsWorldMeters[rib.PointsWorldMeters.Count - 2]);
                    bool isLong = rib.Direction == KadaiRibDirection.Longitudinal;
                    g.DrawLine(rib.RibId == selectedRib ? selected : isLong ? longitudinal : transverse, p1, p2);
                    ribHitLines.Add((p1, p2, rib.RibId));
                    if (isLong) longLines.Add((p1, p2, rib.RibId));
                    else crossLines.Add((p1, p2, rib.RibId));
                }

                // Draw intersection nodes
                using (var nodeFill = new SolidBrush(Color.White))
                using (var nodePen = new Pen(TaiTheme.Text, 1.2f))
                {
                    foreach (var l in longLines)
                    {
                        foreach (var c in crossLines)
                        {
                            if (TryIntersectSegments(l.A, l.B, c.A, c.B, out PointF pt))
                            {
                                g.FillEllipse(nodeFill, pt.X - 2.5f, pt.Y - 2.5f, 5f, 5f);
                                g.DrawEllipse(nodePen, pt.X - 2.5f, pt.Y - 2.5f, 5f, 5f);
                            }
                        }
                    }
                }

                // Draw compact rib labels when spacing permits
                if (longLines.Count <= 12 && box.Width / Math.Max(1, longLines.Count) >= 35)
                {
                    for (int i = 0; i < longLines.Count; i++)
                    {
                        PointF topPt = longLines[i].A.Y < longLines[i].B.Y ? longLines[i].A : longLines[i].B;
                        string tag = longLines[i].Id;
                        TextRenderer.DrawText(g, tag, labelFont,
                            new Rectangle((int)topPt.X - 18, (int)box.Top - 15, 36, 13), LongColor,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    }
                }
                if (crossLines.Count <= 12 && box.Height / Math.Max(1, crossLines.Count) >= 13)
                {
                    for (int i = 0; i < crossLines.Count; i++)
                    {
                        PointF leftPt = crossLines[i].A.X < crossLines[i].B.X ? crossLines[i].A : crossLines[i].B;
                        string tag = crossLines[i].Id;
                        TextRenderer.DrawText(g, tag, labelFont,
                            new Rectangle((int)box.Left - 36, (int)leftPt.Y - 7, 34, 14), CrossColor,
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    }
                }
            }

            // Bottom legend bar inside map
            Rectangle footerBar = new Rectangle(1, client.Height - legendBarHeight - 1, client.Width - 2, legendBarHeight);
            using (var barBrush = new SolidBrush(Color.FromArgb(241, 245, 249)))
            using (var barLine = new Pen(TaiTheme.Border, 1f))
            {
                g.FillRectangle(barBrush, footerBar);
                g.DrawLine(barLine, footerBar.Left, footerBar.Top, footerBar.Right, footerBar.Top);
            }

            int lx = 10;
            int ly = footerBar.Top + (footerBar.Height - 8) / 2;
            using (var bL = new SolidBrush(LongColor))
                g.FillEllipse(bL, lx, ly, 8, 8);
            string txtL = "Dọc";
            TextRenderer.DrawText(g, txtL, TaiTheme.SmallStrong, new Rectangle(lx + 11, footerBar.Top, 80, footerBar.Height), LongColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);

            int cx = lx + 82;
            using (var bC = new SolidBrush(CrossColor))
                g.FillEllipse(bC, cx, ly, 8, 8);
            string txtC = "Ngang";
            TextRenderer.DrawText(g, txtC, TaiTheme.SmallStrong, new Rectangle(cx + 11, footerBar.Top, 95, footerBar.Height), CrossColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        private static bool TryIntersectSegments(PointF a1, PointF a2, PointF b1, PointF b2, out PointF intersection)
        {
            intersection = PointF.Empty;
            float dax = a2.X - a1.X, day = a2.Y - a1.Y;
            float dbx = b2.X - b1.X, dby = b2.Y - b1.Y;
            float denom = dax * dby - day * dbx;
            if (Math.Abs(denom) < 1e-4f) return false;
            float s = ((b1.X - a1.X) * dby - (b1.Y - a1.Y) * dbx) / denom;
            float t = ((b1.X - a1.X) * day - (b1.Y - a1.Y) * dax) / denom;
            if (s < -0.01f || s > 1.01f || t < -0.01f || t > 1.01f) return false;
            intersection = new PointF(a1.X + s * dax, a1.Y + s * day);
            return true;
        }

        private static RectangleF FitPreviewBounds(Rectangle client, double widthMm, double heightMm)
        {
            const int horizontalPadding = 12, verticalPadding = 10;
            if (!(widthMm > 0) || !(heightMm > 0)) return RectangleF.Empty;
            double pixelsPerMm = Math.Min((client.Width - 2 * horizontalPadding) / widthMm,
                (client.Height - 2 * verticalPadding) / heightMm);
            if (pixelsPerMm <= 0) return RectangleF.Empty;

            float width = (float)(widthMm * pixelsPerMm);
            float height = (float)(heightMm * pixelsPerMm);
            return new RectangleF(client.Left + (client.Width - width) / 2,
                client.Top + (client.Height - height) / 2, width, height);
        }

        private static string SourceName(KadaiPanelSource face) => face == null ? "Chưa chọn"
            : string.Join(System.Environment.NewLine, face.Faces.Select(item => item.FaceName));

        private static Label FaceLabel() => new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            UseMnemonic = false,
            TextAlign = ContentAlignment.MiddleLeft,
            MinimumSize = new Size(0, 24),
            BackColor = Color.Transparent,
            Font = TaiTheme.Small,
            ForeColor = TaiTheme.TextMuted
        };

        private static Label Caption(string text, bool strong = false) => new Label
        {
            Text = text,
            AutoSize = false,
            UseMnemonic = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = strong ? TaiTheme.SmallStrong : TaiTheme.Small,
            ForeColor = strong ? TaiTheme.Text : TaiTheme.TextMuted,
            BackColor = Color.Transparent,
            Margin = Padding.Empty
        };

        private static NumericUpDown Number(decimal min, decimal max, decimal value, int digits) =>
            new NumericUpDown
            {
                Minimum = min,
                Maximum = max,
                Value = value,
                DecimalPlaces = digits,
                Increment = digits == 0 ? 1 : 1m,
                Dock = DockStyle.Fill,
                ThousandsSeparator = true,
                Font = TaiTheme.BodyStrong,
                ForeColor = TaiTheme.Text,
                BackColor = TaiTheme.Surface,
                TextAlign = HorizontalAlignment.Right
            };
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class KadaiSelectionPage : NativeCommandPropertyManagerPage
    {
        private const int PanelBoxId = 11, BaseBoxId = 21;
        private const int PanelMark = 1, BaseMark = 2;
        private readonly KadaiPreviewBackend backend;
        private readonly KadaiPanelSource previousPanel;
        private readonly KadaiBaseDatum previousBase;
        private readonly Action<KadaiPanelSource, KadaiBaseDatum> accept;
        private PropertyManagerPageSelectionbox panelBox, baseBox;

        internal KadaiSelectionPage(ISldWorks app, KadaiPreviewBackend backend, KadaiPanelSource previousPanel,
            KadaiBaseDatum previousBase, Action<KadaiPanelSource, KadaiBaseDatum> accept,
            Action<NativeCommandPropertyManagerPage> closed)
            : base(app, "Kadai · Chọn mặt tham chiếu", closed)
        {
            this.backend = backend;
            this.previousPanel = previousPanel;
            this.previousBase = previousBase;
            this.accept = accept;
        }

        protected override bool UsesSelectionBoxes => true;
        protected override IEnumerable<Pick> PrepareInitialSelections(List<Pick> picks) => Array.Empty<Pick>();
        protected override bool Supports(int type) =>
            type == (int)swDocumentTypes_e.swDocASSEMBLY || type == (int)swDocumentTypes_e.swDocPART;

        protected override void BuildControls()
        {
            var panelGroup = Group(10, "Mặt panel");
            panelBox = Selection(panelGroup, PanelBoxId, "Mặt panel", PanelMark, swSelectType_e.swSelFACES);
            panelBox.SingleEntityOnly = false;
            panelBox.AllowSelectInMultipleBoxes = false;
            panelBox.Height = 100;

            var baseGroup = Group(20, "Mặt đế (1 mặt phẳng)");
            baseBox = Selection(baseGroup, BaseBoxId, "Mặt đế", BaseMark, swSelectType_e.swSelFACES);
            baseBox.AllowSelectInMultipleBoxes = false;
        }

        protected override void OnShown()
        {
            panelBox.SetSelectionFocus();
            if (previousPanel == null || !backend.IsSourceCurrent(previousPanel)) return;
            foreach (var face in previousPanel.Faces)
                RestoreFace(face, PanelMark);
            baseBox.SetSelectionFocus();
            if (previousBase != null && backend.IsSourceCurrent(previousBase.Source))
                RestoreFace(previousBase.Source, BaseMark);
        }

        private void RestoreFace(KadaiPanelSource source, int mark)
        {
            var data = Manager.CreateSelectData();
            data.Mark = mark;
            backend.ResolveSelectionEntity(source)?.Select4(true, data);
        }

        public override bool OnSubmitSelection(int id, object item, int type, ref string text)
        {
            if (Closing || type != (int)swSelectType_e.swSelFACES || !(item is Face2 face))
                return false;
            try
            {
                if (id == BaseBoxId && !((Surface)face.GetSurface()).IsPlane())
                {
                    ShowSelectionMessage("Chọn mặt phẳng rộng của tấm đế, nơi gân tựa.");
                    return false;
                }
                text = backend.DescribeSelection(Model, face);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is COMException)
            {
                Trace.WriteLine("[KADAI] Selection · " + ex);
                ShowSelectionMessage(ex.Message);
                return false;
            }
        }

        private void ShowSelectionMessage(string text) =>
            Page.SetMessage2(text, (int)swPropertyManagerPageMessageVisibility.swMessageBoxVisible, "Kadai");

        protected override bool Validate(out string message)
        {
            if (Count(PanelMark) == 0)
            {
                message = "Bấm lần lượt các mặt cần lấy giao tuyến trong ô Mặt panel.";
                return false;
            }
            if (Count(BaseMark) == 0)
            {
                message = "Bấm ô Mặt đế rồi chọn mặt phẳng rộng nơi các thanh gân tựa.";
                return false;
            }
            try
            {
                ReadReferences();
                message = $"Đã chọn {Count(PanelMark)} mặt panel và 1 mặt đế. Bấm dấu tích để xác nhận.";
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is COMException)
            {
                Trace.WriteLine("[KADAI] References · " + ex);
                message = ex.Message;
                return false;
            }
        }

        private (KadaiPanelSource Panel, KadaiBaseDatum Base) ReadReferences()
        {
            var panel = backend.CaptureMarkedPanel(Model, PanelMark);
            return (panel, backend.CaptureMarkedBase(panel, BaseMark));
        }

        protected override Action CaptureAccepted()
        {
            var references = ReadReferences();
            return () => accept(references.Panel, references.Base);
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class KadaiStationSelectionPage : NativeCommandPropertyManagerPage
    {
        private const int FirstMark = 4, LastMark = 8;
        private readonly KadaiPreviewBackend backend;
        private readonly KadaiPanelSource panel;
        private readonly KadaiBaseDatum datum;
        private readonly KadaiRibDirection direction;
        private readonly double thicknessMm;
        private readonly KadaiStationPoints previous;
        private readonly Action<KadaiStationPoints> accept;
        private PropertyManagerPageSelectionbox firstBox, lastBox;

        internal KadaiStationSelectionPage(ISldWorks app, KadaiPreviewBackend backend, KadaiPanelSource panel,
            KadaiBaseDatum datum, KadaiRibDirection direction, double thicknessMm, KadaiStationPoints previous,
            Action<KadaiStationPoints> accept, Action<NativeCommandPropertyManagerPage> closed)
            : base(app, "Kadai · Chọn điểm chia pitch", closed)
        {
            this.backend = backend;
            this.panel = panel;
            this.datum = datum;
            this.direction = direction;
            this.thicknessMm = thicknessMm;
            this.previous = previous;
            this.accept = accept;
        }

        protected override bool UsesSelectionBoxes => true;
        protected override IEnumerable<Pick> PrepareInitialSelections(List<Pick> picks) => Array.Empty<Pick>();
        protected override bool Supports(int type) =>
            type == (int)swDocumentTypes_e.swDocASSEMBLY || type == (int)swDocumentTypes_e.swDocPART;

        protected override void BuildControls()
        {
            var first = Group(10, "Điểm đầu");
            var last = Group(20, "Điểm cuối");
            firstBox = Selection(first, 11, "Điểm đầu", FirstMark, swSelectType_e.swSelVERTICES, swSelectType_e.swSelFACES);
            lastBox = Selection(last, 21, "Điểm cuối", LastMark, swSelectType_e.swSelVERTICES, swSelectType_e.swSelFACES);
            firstBox.AllowSelectInMultipleBoxes = true;
            lastBox.AllowSelectInMultipleBoxes = true;
        }

        protected override void OnShown()
        {
            firstBox.SetSelectionFocus();
            if (previous == null || !backend.IsSourceCurrent(panel)) return;
            RestorePoint(previous.First, FirstMark);
            lastBox.SetSelectionFocus();
            RestorePoint(previous.Last, LastMark);
        }

        private void RestorePoint(KadaiStationPoint point, int mark)
        {
            var entity = Model.Extension.GetObjectByPersistReference3(point.SelectionReference, out int error) as Entity;
            if (entity == null || error != 0) return;
            var data = Manager.CreateSelectData();
            data.Mark = mark;
            data.X = point.DocumentPointMeters[0];
            data.Y = point.DocumentPointMeters[1];
            data.Z = point.DocumentPointMeters[2];
            entity.Select4(true, data);
        }

        public override bool OnSubmitSelection(int id, object item, int type, ref string text) =>
            !Closing && (item is Vertex || item is Face2);

        protected override bool Validate(out string message)
        {
            if (Count(FirstMark) == 0 || Count(LastMark) == 0)
            {
                message = "Bấm vào mặt panel hoặc chọn hai đỉnh ở mép tấm.";
                return false;
            }
            try
            {
                ReadPoints();
                message = "Đã chọn hai điểm. Bấm dấu tích để chia đều pitch.";
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is COMException)
            {
                message = ex.Message;
                return false;
            }
        }

        private KadaiStationPoints ReadPoints()
        {
            if (!backend.IsSourceCurrent(panel) || !backend.IsSourceCurrent(datum.Source))
                throw new InvalidOperationException("Panel hoặc đế đã thay đổi. Chọn lại mặt tham chiếu.");
            var points = new KadaiStationPoints(ReadPoint(FirstMark, "Điểm đầu"), ReadPoint(LastMark, "Điểm cuối"));
            KadaiPreviewBackend.ProjectPanelStations(panel, datum, direction, points, thicknessMm);
            return points;
        }

        private KadaiStationPoint ReadPoint(int mark, string label)
        {
            try { return backend.CaptureStationPoint(panel, mark); }
            catch (InvalidOperationException ex) { throw new InvalidOperationException(label + " · " + ex.Message, ex); }
        }

        protected override Action CaptureAccepted()
        {
            var points = ReadPoints();
            return () => accept(points);
        }
    }
}
