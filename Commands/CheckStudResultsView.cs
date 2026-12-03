using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using ADDIN.UI;

namespace ADDIN.Commands
{
    internal sealed class CheckStudResultsView : UserControl
    {
        private readonly Label summary = new Label { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
        private readonly Label notice = new Label { AutoSize = true, ForeColor = TaiTheme.TextMuted, Margin = new Padding(0, 0, 0, 4) };
        private readonly Button rerun = new Button { Text = "Kiểm tra lại", AutoSize = true };
        private readonly Button cancel = new Button { Text = "Hủy", AutoSize = true };
        private readonly DataGridView grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
            BackgroundColor = TaiTheme.Surface, BorderStyle = BorderStyle.None, AutoGenerateColumns = false };
        private Action<CheckStudInterference.Issue> locate;

        public bool CancelRequested { get; private set; }

        public CheckStudResultsView(Action run)
        {
            BackColor = TaiTheme.Surface;
            ForeColor = TaiTheme.Text;
            Font = new Font("Segoe UI", 9F);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(4) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(layout);
            summary.Font = new Font(Font, FontStyle.Bold);
            layout.Controls.Add(summary, 0, 0);
            layout.Controls.Add(notice, 0, 1);
            var actions = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, Dock = DockStyle.Fill };
            actions.Controls.Add(rerun);
            actions.Controls.Add(cancel);
            layout.Controls.Add(actions, 0, 2);
            rerun.Click += (s, e) => run();
            cancel.Click += (s, e) => CancelRequested = true;
            var source = new DataGridViewTextBoxColumn { Name = "Source", HeaderText = "Vị trí NG", MinimumWidth = 60,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill };
            var target = new DataGridViewTextBoxColumn { Name = "Target", HeaderText = "Chi tiết", MinimumWidth = 65,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill };
            var amount = new DataGridViewTextBoxColumn { Name = "Amount", HeaderText = "Sai lệch", Width = 82 };
            grid.Columns.AddRange(source, target, amount);
            grid.CellClick += (s, e) => Activate(e.RowIndex);
            grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.Handled = e.SuppressKeyPress = true;
                Activate(grid.CurrentRow?.Index ?? -1);
            };
            layout.Controls.Add(grid, 0, 3);
            SizeChanged += (s, e) => summary.MaximumSize = notice.MaximumSize = new Size(Math.Max(60, ClientSize.Width - 12), 0);
        }

        public void BeginScan()
        {
            CancelRequested = false;
            locate = null;
            summary.Text = "Đang kiểm tra スタッド…";
            SetNotice(null);
            grid.Rows.Clear();
            grid.Visible = false;
            rerun.Visible = false;
            cancel.Visible = true;
            Refresh();
        }

        public void SetResult(CheckStudInterference.Result result, Action<CheckStudInterference.Issue> locateIssue, string sketchNotice)
        {
            locate = locateIssue;
            var checkedItems = new List<string>();
            if (result.Studs > 0) checkedItems.Add(result.Studs + " スタッド");
            if (result.LayoutPointsChecked > 0) checkedItems.Add(result.LayoutPointsChecked + " điểm Sketch");
            if (checkedItems.Count > 0) summary.Text = result.Issues.Count + " NG · " + string.Join(" · ", checkedItems);
            else if (result.LayoutPointsUnverified > 0) summary.Text = "Chưa xác minh hàng rãnh";
            else summary.Text = result.Incomplete == 0 ? "Không tìm thấy スタッド" : "Chưa xác nhận được スタッド";

            var notices = new List<string>();
            if (result.Issues.Exists(issue => issue.OutsideSlotMm.HasValue)) notices.Add("Lệch bố trí theo Sketch M5x15 STUD.");
            if (result.LayoutPointsUnverified > 0) notices.Add(result.LayoutPointsUnverified + " điểm Sketch chưa ghép được hàng rãnh.");
            int unpaired = result.Issues.Count(issue => !issue.OutsideSlotMm.HasValue && issue.SlotCenter == null);
            if (unpaired > 0) notices.Add(unpaired + " NG chưa ghép rãnh.");
            if (!string.IsNullOrEmpty(sketchNotice)) notices.Add(sketchNotice);
            if (result.Incomplete > 0) notices.Add("Có " + result.Incomplete + " mục chưa kiểm tra được.");
            if (notices.Count == 0 && checkedItems.Count > 0 && result.Issues.Count == 0) notices.Add("Không phát hiện NG ở các vị trí đã kiểm tra.");
            SetNotice(string.Join(" ", notices));
            foreach (var issue in result.Issues)
            {
                string value = issue.OutsideSlotMm.HasValue
                    ? issue.OutsideSlotMm.Value.ToString("0.###", CultureInfo.CurrentCulture) + " mm"
                    : issue.VolumeMm3.ToString("0.######", CultureInfo.CurrentCulture) + " mm³";
                bool notPaired = !issue.OutsideSlotMm.HasValue && issue.SlotCenter == null;
                string target = (notPaired ? "Chưa ghép · " : "") + LayoutTargetLabel(issue.Target);
                int index = grid.Rows.Add(issue.Source, target, value);
                var row = grid.Rows[index];
                row.Tag = issue;
                if (issue.OutsideSlotMm.HasValue)
                    foreach (DataGridViewCell cell in row.Cells)
                        cell.ToolTipText = issue.Detail + Environment.NewLine + "Vượt biên lắp rãnh " + value;
                else
                    foreach (DataGridViewCell cell in row.Cells)
                        cell.ToolTipText = issue.Source + " → " + issue.Target + Environment.NewLine + "Va chạm " + value +
                            (notPaired ? Environment.NewLine + "Chưa ghép được rãnh tương ứng." : "");
            }
            grid.ClearSelection();
            grid.Visible = result.Issues.Count > 0;
            FinishScan();
        }

        private static string LayoutTargetLabel(string occurrence)
        {
            // Keep the recognizable part suffix and its instance number in a narrow Task Pane.
            int instance = occurrence.LastIndexOf('-');
            int suffix = instance > 0 ? occurrence.LastIndexOf('-', instance - 1) : -1;
            return occurrence.Substring(suffix + 1);
        }

        public void Fail(string message)
        {
            summary.Text = "Kiểm tra スタッド chưa hoàn tất";
            SetNotice(message);
            FinishScan();
        }

        public void Block(string message)
        {
            summary.Text = "Chưa bắt đầu kiểm tra スタッド";
            SetNotice(message);
            FinishScan();
        }

        public void SetNotice(string text)
        {
            notice.Text = text ?? string.Empty;
            notice.Visible = !string.IsNullOrEmpty(text);
        }

        private void FinishScan()
        {
            rerun.Visible = true;
            cancel.Visible = false;
        }

        private void Activate(int index)
        {
            if (index >= 0 && index < grid.Rows.Count && grid.Rows[index].Tag is CheckStudInterference.Issue issue)
                locate?.Invoke(issue);
        }
    }
}
