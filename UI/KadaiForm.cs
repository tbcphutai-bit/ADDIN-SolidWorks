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
        private readonly RadioButton interlocking = new RadioButton { Text = "Đan xuyên suốt", Checked = true, AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
        private readonly RadioButton independentBraces = new RadioButton { Text = "Gân độc lập", AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
        private readonly NumericUpDown webCount = Number(2, 100, 9, 0);
        private readonly NumericUpDown braceStart = Number(0, 99999, 12, 1);
        private readonly NumericUpDown braceEnd = Number(0, 99999, 12, 1);
        private readonly Label braceSummary = Caption("", true);
        private readonly Label bracePitch = Caption("Chia pitch theo đường dẫn 3D", true);
        private Panel bracePitchHost;
        private Action refreshFeet;
        private readonly CheckBox secondBrace = new CheckBox { Text = "Gân thứ hai", Checked = true, AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
        private readonly CheckBox flipBraceEdge = new CheckBox { Text = "Đổi mép đo", AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
        private readonly NumericUpDown braceLength = Number(.1m, 9999, 100, 2);
        private readonly NumericUpDown braceOffset = Number(.1m, 9999, 35, 2);
        private readonly NumericUpDown braceHeight = Number(.1m, 9999, 200, 2);
        private readonly NumericUpDown lastBraceHeight = Number(.1m, 9999, 350, 2);
        private readonly NumericUpDown secondOffset = Number(.1m, 9999, 99.75m, 2);
        private readonly NumericUpDown secondHeight = Number(.1m, 9999, 90, 2);
        private readonly NumericUpDown lastSecondHeight = Number(.1m, 9999, 150, 2);
        private readonly TabPage bracePage = new TabPage("Gân") { BackColor = TaiTheme.Surface, UseVisualStyleBackColor = false, Padding = new Padding(2, 8, 2, 2) };
        private TabControl parameterTabs;
        private TabPage holePage, tubePage, fabPage;
        private Control interlockingInputs, braceInputs;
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
            DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Chia pitch tấm bám panel",
            Font = TaiTheme.Body, ForeColor = TaiTheme.Text, FlatStyle = FlatStyle.Standard, Margin = Padding.Empty
        };
        private readonly ModernButton chooseStations = new ModernButton
        {
            Dock = DockStyle.Fill, Kind = ModernButtonKind.Standard, Icon = TaiIcon.Measure,
            Tone = ModernButtonTone.Accent, Margin = new Padding(0, 1, 8, 1)
        };
        private Control marginInputs, pointInputs;
        private Panel stationSummaryHost;
        private readonly ModernButton chooseGuide = new ModernButton
        {
            Text = "Chọn đường…", Dock = DockStyle.Fill, Kind = ModernButtonKind.Standard,
            Tone = ModernButtonTone.Accent, Icon = TaiIcon.Spline, Margin = new Padding(6, 1, 0, 1)
        };
        private readonly ColumnStyle guideColumn = new ColumnStyle(SizeType.Absolute, 0);
        private Label stationSummary;
        private Panel directionDotHost;
        private readonly ComboBox panelDirection = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill,
            Font = TaiTheme.Body,
            ForeColor = TaiTheme.Text,
            FlatStyle = FlatStyle.Standard,
            Margin = Padding.Empty
        };

        private readonly ModernButton capture = new ModernButton
        {
            Text = "Chọn mặt…",
            Kind = ModernButtonKind.Subtle,
            Icon = TaiIcon.Cube,
            Tone = ModernButtonTone.Accent,
            Size = new Size(106, 24),
            TabStop = true
        };

        private readonly ToolTip referenceNames = new ToolTip();
        private readonly Label panelName = FaceLabel();
        private readonly Label baseName = FaceLabel();
        private readonly Panel headerBand = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
        private readonly Panel panelBadgeHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(24, 3, 10, 3) };
        private readonly Panel baseBadgeHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(24, 2, 10, 2) };

        private readonly ModernCard cardSelection = new ModernCard
        {
            Text = "1. Tham chiếu",
            HeaderStyle = ModernCardHeaderStyle.DarkNavy,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(10, 40, 10, 8)
        };

        private readonly ModernCard cardParams = new ModernCard
        {
            Text = "2. Thông số thiết kế",
            HeaderStyle = ModernCardHeaderStyle.DarkNavy,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(10, 36, 10, 8)
        };

        private readonly ModernCard cardPreview = new ModernCard
        {
            Text = "3. Bố trí 2D & Trạng thái",
            HeaderStyle = ModernCardHeaderStyle.DarkNavy,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(10, 40, 10, 8)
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
        private KadaiGuidePath guidePath;
        private double[][] guideDisplay;
        private bool UsesStationPoints => !UsesBraces && stationMode.SelectedIndex == 1;
        private bool UsesGuide => UsesBraces || stationMode.SelectedIndex == 2;
        private bool UsesBraces => independentBraces.Checked;
        private bool CanPlace => source != null && baseDatum != null && (!UsesStationPoints || stationPoints != null)
            && (!UsesGuide || guidePath != null);
        private KadaiRibDirection SelectedPanelDirection => panelDirection.SelectedIndex == 0
            ? KadaiRibDirection.Longitudinal : KadaiRibDirection.Transverse;
        private double PanelThicknessMm => SelectedPanelDirection == KadaiRibDirection.Longitudinal ? longThicknessMm : crossThicknessMm;
        private bool applying;
        internal bool IsApplying => applying || updatingPlacement;
        private PartNamesDialog partOptions;
        private StatusTone currentStatusTone = StatusTone.Neutral;
        private string headerStepBadge = "1/3 · Chọn mặt";
        private bool orientationUiEnabled = true;
        private bool fabricationUiActive;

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
            int targetWidth = 600;
            int targetHeight = Math.Min(820, Math.Max(660, workArea.Height - 48));
            ClientSize = new Size(targetWidth, targetHeight);
            MinimumSize = new Size(570, Math.Min(660, workArea.Height - 40));
            StartPosition = FormStartPosition.Manual;
            Location = new Point(
                Math.Max(workArea.Left, workArea.Right - Width - 10),
                Math.Max(workArea.Top + 12, workArea.Top + (workArea.Height - Height) / 2));

            UIHelper.EnableDoubleBuffer(headerBand);
            UIHelper.EnableDoubleBuffer(map);
            UIHelper.EnableDoubleBuffer(statusBanner);
            UIHelper.EnableDoubleBuffer(panelBadgeHost);
            UIHelper.EnableDoubleBuffer(baseBadgeHost);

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
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

            // 1. Top Brand & Step Header Band
            headerBand.Paint += PaintFormHeader;
            headerBand.Resize += (s, e) => headerBand.Invalidate();
            root.Controls.Add(headerBand, 0, 0);

            // 2. Main Body Container (3 DarkNavy ModernCards)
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
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 136));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 334));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            BuildSelectionCard();
            BuildParametersCard();
            BuildPreviewCard();

            body.Controls.Add(cardSelection, 0, 0);
            body.Controls.Add(cardParams, 0, 1);
            body.Controls.Add(cardPreview, 0, 2);
            root.Controls.Add(body, 0, 1);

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
            root.Controls.Add(footer, 0, 2);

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
            map.MouseMove += (s, e) =>
            {
                if (placementPlan == null || ribHitLines.Count == 0) { map.Cursor = Cursors.Default; return; }
                bool hit = false;
                foreach (var line in ribHitLines)
                {
                    float dx = line.B.X - line.A.X, dy = line.B.Y - line.A.Y;
                    float lenSq = dx * dx + dy * dy;
                    if (lenSq <= 0) continue;
                    float t = Math.Max(0, Math.Min(1, ((e.X - line.A.X) * dx + (e.Y - line.A.Y) * dy) / lenSq));
                    float ex = e.X - line.A.X - t * dx, ey = e.Y - line.A.Y - t * dy;
                    if (ex * ex + ey * ey < 64) { hit = true; break; }
                }
                map.Cursor = hit ? Cursors.Hand : Cursors.Default;
            };
            map.MouseLeave += (s, e) => map.Cursor = Cursors.Default;
            map.Paint += DrawLayout;
            map.Resize += (s, e) => map.Invalidate();

            foreach (var input in new[] { countL, countC, startClearance, endClearance, fixedHeight, jointHeight, webCount, braceStart, braceEnd })
                WatchNumber(input);
            panelDirection.SelectedIndexChanged += (s, e) =>
            {
                directionDotHost?.Invalidate();
                ResetPreview();
            };

            status.TextChanged += (s, e) =>
            {
                RefreshStatusToneFromText();
                statusBanner.Invalidate();
            };

            UpdateParameterCardBadge();
            UpdateSelectionStatus();
            lifecycle.Tick += (s, e) => CheckSourceLifecycle();
            lifecycle.Start();
        }

        private void BuildSelectionCard()
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 54));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

            panelBadgeHost.Controls.Add(panelName);
            panelBadgeHost.Margin = new Padding(0, 0, 0, 4);
            panelBadgeHost.Paint += (s, e) => PaintSelectionBadge(e.Graphics, panelBadgeHost, source != null, source == null ? 0 : source.Faces.Count());
            baseBadgeHost.Controls.Add(baseName);
            baseBadgeHost.Margin = Padding.Empty;
            baseBadgeHost.Paint += (s, e) => PaintSelectionBadge(e.Graphics, baseBadgeHost, baseDatum != null, 0);

            grid.Controls.Add(Caption("Panel", true), 0, 0);
            grid.Controls.Add(panelBadgeHost, 1, 0);
            grid.Controls.Add(Caption("Đế", true), 0, 1);
            grid.Controls.Add(baseBadgeHost, 1, 1);

            capture.Dock = DockStyle.None;
            capture.Top = TaiTheme.Px(cardSelection, 5);
            capture.Size = new Size(TaiTheme.Px(cardSelection, 108), TaiTheme.Px(cardSelection, 24));
            void PositionCapture()
            {
                capture.Top = TaiTheme.Px(cardSelection, 5);
                capture.Left = Math.Max(10, cardSelection.ClientSize.Width - capture.Width - TaiTheme.Px(cardSelection, 10));
            }
            cardSelection.Resize += (s, e) => PositionCapture();
            cardSelection.HandleCreated += (s, e) => PositionCapture();
            cardSelection.Controls.Add(grid);
            cardSelection.Controls.Add(capture);
            capture.BringToFront();
            PositionCapture();
        }

        private void BuildParametersCard()
        {
            panelDirection.Items.AddRange(new object[] { "Dọc (xanh)", "Ngang (cam)" });
            panelDirection.SelectedIndex = 0;
            TaiComboFrame.Attach(panelDirection);
            TaiComboFrame.Attach(stationMode);

            var layoutGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            layoutGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layoutGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            layoutGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layoutGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Row 0: Layout mode segmented pill toggle
            var choice = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = TaiTheme.Surface, Margin = new Padding(0, 0, 0, 4) };
            choice.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            choice.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            choice.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            choice.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            choice.Controls.Add(Caption("Kiểu bố trí", true), 0, 0);
            choice.Controls.Add(CreateModePill(interlocking, true), 1, 0);
            choice.Controls.Add(CreateModePill(independentBraces, false), 2, 0);
            referenceNames.SetToolTip(independentBraces, "Gân ngắn tỳ vào từng tấm, chia pitch theo đường dẫn 3D. Gân cuối quay vào trong.");
            referenceNames.SetToolTip(interlocking, "Hai dãy tấm đan qua nhau bằng rãnh cắt.");
            bool syncingMode = false;
            interlocking.CheckedChanged += (s, e) =>
            {
                if (syncingMode || !interlocking.Checked) return;
                syncingMode = true;
                try { independentBraces.Checked = false; }
                finally { syncingMode = false; }
                ResetPreview();
            };
            independentBraces.CheckedChanged += (s, e) =>
            {
                if (syncingMode || !independentBraces.Checked) return;
                syncingMode = true;
                try { interlocking.Checked = false; }
                finally { syncingMode = false; }
                ResetPreview();
            };
            layoutGrid.Controls.Add(choice, 0, 0);

            // Row 1: Panel rib direction + live color dot + optional 3D guide button
            var directionRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = TaiTheme.Surface, Margin = new Padding(0, 0, 0, 4) };
            directionRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            directionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            directionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 20));
            directionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            directionRow.ColumnStyles.Add(guideColumn);
            directionRow.Controls.Add(Caption("Tấm bám panel", true), 0, 0);

            directionDotHost = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            UIHelper.EnableDoubleBuffer(directionDotHost);
            directionDotHost.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.Surface);
                bool isLong = panelDirection.SelectedIndex == 0;
                using (var b = new SolidBrush(isLong ? LongColor : CrossColor))
                    e.Graphics.FillEllipse(b, 4, (directionDotHost.Height - 10) / 2, 10, 10);
            };
            directionRow.Controls.Add(directionDotHost, 1, 0);
            var dirWrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Padding = new Padding(0, 1, 0, 1), Margin = Padding.Empty };
            dirWrap.Controls.Add(panelDirection);
            directionRow.Controls.Add(dirWrap, 2, 0);
            directionRow.Controls.Add(chooseGuide, 3, 0);
            chooseGuide.Click += (s, e) =>
            {
                if (source == null || baseDatum == null || !UsesGuide) return;
                OpenReferenceSelector(() => new KadaiGuideSelectionPage(app, backend, source, baseDatum,
                    path =>
                    {
                        guideDisplay = path.DisplayPoints;
                        guidePath = path;
                        source.DocumentTransient.ClearSelection2(true);
                        ClearPreview();
                        UpdateSelectionStatus();
                        SchedulePlacement();
                    }, SelectionPageClosed));
            };
            layoutGrid.Controls.Add(directionRow, 0, 1);

            TableLayoutPanel FourRows()
            {
                var grid = new TableLayoutPanel { Dock = DockStyle.Top, Height = 156, ColumnCount = 1, RowCount = 4, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
                return grid;
            }

            Control PadRow(Control content, int top = 2, int bottom = 2)
            {
                var wrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty, Padding = new Padding(0, top, 0, bottom) };
                wrap.Controls.Add(content);
                return wrap;
            }

            // Interlocking inputs
            var gridInputs = FourRows();
            gridInputs.Controls.Add(PadRow(KadaiUi.CreatePair(
                CreateParamCell("Số tấm dọc", countL, LongColor, true),
                CreateParamCell("Số tấm ngang", countC, CrossColor, false))), 0, 0);
            gridInputs.Controls.Add(PadRow(BuildStationModeRow(), 2, 2), 0, 1);
            gridInputs.Controls.Add(PadRow(BuildStationInputs(KadaiUi.CreatePair(
                CreateParamCell("Chừa đầu (mm)", startClearance, Color.Empty, true),
                CreateParamCell("Chừa cuối (mm)", endClearance, Color.Empty, false)))), 0, 2);
            gridInputs.Controls.Add(PadRow(KadaiUi.CreatePair(
                CreateParamCell("Cao thanh (mm)", fixedHeight, Color.Empty, true),
                CreateParamCell("Cao rãnh (mm)", jointHeight, Color.Empty, false))), 0, 3);
            interlockingInputs = gridInputs;

            // Independent brace inputs
            var braceSummaryCard = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = new Padding(4, 0, 0, 0), Padding = new Padding(10, 0, 10, 0) };
            UIHelper.EnableDoubleBuffer(braceSummaryCard);
            braceSummary.TextAlign = ContentAlignment.MiddleCenter;
            braceSummary.ForeColor = TaiTheme.Accent;
            braceSummary.AutoEllipsis = true;
            braceSummaryCard.Controls.Add(braceSummary);
            braceSummaryCard.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.Surface);
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, braceSummaryCard.Width - 1, braceSummaryCard.Height - 1), 6,
                    TaiTheme.AccentSoft, TaiTheme.AccentBorder);
            };

            bracePitchHost = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty, Padding = new Padding(30, 0, 10, 0) };
            UIHelper.EnableDoubleBuffer(bracePitchHost);
            bracePitch.ForeColor = Color.FromArgb(67, 56, 202);
            bracePitch.AutoEllipsis = true;
            bracePitchHost.Controls.Add(bracePitch);
            bracePitchHost.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.Surface);
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, bracePitchHost.Width - 1, bracePitchHost.Height - 1), 6,
                    Color.FromArgb(238, 242, 255), Color.FromArgb(199, 210, 254));
                TaiIcons.Draw(e.Graphics, TaiIcon.Spline, new Rectangle(10, (bracePitchHost.Height - 14) / 2, 14, 14), Color.FromArgb(67, 56, 202));
            };

            var stiffeners = FourRows();
            stiffeners.Controls.Add(PadRow(KadaiUi.CreatePair(
                CreateParamCell("Số tấm đứng", webCount, LongColor, true),
                braceSummaryCard)), 0, 0);
            stiffeners.Controls.Add(PadRow(bracePitchHost, 2, 2), 0, 1);
            stiffeners.Controls.Add(PadRow(KadaiUi.CreatePair(
                CreateParamCell("Chừa đầu (mm)", braceStart, Color.Empty, true),
                CreateParamCell("Chừa cuối (mm)", braceEnd, Color.Empty, false))), 0, 2);
            var openBraces = new ModernButton
            {
                Text = "Vị trí & chiều cao gân…",
                Dock = DockStyle.Fill,
                Kind = ModernButtonKind.Standard,
                Icon = TaiIcon.Wrench,
                Tone = ModernButtonTone.Accent,
                Margin = new Padding(4, 0, 0, 0)
            };
            openBraces.Click += (s, e) => parameterTabs.SelectedTab = bracePage;
            stiffeners.Controls.Add(PadRow(KadaiUi.CreatePair(
                CreateParamCell("Dài gân (mm)", braceLength, Color.Empty, true),
                openBraces)), 0, 3);
            braceInputs = stiffeners;

            var host = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            host.Controls.Add(interlockingInputs);
            host.Controls.Add(braceInputs);
            layoutGrid.Controls.Add(host, 0, 2);
            cardParams.Controls.Add(BuildParameterTabs(layoutGrid));
        }

        private static Panel CreateModePill(RadioButton radio, bool isLeft)
        {
            var pill = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Surface,
                Margin = isLeft ? new Padding(0, 0, 4, 0) : new Padding(4, 0, 0, 0),
                Padding = new Padding(10, 0, 8, 0),
                Cursor = Cursors.Hand
            };
            UIHelper.EnableDoubleBuffer(pill);
            radio.Dock = DockStyle.Fill;
            radio.Cursor = Cursors.Hand;
            pill.Controls.Add(radio);

            void SyncColors()
            {
                radio.ForeColor = radio.Checked ? TaiTheme.Accent : TaiTheme.TextMuted;
                pill.Invalidate();
            }
            pill.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.Surface);
                bool on = radio.Checked;
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, pill.Width - 1, pill.Height - 1), 6,
                    on ? TaiTheme.AccentSoft : KadaiUi.FieldBg,
                    on ? TaiTheme.AccentBorder : TaiTheme.Border);
            };
            pill.Click += (s, e) => { if (!radio.Checked) radio.Checked = true; };
            radio.CheckedChanged += (s, e) => SyncColors();
            SyncColors();
            return pill;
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

        private static Control CreateParamCell(string title, NumericUpDown input, Color dotColor, bool isLeftColumn) =>
            KadaiUi.CreateFieldCard(title, input, 74, dotColor, isLeftColumn);

        private void PaintFormHeader(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            TaiTheme.Prepare(g);
            g.Clear(TaiTheme.Surface);

            using (var topBrush = new SolidBrush(TaiTheme.Accent))
                g.FillRectangle(topBrush, 0, 0, headerBand.Width, 3);

            Rectangle iconChip = new Rectangle(12, 12, 34, 34);
            TaiTheme.FillRound(g, iconChip, 8, TaiTheme.AccentSoft, TaiTheme.AccentBorder);
            TaiIcons.Draw(g, TaiIcon.Cube, new Rectangle(iconChip.X + 7, iconChip.Y + 7, 20, 20), TaiTheme.Accent);

            Color badgeFill, badgeBorder, badgeText;
            if (layout != null)
            {
                badgeFill = TaiTheme.SuccessSoft; badgeBorder = TaiTheme.SuccessBorder; badgeText = TaiTheme.Success;
            }
            else if (CanPlace)
            {
                badgeFill = TaiTheme.AccentSoft; badgeBorder = TaiTheme.AccentBorder; badgeText = TaiTheme.Accent;
            }
            else if (baseDatum != null || source != null)
            {
                badgeFill = TaiTheme.WarningSoft; badgeBorder = TaiTheme.WarningBorder; badgeText = TaiTheme.Warning;
            }
            else
            {
                badgeFill = TaiTheme.Page; badgeBorder = TaiTheme.Border; badgeText = TaiTheme.TextMuted;
            }

            int pillW = TextRenderer.MeasureText(g, headerStepBadge, TaiTheme.SmallStrong, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 20;
            Rectangle pillRect = new Rectangle(Math.Max(260, headerBand.Width - pillW - 12), 16, pillW, 24);
            TaiTheme.FillRound(g, pillRect, 12, badgeFill, badgeBorder);
            TextRenderer.DrawText(g, headerStepBadge, TaiTheme.SmallStrong, pillRect, badgeText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            int textLeft = iconChip.Right + 10;
            int textWidth = Math.Max(80, pillRect.Left - textLeft - 8);
            TextRenderer.DrawText(g, "KADAI — BỐ TRÍ KHUNG ĐẾ (架台)", TaiTheme.Title,
                new Rectangle(textLeft, 9, textWidth, 21), TaiTheme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, "Chọn mặt Panel & Đế · Preview 3D · Xuất Part & Bản vẽ", TaiTheme.Small,
                new Rectangle(textLeft, 30, textWidth, 18), TaiTheme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            using (var borderPen = new Pen(TaiTheme.Border, 1f))
                g.DrawLine(borderPen, 0, headerBand.Height - 1, headerBand.Width, headerBand.Height - 1);
        }

        private static void PaintSelectionBadge(Graphics g, Control host, bool isSelected, int faceCount)
        {
            TaiTheme.Prepare(g);
            g.Clear(TaiTheme.Surface);
            var rect = new Rectangle(0, 0, host.Width - 1, host.Height - 1);
            Color fill = isSelected ? TaiTheme.SuccessSoft : KadaiUi.FieldBg;
            Color border = isSelected ? TaiTheme.SuccessBorder : TaiTheme.Border;
            TaiTheme.FillRound(g, rect, 6, fill, border);
            using (var brush = new SolidBrush(isSelected ? TaiTheme.Success : TaiTheme.TextDisabled))
                g.FillEllipse(brush, 10, (host.Height - 8) / 2, 8, 8);
            if (faceCount > 1)
            {
                string tag = faceCount + " mặt";
                int pw = TextRenderer.MeasureText(g, tag, TaiTheme.SmallStrong, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 12;
                Rectangle pill = new Rectangle(host.Width - pw - 6, (host.Height - 20) / 2, pw, 20);
                TaiTheme.FillRound(g, pill, 10, Color.FromArgb(209, 240, 224), TaiTheme.SuccessBorder);
                TextRenderer.DrawText(g, tag, TaiTheme.SmallStrong, pill, TaiTheme.Success,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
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
            else if (applying ||
                     msg.StartsWith("Đang ", StringComparison.OrdinalIgnoreCase))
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

        private void UpdateParameterCardBadge()
        {
            if (UsesBraces)
            {
                int perWeb = secondBrace.Checked ? 2 : 1;
                cardParams.BadgeText = $"Gân độc lập · {(int)webCount.Value} tấm · {(int)webCount.Value * perWeb} gân";
                cardParams.BadgeTone = ModernButtonTone.Warning;
            }
            else
            {
                int l = (int)countL.Value, c = (int)countC.Value;
                bool hasTubes = tubeOptions != null && tubeOptions.IsTubeEnabled;
                cardParams.BadgeText = hasTubes
                    ? $"Đan · {l}×{c} tấm · + Ống"
                    : $"Đan · {l}×{c} tấm · {l * c} giao";
                cardParams.BadgeTone = ModernButtonTone.Accent;
            }
            parameterTabs?.Invalidate();
        }

        private void UpdatePreviewCardBadge()
        {
            if (layout != null)
            {
                if (layout.Plan.Settings.Braces != null)
                {
                    cardPreview.BadgeText = (layout.Blanks.Count - layout.Plan.Settings.GuideStations.Length) + " gân độc lập · OK";
                    cardPreview.BadgeTone = ModernButtonTone.Success;
                }
                else
                {
                    int outside = layout.Plan.CrossingCount - layout.JoinedCrossings;
                    cardPreview.BadgeText = layout.JoinedCrossings + "/" + layout.Plan.CrossingCount + " khớp";
                    cardPreview.BadgeTone = outside == 0 ? ModernButtonTone.Success : ModernButtonTone.Warning;
                }
            }
            else if (placementPlan != null)
            {
                cardPreview.BadgeText = "Đã bố trí · Chưa kiểm tra";
                cardPreview.BadgeTone = ModernButtonTone.Accent;
            }
            else
            {
                cardPreview.BadgeText = "Chưa có bố trí";
                cardPreview.BadgeTone = ModernButtonTone.Neutral;
            }

            if (layout != null) headerStepBadge = "3/3 · Sẵn sàng tạo Part";
            else if (placementPlan != null || CanPlace) headerStepBadge = "2/3 · Đã bố trí";
            else headerStepBadge = "1/3 · Chọn mặt";
            headerBand.Invalidate();
        }

        private Control BuildStationModeRow()
        {
            stationMode.Items.AddRange(new object[] { "Theo khoảng chừa base", "Theo 2 điểm trên panel", "Theo đường dẫn 3D" });
            stationMode.SelectedIndex = 0;
            stationMode.SelectedIndexChanged += (s, e) =>
            {
                ClearPreview();
                UpdateSelectionStatus();
                SchedulePlacement();
            };
            chooseStations.Click += (s, e) => OpenStationSelection();

            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            row.Controls.Add(Caption("Chia pitch", true), 0, 0);
            var wrap = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Padding = new Padding(0, 1, 0, 1), Margin = Padding.Empty };
            wrap.Controls.Add(stationMode);
            row.Controls.Add(wrap, 1, 0);
            return row;
        }

        private Control BuildStationInputs(Control margins)
        {
            marginInputs = margins;
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 168));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            stationSummaryHost = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = new Padding(0, 1, 0, 1), Padding = new Padding(12, 0, 10, 0) };
            UIHelper.EnableDoubleBuffer(stationSummaryHost);
            stationSummary = Caption("", true);
            stationSummary.AutoEllipsis = true;
            stationSummaryHost.Controls.Add(stationSummary);
            stationSummaryHost.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.Surface);
                string txt = stationSummary.Text ?? "";
                bool ok = txt.StartsWith("Pitch ", StringComparison.OrdinalIgnoreCase);
                bool warn = txt.StartsWith("Cần ", StringComparison.OrdinalIgnoreCase) || txt.StartsWith("Chọn lại", StringComparison.OrdinalIgnoreCase);
                Color fill = ok ? TaiTheme.SuccessSoft : warn ? TaiTheme.WarningSoft : KadaiUi.FieldBg;
                Color border = ok ? TaiTheme.SuccessBorder : warn ? TaiTheme.WarningBorder : TaiTheme.Border;
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, stationSummaryHost.Width - 1, stationSummaryHost.Height - 1), 6, fill, border);
            };

            row.Controls.Add(chooseStations, 0, 0);
            row.Controls.Add(stationSummaryHost, 1, 0);
            pointInputs = row;

            var host = new Panel { Dock = DockStyle.Fill, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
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
            if (parameterTabs != null)
            {
                bool active = UsesBraces;
                if (active && !parameterTabs.TabPages.Contains(bracePage)) parameterTabs.TabPages.Add(bracePage);
                if (!active && parameterTabs.TabPages.Contains(bracePage)) parameterTabs.TabPages.Remove(bracePage);
                interlockingInputs.Visible = !active;
                braceInputs.Visible = active;
                tubeOptions.Enabled = !active;
                refreshFeet?.Invoke();
                int perWeb = secondBrace.Checked ? 2 : 1;
                braceSummary.Text = $"{perWeb} gân/tấm · {(int)webCount.Value * perWeb} gân";
                bracePitch.Text = guidePath == null
                    ? "Chia pitch theo đường dẫn 3D (chưa chọn)"
                    : $"Đường dẫn 3D · Dài {guidePath.LengthMm:0.###} mm";
                UpdateParameterCardBadge();
            }
            guideColumn.Width = UsesGuide ? 156 * DeviceDpi / 96f : 0;
            chooseGuide.Visible = UsesGuide;
            chooseGuide.Enabled = source != null && baseDatum != null;
            chooseGuide.Text = guidePath == null ? "Chọn đường…" : "Chọn lại đường…";
            referenceNames.SetToolTip(chooseGuide, (guidePath == null ? "" : $"Dài {guidePath.LengthMm:0.###} mm. ") +
                "Chọn chuỗi cạnh panel hoặc Sketch 3D. Tấm xoay quanh phương đứng.");
            marginInputs.Visible = !UsesStationPoints;
            pointInputs.Visible = UsesStationPoints;
            chooseStations.Enabled = source != null && baseDatum != null;
            chooseStations.Text = stationPoints == null ? "Chọn 2 điểm…" : "Chọn lại 2 điểm…";
            referenceNames.SetToolTip(stationMode, UsesBraces ? "Khoảng chừa và pitch đo dọc đường dẫn." : UsesGuide
                ? "Chừa đầu và cuối tính theo chiều dài đường dẫn cho tấm xoay, theo đế cho dãy thẳng." : UsesStationPoints
                ? "Phương còn lại dùng các giá trị ở chế độ Theo khoảng chừa base." : null);
            if (!UsesStationPoints) return;
            void SetStationText(string text, Color color)
            {
                stationSummary.Text = text;
                stationSummary.ForeColor = color;
                stationSummaryHost?.Invalidate();
            }
            if (!CanPlace)
            {
                SetStationText("Chưa chọn 2 điểm", TaiTheme.TextMuted);
                return;
            }
            int count = SelectedPanelDirection == KadaiRibDirection.Longitudinal ? (int)countL.Value : (int)countC.Value;
            if (count < 2)
            {
                SetStationText("Cần ít nhất 2 tấm", TaiTheme.Warning);
                return;
            }
            try
            {
                readFabrication();
                var range = KadaiPreviewBackend.ProjectPanelStations(source, baseDatum, SelectedPanelDirection, stationPoints, PanelThicknessMm);
                SetStationText($"Pitch {(Math.Abs(range.Last - range.First) - PanelThicknessMm) / (count - 1):0.###} mm", TaiTheme.Success);
            }
            catch (InvalidOperationException)
            {
                SetStationText("Chọn lại điểm", TaiTheme.Warning);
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
            guidePath = null;
            panel.DocumentTransient.ClearSelection2(true);
            ClearPreview();
            UpdateSelectionStatus();
            SchedulePlacement();
        }

        private void UpdateSelectionStatus()
        {
            int panelCount = source == null ? 0 : source.Faces.Count();
            panelName.Text = SourceName(source);
            baseName.Text = SourceName(baseDatum?.Source);
            referenceNames.SetToolTip(panelName, source == null ? null : panelName.Text);
            referenceNames.SetToolTip(baseName, baseDatum == null ? null : baseName.Text);
            panelName.ForeColor = source != null ? TaiTheme.Success : TaiTheme.TextMuted;
            baseName.ForeColor = baseDatum != null ? TaiTheme.Success : TaiTheme.TextMuted;
            panelName.Font = source != null ? TaiTheme.SmallStrong : TaiTheme.Small;
            baseName.Font = baseDatum != null ? TaiTheme.SmallStrong : TaiTheme.Small;
            panelBadgeHost.Padding = new Padding(24, 2, panelCount > 1 ? 66 : 10, 2);
            panelBadgeHost.Invalidate();
            baseBadgeHost.Invalidate();

            if (source != null && baseDatum != null)
            {
                cardSelection.BadgeText = panelCount > 1 ? $"{panelCount} mặt · Đủ đế" : "Đã đủ 2/2";
                cardSelection.BadgeTone = ModernButtonTone.Success;
            }
            else if (source != null || baseDatum != null)
            {
                cardSelection.BadgeText = "1/2 mặt";
                cardSelection.BadgeTone = ModernButtonTone.Warning;
            }
            else
            {
                cardSelection.BadgeText = "0/2 mặt";
                cardSelection.BadgeTone = ModernButtonTone.Neutral;
            }

            UpdateStationControls();
            UpdateParameterCardBadge();
            preview.Enabled = CanPlace && selectionPage == null;
            apply.Enabled = CanApply;

            if (layout == null)
                status.Text = baseDatum == null ? "Chọn mặt panel và đế."
                    : CanPlace && UsesBraces ? "Chỉnh gân ở tab Gân. Gân cuối tự quay vào trong."
                    : CanPlace ? "Bấm Kiểm tra 3D để kiểm tra rãnh và lỗ."
                    : UsesGuide ? "Chọn cạnh panel hoặc Sketch 3D để chia pitch theo đường dẫn."
                    : "Chọn điểm đầu và cuối trên panel.";

            UpdatePreviewCardBadge();
        }

        private KadaiRequest ReadRequest(bool includeTubes)
        {
            readOrientation();
            readFabrication();
            const double slotClearanceMm = .2;
            int nLong = (int)countL.Value, nCross = (int)countC.Value;
            bool along = SelectedPanelDirection == KadaiRibDirection.Longitudinal;
            if (UsesBraces)
            {
                nLong = along ? (int)webCount.Value : 1;
                nCross = along ? 1 : (int)webCount.Value;
            }
            double start = (double)(UsesBraces ? braceStart : startClearance).Value;
            double end = (double)(UsesBraces ? braceEnd : endClearance).Value;
            var stations = UsesGuide ? guidePath.Divide(along ? nLong : nCross, start, end,
                PanelThicknessMm, baseDatum.HeightAxis, SelectedPanelDirection) : null;
            if (UsesBraces)
                bracePitch.Text = $"Đường dẫn 3D · Pitch {stations[1].DistanceMm - stations[0].DistanceMm:0.###} mm";
            return new KadaiRequest
            {
                LongRibCount = nLong, CrossRibCount = nCross,
                StartClearanceMm = start, EndClearanceMm = end,
                Braces = UsesBraces ? new KadaiBraceSettings
                {
                    LengthMm = (double)braceLength.Value, FlipEdge = flipBraceEdge.Checked,
                    OffsetMm = (double)braceOffset.Value, SecondOffsetMm = (double)secondOffset.Value,
                    HeightMm = (double)braceHeight.Value, LastHeightMm = (double)lastBraceHeight.Value,
                    Second = secondBrace.Checked, SecondHeightMm = (double)secondHeight.Value,
                    LastSecondHeightMm = (double)lastSecondHeight.Value
                } : null,
                FixedHeightMm = (double)fixedHeight.Value,
                JointHeightMm = (double)jointHeight.Value,
                OrientationHole = orientationHoleEnabled ? orientationHole : null,
                PanelVNotch = panelVNotch,
                Tubes = includeTubes && !UsesBraces ? tubeOptions.ReadSettings() : null,
                PanelRibDirection = SelectedPanelDirection,
                GuideStations = stations,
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

        private sealed class KadaiTabControl : TabControl
        {
            private readonly Func<TabPage, (bool HasDot, bool Disabled, Color DotColor)> indicator;
            private int hoverIndex = -1;

            internal KadaiTabControl(Func<TabPage, (bool HasDot, bool Disabled, Color DotColor)> indicator)
            {
                this.indicator = indicator;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                DoubleBuffered = true;
                SizeMode = TabSizeMode.Fixed;
                base.ItemSize = new Size(8, 22);
            }

            private int HeaderHeight => TaiTheme.Px(this, 32);

            public override Rectangle DisplayRectangle =>
                new Rectangle(0, HeaderHeight, Math.Max(0, Width), Math.Max(0, Height - HeaderHeight));

            private Rectangle TabBounds(Graphics g, int index)
            {
                int x = 0, gap = TaiTheme.Px(this, 4), width = 0;
                for (int n = 0; n <= index; n++)
                {
                    if (n > 0) x += width + gap;
                    var page = TabPages[n];
                    var info = indicator(page);
                    int tw = TextRenderer.MeasureText(g, page.Text, TaiTheme.SmallStrong, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
                    width = tw + TaiTheme.Px(this, info.HasDot ? 24 : 16);
                }
                return new Rectangle(x, 0, width, HeaderHeight - 1);
            }

            private int TabAt(Point point)
            {
                if (point.Y < 0 || point.Y >= HeaderHeight || TabCount == 0) return -1;
                using (Graphics g = CreateGraphics())
                    for (int n = 0; n < TabCount; n++)
                        if (TabBounds(g, n).Contains(point)) return n;
                return -1;
            }

            protected override void WndProc(ref Message m)
            {
                const int HitTest = 0x0084, HitClient = 1, LeftButtonDown = 0x0201, LeftButtonDoubleClick = 0x0203;
                if (m.Msg == HitTest) { m.Result = (IntPtr)HitClient; return; }
                if (m.Msg == LeftButtonDown || m.Msg == LeftButtonDoubleClick)
                {
                    long position = m.LParam.ToInt64();
                    Point point = new Point(unchecked((short)(position & 0xFFFF)), unchecked((short)(position >> 16)));
                    if (point.Y < HeaderHeight)
                    {
                        int index = TabAt(point);
                        if (index >= 0 && index != SelectedIndex) SelectedIndex = index;
                        return;
                    }
                }
                base.WndProc(ref m);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int index = TabAt(e.Location);
                Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
                if (index == hoverIndex) return;
                hoverIndex = index;
                Invalidate(new Rectangle(0, 0, Width, HeaderHeight));
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                Cursor = Cursors.Default;
                if (hoverIndex < 0) return;
                hoverIndex = -1;
                Invalidate(new Rectangle(0, 0, Width, HeaderHeight));
            }

            protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
            protected override void OnControlAdded(ControlEventArgs e) { base.OnControlAdded(e); Invalidate(); }
            protected override void OnControlRemoved(ControlEventArgs e) { base.OnControlRemoved(e); Invalidate(); }
            protected override void OnPaintBackground(PaintEventArgs pevent) { }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                TaiTheme.Prepare(g);
                g.Clear(TaiTheme.Surface);
                int baseline = HeaderHeight - 1;
                using (var pen = new Pen(TaiTheme.Divider, 1f))
                    g.DrawLine(pen, 0, baseline, Width, baseline);

                const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

                for (int n = 0; n < TabCount; n++)
                {
                    var page = TabPages[n];
                    Rectangle tab = TabBounds(g, n);
                    var info = indicator(page);
                    bool selected = n == SelectedIndex;
                    bool hovered = n == hoverIndex;

                    if (hovered && !selected)
                        TaiTheme.FillRound(g, new Rectangle(tab.X + 1, tab.Y + 3, tab.Width - 2, tab.Height - 5), 5, TaiTheme.SurfaceHover, Color.Empty);

                    Color textColor = info.Disabled
                        ? (selected ? TaiTheme.TextMuted : TaiTheme.TextDisabled)
                        : selected ? TaiTheme.Accent : hovered ? TaiTheme.Text : TaiTheme.TextMuted;

                    int dotSize = info.HasDot ? TaiTheme.Px(this, 6) : 0;
                    int dotGap = info.HasDot ? TaiTheme.Px(this, 5) : 0;
                    int tw = TextRenderer.MeasureText(g, page.Text, TaiTheme.SmallStrong, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
                    int totalW = tw + dotGap + dotSize;
                    int left = tab.X + Math.Max(4, (tab.Width - totalW) / 2);

                    TextRenderer.DrawText(g, page.Text, TaiTheme.SmallStrong,
                        new Rectangle(left, tab.Y, tw + 2, tab.Height), textColor, TextFormatFlags.Left | flags);

                    if (info.HasDot)
                    {
                        using (var b = new SolidBrush(info.DotColor))
                            g.FillEllipse(b, left + tw + dotGap, tab.Y + (tab.Height - dotSize) / 2, dotSize, dotSize);
                    }

                    if (!selected) continue;
                    int inset = TaiTheme.Px(this, 6), thickness = TaiTheme.Px(this, 2);
                    using (var brush = new SolidBrush(TaiTheme.Accent))
                        g.FillRectangle(brush, tab.X + inset, baseline - thickness + 1, Math.Max(1, tab.Width - inset * 2), thickness);
                }
            }
        }

        private Control BuildParameterTabs(Control layoutInputs)
        {
            var tabs = parameterTabs = new KadaiTabControl(page =>
            {
                if (page == holePage) return (orientationUiEnabled, false, TaiTheme.Success);
                if (page == tubePage) return (!UsesBraces && tubeOptions != null && tubeOptions.IsTubeEnabled, UsesBraces, TaiTheme.Success);
                if (page == fabPage) return (fabricationUiActive, false, TaiTheme.Success);
                if (page == bracePage) return (true, false, CrossColor);
                return (false, false, Color.Empty);
            }) { Dock = DockStyle.Fill, Margin = Padding.Empty };

            // Build "Gân" tab (comparison matrix matching Tấm / Cánh L)
            var braceHost = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            braceHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            const int braceHeaderH = 30, braceRowH = 38;
            var matrixFrame = new Panel { Dock = DockStyle.Top, Height = braceHeaderH + braceRowH * 3 + 2, BackColor = TaiTheme.Surface, Padding = new Padding(1), Margin = Padding.Empty };
            UIHelper.EnableDoubleBuffer(matrixFrame);
            matrixFrame.Paint += (s, e) => KadaiUi.PaintMatrixFrame(e.Graphics, matrixFrame, braceHeaderH,
                new[] { braceHeaderH + braceRowH, braceHeaderH + braceRowH * 2 });
            matrixFrame.Resize += (s, e) => matrixFrame.Invalidate();

            var matrix = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 4, BackColor = Color.Transparent, Margin = Padding.Empty };
            matrix.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            matrix.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
            matrix.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
            matrix.RowStyles.Add(new RowStyle(SizeType.Absolute, braceHeaderH));
            for (int r = 0; r < 3; r++) matrix.RowStyles.Add(new RowStyle(SizeType.Absolute, braceRowH));

            var hdrLabel = Caption("Thông số gân", true);
            hdrLabel.ForeColor = TaiTheme.TextMuted;
            hdrLabel.Padding = new Padding(10, 0, 0, 0);
            matrix.Controls.Add(hdrLabel, 0, 0);
            matrix.Controls.Add(KadaiUi.CreateMatrixHeaderPill("Gân 1", TaiTheme.Accent, TaiTheme.AccentSoft, TaiTheme.AccentBorder, TaiTheme.Accent), 1, 0);
            matrix.Controls.Add(KadaiUi.CreateCenteredControl(secondBrace, 140), 2, 0);

            void BraceRow(int row, string label, NumericUpDown first, NumericUpDown second)
            {
                first.AccessibleName = label + " (Gân 1)";
                second.AccessibleName = label + " (Gân 2)";
                var lbl = Caption(label, true);
                lbl.Padding = new Padding(10, 0, 0, 0);
                matrix.Controls.Add(lbl, 0, row);
                matrix.Controls.Add(KadaiUi.CreateCenteredControl(first, 96), 1, row);
                matrix.Controls.Add(KadaiUi.CreateCenteredControl(second, 96), 2, row);
                WatchNumber(first);
                WatchNumber(second);
            }
            BraceRow(1, "Mép đến tâm (mm)", braceOffset, secondOffset);
            BraceRow(2, "Cao gân (mm)", braceHeight, secondHeight);
            BraceRow(3, "Cao ở tấm cuối (mm)", lastBraceHeight, lastSecondHeight);
            WatchNumber(braceLength);
            secondBrace.CheckedChanged += (s, e) =>
            {
                secondOffset.Enabled = secondHeight.Enabled = lastSecondHeight.Enabled = secondBrace.Checked;
                ResetPreview();
            };
            flipBraceEdge.CheckedChanged += (s, e) => ResetPreview();
            matrixFrame.Controls.Add(matrix);

            braceHost.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            braceHost.Controls.Add(matrixFrame, 0, braceHost.RowCount++);

            var flipWrap = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = TaiTheme.Surface, Padding = new Padding(0, 6, 0, 0), Margin = Padding.Empty };
            flipWrap.Controls.Add(KadaiUi.CreateToggleBanner(
                flipBraceEdge,
                () => flipBraceEdge.Checked ? "Đang đảo mép" : "Mép mặc định",
                () => flipBraceEdge.Checked,
                34));
            braceHost.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            braceHost.Controls.Add(flipWrap, 0, braceHost.RowCount++);

            var note = KadaiUi.CreateInfoStrip(
                "Gân cuối quay vào trong · Chỉnh bề dày gân ở tab Tấm / Cánh L.",
                TaiIcon.Info, KadaiUi.FieldBg, TaiTheme.Border, TaiTheme.TextMuted, 32,
                new Padding(0, 6, 0, 0));
            braceHost.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            braceHost.Controls.Add(note, 0, braceHost.RowCount++);

            bracePage.Controls.Add(ScrollOptions(braceHost));
            Disposed += (s, e) => { if (!bracePage.IsDisposed) bracePage.Dispose(); };

            TabPage AddTab(string label, Control content)
            {
                var page = new TabPage(label) { BackColor = TaiTheme.Surface, UseVisualStyleBackColor = false, Padding = new Padding(2, 8, 2, 2) };
                page.Controls.Add(content);
                tabs.TabPages.Add(page);
                return page;
            }
            tubeOptions = new KadaiTubeOptionsPanel();
            tubeOptions.OptionsChanged += (s, e) => { UpdateParameterCardBadge(); ResetPreview(); };
            AddTab("Bố trí", layoutInputs);
            holePage = AddTab("Lỗ định hướng", BuildOrientationInputs());
            tubePage = AddTab("Ống", tubeOptions);
            fabPage = AddTab("Tấm / Cánh L", BuildFabricationInputs());
            return tabs;
        }

        private static Control ScrollOptions(Control fields)
        {
            var host = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = TaiTheme.Surface, Margin = Padding.Empty };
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
            var stack = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var longThick = Number(.1m, 50m, (decimal)longThicknessMm, 2);
            var crossThick = Number(.1m, 50m, (decimal)crossThicknessMm, 2);
            var useLong = new CheckBox { Checked = longFootMm > 0, Text = "Bật", AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
            var useCross = new CheckBox { Checked = crossFootMm > 0, Text = "Bật", AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
            var longFoot = Number(1, 500, (decimal)(longFootMm > 0 ? longFootMm : 20), 1);
            var crossFoot = Number(1, 500, (decimal)(crossFootMm > 0 ? crossFootMm : 20), 1);
            var longReverse = new CheckBox { Checked = reverseLongFoot, Text = "Đảo hướng", AutoSize = true, Font = TaiTheme.Small, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
            var crossReverse = new CheckBox { Checked = reverseCrossFoot, Text = "Đảo hướng", AutoSize = true, Font = TaiTheme.Small, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };

            const int headerH = 30;
            int[] rowHeights = { 36, 30, 36, 30 };
            int totalH = headerH + rowHeights.Sum() + 2;
            var matrixFrame = new Panel { Dock = DockStyle.Top, Height = totalH, BackColor = TaiTheme.Surface, Padding = new Padding(1), Margin = Padding.Empty };
            UIHelper.EnableDoubleBuffer(matrixFrame);
            matrixFrame.Paint += (s, e) => KadaiUi.PaintMatrixFrame(e.Graphics, matrixFrame, headerH,
                new[] { headerH + rowHeights[0], headerH + rowHeights[0] + rowHeights[1], headerH + rowHeights[0] + rowHeights[1] + rowHeights[2] });
            matrixFrame.Resize += (s, e) => matrixFrame.Invalidate();

            var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 5, BackColor = Color.Transparent, Margin = Padding.Empty };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            fields.RowStyles.Add(new RowStyle(SizeType.Absolute, headerH));
            foreach (int h in rowHeights) fields.RowStyles.Add(new RowStyle(SizeType.Absolute, h));

            var hdr = Caption("Thông số", true);
            hdr.ForeColor = TaiTheme.TextMuted;
            hdr.Padding = new Padding(10, 0, 0, 0);
            fields.Controls.Add(hdr, 0, 0);
            fields.Controls.Add(KadaiUi.CreateMatrixHeaderPill("Dọc (L)", LongColor, LongSoft, LongBorder, LongColor), 1, 0);
            fields.Controls.Add(KadaiUi.CreateMatrixHeaderPill("Ngang (C)", CrossColor, CrossSoft, CrossBorder, CrossColor), 2, 0);

            void Row(int row, string label, Control longitudinal, Control transverse)
            {
                if (longitudinal is NumericUpDown) longitudinal.AccessibleName = label + " (Dọc)";
                if (transverse is NumericUpDown) transverse.AccessibleName = label + " (Ngang)";
                var lbl = Caption(label, true);
                lbl.Padding = new Padding(10, 0, 0, 0);
                fields.Controls.Add(lbl, 0, row);
                fields.Controls.Add(KadaiUi.CreateCenteredControl(longitudinal, 92), 1, row);
                fields.Controls.Add(KadaiUi.CreateCenteredControl(transverse, 92), 2, row);
            }
            Row(1, "Bề dày (mm)", longThick, crossThick);
            Row(2, "Bẻ L tỳ base", useLong, useCross);
            Row(3, "Rộng cánh (mm)", longFoot, crossFoot);
            Row(4, "Hướng bẻ", longReverse, crossReverse);
            matrixFrame.Controls.Add(fields);

            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(matrixFrame, 0, stack.RowCount++);

            var vNotch = new CheckBox { Text = "Rãnh V tại mép panel", Checked = panelVNotch, AutoSize = true, Font = TaiTheme.SmallStrong, ForeColor = TaiTheme.Text, BackColor = Color.Transparent, UseMnemonic = false };
            referenceNames.SetToolTip(vNotch, "Rộng 3 mm về phía ngoài panel, sâu 5 mm từ điểm giao.");
            var vNotchWrap = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = TaiTheme.Surface, Padding = new Padding(0, 6, 0, 0), Margin = Padding.Empty };
            var vNotchBanner = KadaiUi.CreateToggleBanner(vNotch, () => vNotch.Checked ? "Bật · 3 × 5 mm" : "3 × 5 mm · Tắt", () => vNotch.Checked, 34);
            vNotchWrap.Controls.Add(vNotchBanner);
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(vNotchWrap, 0, stack.RowCount++);

            var braceFootNote = KadaiUi.CreateInfoStrip(
                "Bẻ L tỳ base tự động tắt khi chọn kiểu bố trí Gân độc lập.",
                TaiIcon.Info, TaiTheme.WarningSoft, TaiTheme.WarningBorder, TaiTheme.Warning, 28,
                new Padding(0, 4, 0, 0));
            braceFootNote.Visible = false;
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(braceFootNote, 0, stack.RowCount++);

            void RefreshInputs()
            {
                useLong.Enabled = useCross.Enabled = !UsesBraces;
                longFoot.Enabled = longReverse.Enabled = !UsesBraces && useLong.Checked;
                crossFoot.Enabled = crossReverse.Enabled = !UsesBraces && useCross.Checked;
                braceFootNote.Visible = UsesBraces;
                fabricationUiActive = (!UsesBraces && (useLong.Checked || useCross.Checked)) || vNotch.Checked;
                vNotchBanner.Invalidate();
                parameterTabs?.Invalidate();
            }
            vNotch.CheckedChanged += (s, e) => { RefreshInputs(); ResetPreview(); };
            foreach (var input in new[] { longThick, crossThick, longFoot, crossFoot }) WatchNumber(input);
            foreach (var input in new[] { useLong, useCross, longReverse, crossReverse })
                input.CheckedChanged += (s, e) => { RefreshInputs(); ResetPreview(); };
            refreshFeet = RefreshInputs;
            RefreshInputs();
            readFabrication = () =>
            {
                longThicknessMm = (double)longThick.Value;
                crossThicknessMm = (double)crossThick.Value;
                longFootMm = !UsesBraces && useLong.Checked ? (double)longFoot.Value : 0;
                crossFootMm = !UsesBraces && useCross.Checked ? (double)crossFoot.Value : 0;
                reverseLongFoot = longReverse.Checked;
                reverseCrossFoot = crossReverse.Checked;
                panelVNotch = vNotch.Checked;
            };
            return ScrollOptions(stack);
        }

        private Control BuildOrientationInputs()
        {
            var stack = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var enabled = new CheckBox
            {
                Text = "Tạo lỗ định hướng trên các thanh Kadai",
                Checked = orientationHoleEnabled,
                AutoSize = true,
                Font = TaiTheme.BodyStrong,
                ForeColor = TaiTheme.Text,
                BackColor = Color.Transparent,
                UseMnemonic = false
            };
            var diameter = Number(.1m, 1000, (decimal)orientationHole.DiameterMm, 2);
            var end = Number(.1m, 99999, (decimal)orientationHole.FromEndMm, 2);
            var bottom = Number(.1m, 99999, (decimal)orientationHole.FromBaseMm, 2);
            var longitudinal = HoleEndChoice(orientationHole.LongitudinalAtFinish);
            var transverse = HoleEndChoice(orientationHole.TransverseAtFinish);

            var toggleBanner = KadaiUi.CreateToggleBanner(
                enabled,
                () => enabled.Checked ? "Bật · Ø" + diameter.Value.ToString("0.##", CultureInfo.InvariantCulture) + " mm" : "Đang tắt",
                () => enabled.Checked,
                36);
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(toggleBanner, 0, stack.RowCount++);

            var row1 = KadaiUi.CreateRowHost(40, new Padding(0, 6, 0, 2));
            row1.Controls.Add(KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Đường kính Ø (mm)", diameter, 76, Color.Empty, true),
                KadaiUi.CreateFieldCard("Từ đầu đến tâm (mm)", end, 76, Color.Empty, false)));
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(row1, 0, stack.RowCount++);

            var row2 = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 2));
            row2.Controls.Add(KadaiUi.CreateFieldCard("Từ đáy đến tâm (mm)", bottom, 76, Color.Empty, null, "Đo từ mặt phẳng đế lên tâm lỗ"));
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(row2, 0, stack.RowCount++);

            var row3 = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 2));
            row3.Controls.Add(KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Góc dưới · Dọc", longitudinal, 110, LongColor, true),
                KadaiUi.CreateFieldCard("Góc dưới · Ngang", transverse, 110, CrossColor, false)));
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(row3, 0, stack.RowCount++);

            var inputs = new Control[] { diameter, end, bottom, longitudinal, transverse };
            void SyncEnabled()
            {
                foreach (var input in inputs) input.Enabled = enabled.Checked;
                orientationUiEnabled = enabled.Checked;
                toggleBanner.Invalidate();
                parameterTabs?.Invalidate();
            }
            enabled.CheckedChanged += (s, e) => { SyncEnabled(); ResetPreview(); };
            foreach (var input in new[] { diameter, end, bottom })
            {
                WatchNumber(input);
                input.ValueChanged += (s, e) => toggleBanner.Invalidate();
            }
            longitudinal.SelectedIndexChanged += (s, e) => ResetPreview();
            transverse.SelectedIndexChanged += (s, e) => ResetPreview();
            SyncEnabled();

            readOrientation = () =>
            {
                orientationHoleEnabled = enabled.Checked;
                orientationHole = new KadaiOrientationHoleSettings((double)diameter.Value, (double)end.Value,
                    (double)bottom.Value, longitudinal.SelectedIndex == 1, transverse.SelectedIndex == 1);
            };
            return ScrollOptions(stack);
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
                UseMnemonic = false,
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
                ClientSize = new Size(680, 680);
                MinimumSize = new Size(635, 560);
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
                    UseMnemonic = false,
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
                    Margin = new Padding(0, 0, 6, 0)
                };
                var isolation = new CheckBox
                {
                    Text = "Ẩn thanh Preview khác",
                    AutoSize = true,
                    UseMnemonic = false,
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
                    Icon = TaiIcon.Check,
                    Size = new Size(122, 32),
                    Margin = new Padding(0, 0, 10, 0)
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
                    UseMnemonic = false,
                    Font = TaiTheme.BodyStrong,
                    ForeColor = TaiTheme.Text,
                    BackColor = Color.Transparent
                };
                var progress = new Label
                {
                    Text = "",
                    Dock = DockStyle.Right,
                    Width = 245,
                    TextAlign = ContentAlignment.MiddleRight,
                    AutoEllipsis = true,
                    UseMnemonic = false,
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
                    if (e.RowIndex < 0) return;
                    if (e.ColumnIndex == 1 && shared != null)
                    {
                        var id = ((KadaiProfile3D)grid.Rows[e.RowIndex].Tag).RibId;
                        bool isShared = shared[id] != id;
                        if (isShared) e.Value = rowsByRib[shared[id]].Cells[1].Value;
                        e.CellStyle.ForeColor = isShared ? TaiTheme.TextMuted : TaiTheme.Text;
                        e.CellStyle.SelectionForeColor = isShared ? TaiTheme.TextMuted : TaiTheme.Text;
                    }
                    else if (e.ColumnIndex == 2 && grid.Rows[e.RowIndex].Cells[2].Value is KadaiUraSide sideVal)
                    {
                        bool assigned = sideVal != KadaiUraSide.Unset;
                        e.CellStyle.ForeColor = assigned ? UraColor : TaiTheme.TextFaint;
                        e.CellStyle.SelectionForeColor = assigned ? UraColor : TaiTheme.TextMuted;
                    }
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
                if (e.RowIndex < 0) return;
                if (e.ColumnIndex == 1 && grid.Rows[e.RowIndex].Cells[1].ReadOnly)
                {
                    e.PaintBackground(e.CellBounds, true);
                    e.Paint(e.CellBounds, DataGridViewPaintParts.Border);
                    string textVal = Convert.ToString(e.FormattedValue) ?? "";
                    const string badge = "Dùng chung";
                    GraphicsState st = e.Graphics.Save();
                    try
                    {
                        TaiTheme.Prepare(e.Graphics);
                        int bw = TextRenderer.MeasureText(e.Graphics, badge, TaiTheme.Small, Size.Empty,
                            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 10;
                        Rectangle sharedPill = new Rectangle(e.CellBounds.Right - bw - 8, e.CellBounds.Y + (e.CellBounds.Height - 18) / 2, bw, 18);
                        if (sharedPill.Left > e.CellBounds.Left + 48)
                        {
                            TaiTheme.FillRound(e.Graphics, sharedPill, 9, TaiTheme.Sunken, TaiTheme.Border);
                            TextRenderer.DrawText(e.Graphics, badge, TaiTheme.Small, sharedPill, TaiTheme.TextMuted,
                                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                            TextRenderer.DrawText(e.Graphics, textVal, e.CellStyle.Font ?? TaiTheme.BodyStrong,
                                new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y, sharedPill.Left - e.CellBounds.X - 14, e.CellBounds.Height),
                                TaiTheme.TextMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                            e.Handled = true;
                        }
                    }
                    finally { e.Graphics.Restore(st); }
                    return;
                }
                if (e.ColumnIndex != 0) return;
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
                int pillW = Math.Min(e.CellBounds.Width - 12, 122);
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
            if (!CanPlace || UsesStationPoints || UsesGuide) ClearPreview();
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
                status.Text = UsesBraces ? "Gân tỳ vào mặt tấm. Bấm Kiểm tra 3D để xem kết quả."
                    : "Bấm Kiểm tra 3D để xem rãnh và lỗ.";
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
                    source = null; baseDatum = null; stationPoints = null; guidePath = null;
                    ResetPreview();
                }
                else if (baseDatum != null && !backend.IsSourceCurrent(baseDatum.Source))
                {
                    baseDatum = null;
                    stationPoints = null;
                    guidePath = null;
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
                int glyph = 26;
                int centerY = Math.Max(10, client.Height / 2 - 22);
                Rectangle iconBox = new Rectangle((client.Width - glyph) / 2, centerY, glyph, glyph);
                TaiIcons.Draw(g, TaiIcon.Cube, iconBox, TaiTheme.TextDisabled);
                const TextFormatFlags centerFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak;
                TextRenderer.DrawText(g, "Chưa có bố trí 2D", TaiTheme.BodyStrong,
                    new Rectangle(16, iconBox.Bottom + 4, Math.Max(1, client.Width - 32), 20), TaiTheme.TextMuted, centerFlags);
                if (client.Height >= 96)
                    TextRenderer.DrawText(g, "Bấm Chọn mặt… ở trên để chọn mặt panel và mặt đế.", TaiTheme.Small,
                        new Rectangle(24, iconBox.Bottom + 24, Math.Max(1, client.Width - 48), 28), TaiTheme.TextFaint, centerFlags);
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

            var stations = settings.GuideStations;
            if (stations != null)
            {
                var centers = (guideDisplay ?? stations.Select(s => s.Point).ToArray()).Select(Project).ToArray();
                using (var guidePen = new Pen(Color.SlateBlue, 1.4f) { DashStyle = DashStyle.Dash })
                    if (centers.Length >= 2) g.DrawLines(guidePen, centers);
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
                float longStep = box.Width / Math.Max(1, longLines.Count);
                if ((stations == null || settings.PanelRibDirection != KadaiRibDirection.Longitudinal) &&
                    longLines.Count <= 12 && longStep >= 14)
                {
                    bool compact = longStep < 36;
                    for (int i = 0; i < longLines.Count; i++)
                    {
                        PointF topPt = longLines[i].A.Y < longLines[i].B.Y ? longLines[i].A : longLines[i].B;
                        string tag = compact ? ("L" + (i + 1)) : longLines[i].Id;
                        TextRenderer.DrawText(g, tag, labelFont,
                            new Rectangle((int)topPt.X - 18, (int)box.Top - 15, 36, 13), LongColor,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    }
                }
                if ((stations == null || settings.PanelRibDirection != KadaiRibDirection.Transverse) &&
                    crossLines.Count <= 12 && box.Height / Math.Max(1, crossLines.Count) >= 13)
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
            if (stations != null)
                foreach (var station in stations)
                {
                    var p = Project(station.Point);
                    g.FillEllipse(Brushes.SlateBlue, p.X - 3, p.Y - 3, 6, 6);
                }
            Rectangle footerBar = new Rectangle(1, client.Height - legendBarHeight - 1, client.Width - 2, legendBarHeight);
            using (var barBrush = new SolidBrush(Color.FromArgb(241, 245, 249)))
            using (var barLine = new Pen(TaiTheme.Border, 1f))
            {
                g.FillRectangle(barBrush, footerBar);
                g.DrawLine(barLine, footerBar.Left, footerBar.Top, footerBar.Right, footerBar.Top);
            }

            int lx = 10;
            int ly = footerBar.Top + (footerBar.Height - 8) / 2;
            int longCount = placementRibs == null ? plan.LongRibs.Count : placementRibs.Count(r => r.Direction == KadaiRibDirection.Longitudinal);
            int crossCount = placementRibs == null ? plan.CrossRibs.Count : placementRibs.Count(r => r.Direction == KadaiRibDirection.Transverse);
            using (var bL = new SolidBrush(LongColor))
                g.FillEllipse(bL, lx, ly, 8, 8);
            string txtL = $"Dọc ({longCount})";
            TextRenderer.DrawText(g, txtL, TaiTheme.SmallStrong, new Rectangle(lx + 11, footerBar.Top, 80, footerBar.Height), LongColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            int cx = lx + 82;
            using (var bC = new SolidBrush(CrossColor))
                g.FillEllipse(bC, cx, ly, 8, 8);
            string txtC = $"Ngang ({crossCount})";
            TextRenderer.DrawText(g, txtC, TaiTheme.SmallStrong, new Rectangle(cx + 11, footerBar.Top, 96, footerBar.Height), CrossColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            Rectangle rightLegend = new Rectangle(cx + 104, footerBar.Top, Math.Max(1, footerBar.Right - cx - 114), footerBar.Height);
            if (!string.IsNullOrEmpty(selectedRib))
                TextRenderer.DrawText(g, "Đang chọn: " + selectedRib, TaiTheme.SmallStrong, rightLegend, UraColor,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            else if (stations != null && stations.Length > 1)
                TextRenderer.DrawText(g, $"Pitch 3D {(stations[1].DistanceMm - stations[0].DistanceMm):0.###} mm",
                    TaiTheme.SmallStrong, rightLegend, Color.SlateBlue,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            else
                TextRenderer.DrawText(g, "Nhấp thanh để soi 3D", TaiTheme.Small, rightLegend, TaiTheme.TextFaint,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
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
    public sealed class KadaiGuideSelectionPage : NativeCommandPropertyManagerPage
    {
        private const int GuideMark = 16;
        private readonly KadaiPreviewBackend backend;
        private readonly KadaiPanelSource panel;
        private readonly KadaiBaseDatum datum;
        private readonly Action<KadaiGuidePath> accept;
        private PropertyManagerPageSelectionbox box;

        internal KadaiGuideSelectionPage(ISldWorks app, KadaiPreviewBackend backend, KadaiPanelSource panel,
            KadaiBaseDatum datum, Action<KadaiGuidePath> accept, Action<NativeCommandPropertyManagerPage> closed)
            : base(app, "Kadai · Đường dẫn 3D", closed)
        {
            this.backend = backend;
            this.panel = panel;
            this.datum = datum;
            this.accept = accept;
        }

        protected override bool UsesSelectionBoxes => true;
        protected override IEnumerable<Pick> PrepareInitialSelections(List<Pick> picks) => Array.Empty<Pick>();
        protected override bool Supports(int type) =>
            type == (int)swDocumentTypes_e.swDocASSEMBLY || type == (int)swDocumentTypes_e.swDocPART;
        protected override void BuildControls()
        {
            box = Selection(Group(10, "Đường dẫn hở"), 11, "Cạnh hoặc Sketch 3D", GuideMark,
                swSelectType_e.swSelEDGES, swSelectType_e.swSelSKETCHSEGS, swSelectType_e.swSelEXTSKETCHSEGS);
            box.SingleEntityOnly = false;
            box.Height = 80;
        }
        protected override void OnShown() => box.SetSelectionFocus();
        public override bool OnSubmitSelection(int id, object item, int type, ref string text) =>
            !Closing && (item is Edge || item is SketchSegment);
        private KadaiGuidePath ReadGuide()
        {
            if (!backend.IsSourceCurrent(datum.Source)) throw new InvalidOperationException("Đế đã thay đổi. Chọn lại mặt.");
            return backend.CaptureGuidePath(panel, GuideMark);
        }
        protected override bool Validate(out string message)
        {
            try
            {
                var path = ReadGuide();
                message = $"Dài {path.LengthMm:0.###} mm. Chọn tiếp cạnh nối liền hoặc bấm dấu tích.";
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is COMException)
            { message = ex.Message; return false; }
        }
        protected override Action CaptureAccepted()
        {
            var path = ReadGuide();
            return () => accept(path);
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
