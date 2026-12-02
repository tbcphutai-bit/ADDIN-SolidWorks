using System;
using System.Windows.Forms;
using ADDIN.Commands.CircleFaceTubeLayout;
using ADDIN.Commands.Kadai;

namespace ADDIN.UI
{
    internal sealed class KadaiTubeOptionsPanel : UserControl
    {
        private readonly CheckBox useTubes = new CheckBox { Text = "Tạo ống và cắt gân", AutoSize = true };
        private readonly CheckBox alignToBase = new CheckBox { Text = "Hai chiều dài · Căn chung một đầu theo base", AutoSize = true };
        private readonly CheckBox autoCount = new CheckBox { Text = "Tự tính số ống", AutoSize = true };
        private readonly ComboBox spacing = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly NumericUpDown count = Number(2, 150, 24, 0);
        private readonly NumericUpDown shortCount = Number(1, 149, 13, 0);
        private readonly NumericUpDown longCount = Number(1, 149, 13, 0);
        private readonly NumericUpDown diameter = Number(2.1m, 500, 20, 2);
        private readonly NumericUpDown wall = Number(.1m, 100, 2.6m, 2);
        private readonly NumericUpDown margin = Number(0, 500, 4, 2);
        private readonly NumericUpDown clearance = Number(0, 25, .1m, 2);
        private readonly NumericUpDown seatDepth = Number(.05m, 499.99m, 2, 2);

        internal event EventHandler OptionsChanged;

        internal KadaiTubeOptionsPanel()
        {
            Dock = DockStyle.Fill;
            AutoScroll = true;
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2 };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            Controls.Add(grid);
            autoCount.Checked = true;
            spacing.Items.AddRange(new object[] { "Tiếp xúc ở đầu nhỏ", "Chia đều ở hai đầu" });
            spacing.SelectedIndex = 0;
            AddWide(grid, useTubes);
            var fields = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            AddWide(grid, fields);
            AddWide(fields, alignToBase);
            var baseHint = new Label { Text = "Lấy chiều dài từ base. Đầu chung nhô 5 mm khỏi mép đế.", AutoSize = true };
            AddWide(fields, baseHint);
            AddWide(fields, autoCount);
            var spacingLabel = AddRow(fields, "Cách bố trí", spacing);
            var countLabel = AddRow(fields, "Số ống", count);
            var shortLabel = AddRow(fields, "Số ống ngắn", shortCount);
            var longLabel = AddRow(fields, "Số ống dài", longCount);
            AddRow(fields, "Đường kính ngoài (mm)", diameter);
            AddRow(fields, "Chiều dày thành ống (mm)", wall);
            AddRow(fields, "Lề bố trí trên panel (mm)", margin);
            AddRow(fields, "Độ sâu rãnh đặt ống (mm)", seatDepth);
            AddRow(fields, "Chừa thêm bán kính cắt (mm)", clearance);

            void RefreshInputs()
            {
                bool grouped = alignToBase.Checked;
                fields.Visible = useTubes.Checked;
                autoCount.Visible = !grouped;
                spacingLabel.Visible = spacing.Visible = countLabel.Visible = count.Visible = !grouped && !autoCount.Checked;
                baseHint.Visible = shortLabel.Visible = shortCount.Visible = longLabel.Visible = longCount.Visible = grouped;
            }
            foreach (var toggle in new[] { useTubes, alignToBase, autoCount })
                toggle.CheckedChanged += (sender, args) => { RefreshInputs(); OptionsChanged?.Invoke(this, EventArgs.Empty); };
            spacing.SelectedIndexChanged += (sender, args) => OptionsChanged?.Invoke(this, EventArgs.Empty);
            foreach (var input in new[] { count, shortCount, longCount, diameter, wall, margin, clearance, seatDepth })
            {
                input.ValueChanged += (sender, args) => OptionsChanged?.Invoke(this, EventArgs.Empty);
                input.TextChanged += (sender, args) => OptionsChanged?.Invoke(this, EventArgs.Empty);
            }
            RefreshInputs();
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

        private static NumericUpDown Number(decimal min, decimal max, decimal value, int decimals) =>
            new NumericUpDown { Minimum = min, Maximum = max, Value = value, DecimalPlaces = decimals, Dock = DockStyle.Fill };

        private static void AddWide(TableLayoutPanel grid, Control control)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(control, 0, row);
            grid.SetColumnSpan(control, 2);
        }

        private static Label AddRow(TableLayoutPanel grid, string label, Control control)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var caption = new Label { Text = label, Anchor = AnchorStyles.Left, AutoSize = true };
            grid.Controls.Add(caption, 0, row);
            grid.Controls.Add(control, 1, row);
            return caption;
        }
    }
}
