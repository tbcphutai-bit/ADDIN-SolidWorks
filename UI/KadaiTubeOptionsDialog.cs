using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using ADDIN.Commands.CircleFaceTubeLayout;
using ADDIN.Commands.Kadai;

namespace ADDIN.UI
{
    internal sealed class KadaiTubeOptionsPanel : UserControl
    {
        private readonly CheckBox useTubes = new CheckBox
        {
            Text = "Tạo ống và cắt gân",
            AutoSize = true,
            Font = TaiTheme.BodyStrong,
            ForeColor = TaiTheme.Text,
            BackColor = Color.Transparent,
            UseMnemonic = false
        };
        private readonly CheckBox alignToBase = new CheckBox
        {
            Text = "Hai chiều dài · Căn chung 1 đầu theo base",
            AutoSize = true,
            Font = TaiTheme.SmallStrong,
            ForeColor = TaiTheme.Text,
            BackColor = Color.Transparent,
            UseMnemonic = false
        };
        private readonly CheckBox autoCount = new CheckBox
        {
            Text = "Tự tính số ống",
            AutoSize = true,
            Font = TaiTheme.SmallStrong,
            ForeColor = TaiTheme.Text,
            BackColor = Color.Transparent,
            UseMnemonic = false
        };
        private readonly ComboBox spacing = KadaiUi.CreateCombo("Tiếp xúc ở đầu nhỏ", "Chia đều ở hai đầu");
        private readonly NumericUpDown count = KadaiUi.Number(2, 150, 24, 0, "Số ống");
        private readonly NumericUpDown shortCount = KadaiUi.Number(1, 149, 13, 0, "Số ống ngắn");
        private readonly NumericUpDown longCount = KadaiUi.Number(1, 149, 13, 0, "Số ống dài");
        private readonly NumericUpDown diameter = KadaiUi.Number(2.1m, 500, 20, 2, "Đường kính ngoài (mm)");
        private readonly NumericUpDown wall = KadaiUi.Number(.1m, 100, 2.6m, 2, "Chiều dày thành ống (mm)");
        private readonly NumericUpDown margin = KadaiUi.Number(0, 500, 4, 2, "Lề bố trí trên panel (mm)");
        private readonly NumericUpDown clearance = KadaiUi.Number(0, 25, .1m, 2, "Chừa thêm bán kính cắt (mm)");
        private readonly NumericUpDown seatDepth = KadaiUi.Number(.05m, 499.99m, 2, 2, "Độ sâu rãnh đặt ống (mm)");

        private readonly Panel disabledBanner;
        private readonly Panel toggleBanner;
        private readonly Panel emptyHint;
        private readonly Panel summaryChip;
        private readonly Label summaryLabel;

        internal event EventHandler OptionsChanged;
        internal bool IsTubeEnabled => useTubes.Checked;

        internal KadaiTubeOptionsPanel()
        {
            Dock = DockStyle.Fill;
            AutoScroll = true;
            BackColor = TaiTheme.Surface;
            Font = TaiTheme.Body;
            DoubleBuffered = true;

            var stack = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = new Padding(0, 0, 2, 2)
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(stack);

            // Notice when disabled by independent brace mode
            disabledBanner = KadaiUi.CreateInfoStrip(
                "Tùy chọn tạo ống chỉ áp dụng cho kiểu bố trí Đan xuyên suốt.",
                TaiIcon.Info, TaiTheme.WarningSoft, TaiTheme.WarningBorder, TaiTheme.Warning, 28,
                new Padding(0, 0, 0, 6));
            disabledBanner.Visible = false;
            AddStackRow(stack, disabledBanner);

            // Master toggle banner
            toggleBanner = KadaiUi.CreateToggleBanner(
                useTubes,
                () => !Enabled ? "Không khả dụng" : (useTubes.Checked ? "Đang bật" : "Đang tắt"),
                () => Enabled && useTubes.Checked,
                36);
            AddStackRow(stack, toggleBanner);

            // Empty hint when turned off
            emptyHint = KadaiUi.CreateInfoStrip(
                "Bật tùy chọn trên để tự động bố trí ống và cắt rãnh đặt ống trên các thanh gân.",
                TaiIcon.Info, KadaiUi.FieldBg, TaiTheme.Border, TaiTheme.TextMuted, 42,
                new Padding(0, 6, 0, 0));
            AddStackRow(stack, emptyHint);

            // Active option rows
            var fields = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = new Padding(0, 5, 0, 0)
            };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddStackRow(stack, fields);

            // Mode checkboxes row
            autoCount.Checked = true;
            var modeWrap = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = TaiTheme.Surface, Margin = Padding.Empty, Padding = new Padding(2, 0, 2, 2) };
            alignToBase.Dock = DockStyle.Left;
            autoCount.Dock = DockStyle.Right;
            modeWrap.Controls.Add(alignToBase);
            modeWrap.Controls.Add(autoCount);
            AddStackRow(fields, modeWrap);

            // Hint for grouped two-length mode
            var baseHint = new Label
            {
                Text = "Lấy chiều dài từ base · Đầu chung nhô 5 mm khỏi mép đế.",
                Dock = DockStyle.Top,
                Height = 19,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = TaiTheme.Small,
                ForeColor = TaiTheme.Accent,
                BackColor = TaiTheme.Surface,
                UseMnemonic = false,
                Margin = Padding.Empty,
                Padding = new Padding(4, 0, 0, 2)
            };
            AddStackRow(fields, baseHint);

            // Custom spacing & count row (when !grouped && !autoCount)
            var customRow = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 2));
            var customPair = KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Cách bố trí", spacing, 168, Color.Empty, true),
                KadaiUi.CreateFieldCard("Số ống", count, 72, Color.Empty, false),
                62f, 38f);
            customRow.Controls.Add(customPair);
            AddStackRow(fields, customRow);

            // Grouped short / long counts row (when grouped)
            var groupedRow = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 2));
            groupedRow.Controls.Add(KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Số ống ngắn", shortCount, 72, Color.Empty, true),
                KadaiUi.CreateFieldCard("Số ống dài", longCount, 72, Color.Empty, false)));
            AddStackRow(fields, groupedRow);

            // Numeric dimensions (2-column compact grid matching Bố trí tab)
            var dimRow1 = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 2));
            dimRow1.Controls.Add(KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Đường kính ngoài (mm)", diameter, 74, Color.Empty, true),
                KadaiUi.CreateFieldCard("Dày thành ống (mm)", wall, 74, Color.Empty, false)));
            AddStackRow(fields, dimRow1);

            var dimRow2 = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 2));
            dimRow2.Controls.Add(KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Lề trên panel (mm)", margin, 74, Color.Empty, true),
                KadaiUi.CreateFieldCard("Sâu rãnh đặt ống (mm)", seatDepth, 74, Color.Empty, false)));
            AddStackRow(fields, dimRow2);

            // Clearance + live summary pill
            summaryChip = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Surface,
                Margin = new Padding(4, 0, 0, 0),
                Padding = new Padding(10, 0, 10, 0)
            };
            UIHelper.EnableDoubleBuffer(summaryChip);
            summaryLabel = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                AutoEllipsis = true,
                UseMnemonic = false,
                Font = TaiTheme.SmallStrong,
                ForeColor = TaiTheme.Accent,
                BackColor = Color.Transparent
            };
            summaryChip.Controls.Add(summaryLabel);
            summaryChip.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.Surface);
                bool active = Enabled;
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, summaryChip.Width - 1, summaryChip.Height - 1), 6,
                    active ? TaiTheme.AccentSoft : TaiTheme.SurfaceDisabled,
                    active ? TaiTheme.AccentBorder : TaiTheme.Border);
            };

            var dimRow3 = KadaiUi.CreateRowHost(38, new Padding(0, 2, 0, 0));
            dimRow3.Controls.Add(KadaiUi.CreatePair(
                KadaiUi.CreateFieldCard("Chừa bán kính cắt (mm)", clearance, 74, Color.Empty, true),
                summaryChip));
            AddStackRow(fields, dimRow3);

            void UpdateSummary()
            {
                double od = (double)diameter.Value;
                double t = (double)wall.Value;
                double id = Math.Max(0, od - 2 * t);
                string spec = string.Format(CultureInfo.InvariantCulture, "Ø{0:0.##} × t{1:0.##} (ID {2:0.#})", od, t, id);
                if (alignToBase.Checked)
                    summaryLabel.Text = $"{(int)(shortCount.Value + longCount.Value)} ống ({(int)shortCount.Value}+{(int)longCount.Value}) · {spec}";
                else if (autoCount.Checked)
                    summaryLabel.Text = "Tự tính · " + spec;
                else
                    summaryLabel.Text = $"{(int)count.Value} ống · {spec}";
                summaryLabel.ForeColor = Enabled ? TaiTheme.Accent : TaiTheme.TextDisabled;
                summaryChip.Invalidate();
            }

            void RefreshInputs()
            {
                bool on = useTubes.Checked;
                bool grouped = alignToBase.Checked;
                SuspendLayout();
                try
                {
                    emptyHint.Visible = !on;
                    fields.Visible = on;
                    autoCount.Visible = !grouped;
                    customRow.Visible = !grouped && !autoCount.Checked;
                    baseHint.Visible = groupedRow.Visible = grouped;
                    UpdateSummary();
                    toggleBanner.Invalidate();
                }
                finally { ResumeLayout(true); }
            }

            foreach (var toggle in new[] { useTubes, alignToBase, autoCount })
                toggle.CheckedChanged += (sender, args) => { RefreshInputs(); OptionsChanged?.Invoke(this, EventArgs.Empty); };
            spacing.SelectedIndexChanged += (sender, args) => OptionsChanged?.Invoke(this, EventArgs.Empty);
            foreach (var input in new[] { count, shortCount, longCount, diameter, wall, margin, clearance, seatDepth })
            {
                input.ValueChanged += (sender, args) => { UpdateSummary(); OptionsChanged?.Invoke(this, EventArgs.Empty); };
                input.TextChanged += (sender, args) => { UpdateSummary(); OptionsChanged?.Invoke(this, EventArgs.Empty); };
            }
            RefreshInputs();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (disabledBanner != null) disabledBanner.Visible = !Enabled;
            if (toggleBanner != null) toggleBanner.Invalidate();
            if (summaryLabel != null) summaryLabel.ForeColor = Enabled ? TaiTheme.Accent : TaiTheme.TextDisabled;
            if (summaryChip != null) summaryChip.Invalidate();
        }

        internal KadaiTubeSettings ReadSettings()
        {
            if (!useTubes.Checked) return null;
            bool grouped = alignToBase.Checked;
            int? total = grouped ? (int?)(shortCount.Value + longCount.Value) : autoCount.Checked ? null : (int?)count.Value;
            var mode = grouped || (!autoCount.Checked && spacing.SelectedIndex == 1)
                ? SmallEndSpacingMode.EqualPitch : SmallEndSpacingMode.TangentContact;
            return new KadaiTubeSettings(total, mode, (double)diameter.Value, (double)wall.Value,
                (double)margin.Value, (double)clearance.Value, grouped ? (int)shortCount.Value : 0, (double)seatDepth.Value);
        }

        private static void AddStackRow(TableLayoutPanel stack, Control control)
        {
            int row = stack.RowCount++;
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(control, 0, row);
        }
    }

    // Shared UI builders for KadaiForm and KadaiTubeOptionsPanel so every tab
    // keeps one consistent TaiTheme visual language.
    internal static class KadaiUi
    {
        internal static readonly Color FieldBg = Color.FromArgb(248, 250, 252);
        internal static readonly Color HeaderRowBg = Color.FromArgb(244, 246, 250);

        internal static NumericUpDown Number(decimal min, decimal max, decimal value, int digits, string accessibleName = null)
        {
            var box = new NumericUpDown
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
                TextAlign = HorizontalAlignment.Right,
                Margin = Padding.Empty
            };
            if (!string.IsNullOrEmpty(accessibleName)) box.AccessibleName = accessibleName;
            return box;
        }

        internal static ComboBox CreateCombo(params object[] items)
        {
            var combo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Dock = DockStyle.Fill,
                Font = TaiTheme.Body,
                ForeColor = TaiTheme.Text,
                FlatStyle = FlatStyle.Standard,
                Margin = Padding.Empty
            };
            if (items != null && items.Length > 0)
            {
                combo.Items.AddRange(items);
                combo.SelectedIndex = 0;
            }
            TaiComboFrame.Attach(combo);
            return combo;
        }

        internal static Panel CreateRowHost(int height, Padding padding) =>
            new Panel
            {
                Dock = DockStyle.Top,
                Height = height,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = padding
            };

        internal static TableLayoutPanel CreatePair(Control left, Control right, float leftPercent = 50f, float rightPercent = 50f)
        {
            var row = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, leftPercent));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, rightPercent));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            row.Controls.Add(left, 0, 0);
            row.Controls.Add(right, 1, 0);
            return row;
        }

        // Rounded field container with left label (+ optional semantic dot) and
        // right-aligned fixed-width input, matching the signature Kadai card look.
        internal static Panel CreateFieldCard(string title, Control input, int inputWidth, Color dotColor, bool? isLeftColumn = null, string subHint = null)
        {
            var margin = isLeftColumn == true
                ? new Padding(0, 0, 4, 0)
                : isLeftColumn == false ? new Padding(4, 0, 0, 0) : Padding.Empty;

            var cell = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Surface,
                Margin = margin,
                Padding = new Padding(10, 4, 6, 4)
            };
            UIHelper.EnableDoubleBuffer(cell);

            if (string.IsNullOrEmpty(input.AccessibleName)) input.AccessibleName = title;
            var host = new Panel
            {
                Dock = DockStyle.Right,
                Width = inputWidth,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            input.Dock = DockStyle.None;
            host.Controls.Add(input);
            void LayoutInput()
            {
                int h = input.PreferredSize.Height;
                int y = Math.Max(0, (host.ClientSize.Height - h) / 2);
                input.SetBounds(0, y, Math.Max(20, host.ClientSize.Width), h);
            }
            host.Resize += (s, e) => LayoutInput();
            host.Layout += (s, e) => LayoutInput();
            LayoutInput();
            cell.Controls.Add(host);

            cell.Paint += (s, e) =>
            {
                TaiTheme.Prepare(e.Graphics);
                e.Graphics.Clear(TaiTheme.BackdropOf(cell));
                bool active = cell.Enabled && input.Enabled;
                bool focused = active && input.ContainsFocus;
                Color border = focused ? TaiTheme.Accent : TaiTheme.Border;
                Color fill = !active ? TaiTheme.SurfaceDisabled : (focused ? TaiTheme.AccentSoftHover : FieldBg);
                TaiTheme.FillRound(e.Graphics, new Rectangle(0, 0, cell.Width - 1, cell.Height - 1), 6, fill, border);

                int textLeft = 10;
                if (!dotColor.IsEmpty)
                {
                    using (var brush = new SolidBrush(active ? dotColor : TaiTheme.TextDisabled))
                        e.Graphics.FillEllipse(brush, 10, (cell.Height - 7) / 2, 7, 7);
                    textLeft = 22;
                }

                int availableW = Math.Max(10, cell.Width - host.Width - textLeft - 12);
                const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                if (!string.IsNullOrEmpty(subHint) && availableW > 220)
                {
                    int titleW = TextRenderer.MeasureText(e.Graphics, title, TaiTheme.SmallStrong, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 10;
                    TextRenderer.DrawText(e.Graphics, title, TaiTheme.SmallStrong,
                        new Rectangle(textLeft, 0, Math.Min(availableW, titleW), cell.Height),
                        active ? TaiTheme.Text : TaiTheme.TextDisabled, flags);
                    int hintLeft = textLeft + titleW;
                    int hintW = availableW - titleW;
                    if (hintW > 40)
                        TextRenderer.DrawText(e.Graphics, subHint, TaiTheme.Small,
                            new Rectangle(hintLeft, 0, hintW, cell.Height),
                            active ? TaiTheme.TextFaint : TaiTheme.TextDisabled,
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                else
                {
                    TextRenderer.DrawText(e.Graphics, title, TaiTheme.SmallStrong,
                        new Rectangle(textLeft, 0, availableW, cell.Height),
                        active ? TaiTheme.Text : TaiTheme.TextDisabled, flags);
                }
            };

            input.Enter += (s, e) => cell.Invalidate();
            input.Leave += (s, e) => cell.Invalidate();
            input.EnabledChanged += (s, e) => cell.Invalidate();
            cell.EnabledChanged += (s, e) => cell.Invalidate();
            return cell;
        }

        internal static Panel CreateToggleBanner(CheckBox toggle, Func<string> badgeText, Func<bool> isActive, int height, Padding? outerPadding = null)
        {
            var banner = new Panel
            {
                Dock = DockStyle.Top,
                Height = height,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = outerPadding ?? new Padding(10, 0, 10, 0)
            };
            UIHelper.EnableDoubleBuffer(banner);

            toggle.Dock = DockStyle.Left;
            toggle.BackColor = Color.Transparent;
            toggle.Padding = new Padding(0, 1, 0, 0);
            banner.Controls.Add(toggle);

            banner.Paint += (s, e) =>
            {
                Graphics g = e.Graphics;
                TaiTheme.Prepare(g);
                g.Clear(TaiTheme.BackdropOf(banner));
                bool on = isActive();
                Color fill = !banner.Enabled ? TaiTheme.SurfaceDisabled : (on ? TaiTheme.SuccessSoft : FieldBg);
                Color border = !banner.Enabled ? TaiTheme.Border : (on ? TaiTheme.SuccessBorder : TaiTheme.Border);
                TaiTheme.FillRound(g, new Rectangle(0, 0, banner.Width - 1, banner.Height - 1), 6, fill, border);

                string badge = badgeText?.Invoke() ?? "";
                if (badge.Length == 0) return;
                Color pFill = !banner.Enabled ? TaiTheme.Sunken : (on ? Color.FromArgb(209, 240, 224) : TaiTheme.Surface);
                Color pBorder = !banner.Enabled ? TaiTheme.Border : (on ? TaiTheme.SuccessBorder : TaiTheme.Border);
                Color pText = !banner.Enabled ? TaiTheme.TextDisabled : (on ? TaiTheme.Success : TaiTheme.TextMuted);
                int pw = TextRenderer.MeasureText(g, badge, TaiTheme.SmallStrong, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + 16;
                Rectangle pill = new Rectangle(banner.Width - pw - 8, (banner.Height - 20) / 2, pw, 20);
                TaiTheme.FillRound(g, pill, 10, pFill, pBorder);
                TextRenderer.DrawText(g, badge, TaiTheme.SmallStrong, pill, pText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            };

            toggle.CheckedChanged += (s, e) => banner.Invalidate();
            banner.EnabledChanged += (s, e) => banner.Invalidate();
            banner.Resize += (s, e) => banner.Invalidate();
            return banner;
        }

        internal static Panel CreateInfoStrip(string text, TaiIcon icon, Color fill, Color border, Color textColor, int totalHeight, Padding outerPadding)
        {
            var outer = new Panel
            {
                Dock = DockStyle.Top,
                Height = totalHeight,
                BackColor = TaiTheme.Surface,
                Margin = Padding.Empty,
                Padding = outerPadding
            };
            var box = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = TaiTheme.Surface,
                Padding = new Padding(28, 0, 10, 0)
            };
            UIHelper.EnableDoubleBuffer(box);
            box.Paint += (s, e) =>
            {
                Graphics g = e.Graphics;
                TaiTheme.Prepare(g);
                g.Clear(TaiTheme.Surface);
                TaiTheme.FillRound(g, new Rectangle(0, 0, box.Width - 1, box.Height - 1), 6, fill, border);
                TaiIcons.Draw(g, icon, new Rectangle(8, (box.Height - 14) / 2, 14, 14), textColor);
                TextRenderer.DrawText(g, text, TaiTheme.Small,
                    new Rectangle(26, 0, Math.Max(10, box.Width - 34), box.Height), textColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            };
            box.Resize += (s, e) => box.Invalidate();
            outer.Controls.Add(box);
            return outer;
        }

        internal static Panel CreateMatrixHeaderPill(string text, Color dotColor, Color fill, Color border, Color textColor)
        {
            var host = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
            UIHelper.EnableDoubleBuffer(host);
            host.Paint += (s, e) =>
            {
                Graphics g = e.Graphics;
                TaiTheme.Prepare(g);
                int tw = TextRenderer.MeasureText(g, text, TaiTheme.SmallStrong, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
                int dotSpace = dotColor.IsEmpty ? 0 : 12;
                int pw = Math.Min(host.Width - 8, tw + dotSpace + 18);
                int ph = 20;
                Rectangle pill = new Rectangle((host.Width - pw) / 2, (host.Height - ph) / 2, Math.Max(24, pw), ph);
                TaiTheme.FillRound(g, pill, 10, fill, border);
                int left = pill.X + 9;
                if (!dotColor.IsEmpty)
                {
                    using (var b = new SolidBrush(dotColor))
                        g.FillEllipse(b, left, pill.Y + (ph - 7) / 2, 7, 7);
                    left += 11;
                }
                TextRenderer.DrawText(g, text, TaiTheme.SmallStrong,
                    new Rectangle(left, pill.Y, Math.Max(1, pill.Right - left - 6), ph), textColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            };
            host.Resize += (s, e) => host.Invalidate();
            return host;
        }

        internal static Panel CreateCenteredControl(Control control, int maxWidth)
        {
            var host = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
            control.Dock = DockStyle.None;
            host.Controls.Add(control);
            void LayoutChild()
            {
                int w = control is CheckBox
                    ? control.PreferredSize.Width
                    : Math.Min(maxWidth, Math.Max(48, host.ClientSize.Width - 16));
                int h = control.PreferredSize.Height;
                control.SetBounds((host.ClientSize.Width - w) / 2, Math.Max(0, (host.ClientSize.Height - h) / 2), w, h);
            }
            host.Resize += (s, e) => LayoutChild();
            host.Layout += (s, e) => LayoutChild();
            LayoutChild();
            return host;
        }

        internal static void PaintMatrixFrame(Graphics g, Control host, int headerHeight, int[] dividerYs)
        {
            TaiTheme.Prepare(g);
            g.Clear(TaiTheme.Surface);
            Rectangle rect = new Rectangle(0, 0, host.Width - 1, host.Height - 1);
            TaiTheme.FillRound(g, rect, 6, TaiTheme.Surface, TaiTheme.Border);
            if (headerHeight > 0 && host.Width > 2)
            {
                using (var clip = UIHelper.GetRoundPath(new Rectangle(1, 1, host.Width - 2, headerHeight * 2), 5))
                {
                    var state = g.Save();
                    g.SetClip(new Rectangle(1, 1, host.Width - 2, headerHeight));
                    using (var brush = new SolidBrush(HeaderRowBg))
                        g.FillPath(brush, clip);
                    g.Restore(state);
                }
                using (var pen = new Pen(TaiTheme.Border, 1f))
                    g.DrawLine(pen, 1, headerHeight, host.Width - 2, headerHeight);
            }
            if (dividerYs != null)
            {
                using (var pen = new Pen(TaiTheme.Divider, 1f))
                {
                    foreach (int y in dividerYs)
                        if (y > headerHeight && y < host.Height - 2)
                            g.DrawLine(pen, 10, y, host.Width - 11, y);
                }
            }
        }
    }
}
