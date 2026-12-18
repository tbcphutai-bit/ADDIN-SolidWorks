using System;
using System.Drawing;
using System.Windows.Forms;
using ADDIN.UI;

namespace ADDIN.Commands
{
    /// <summary>
    /// A small, stand-alone WinForms header to embed above the existing result grid.
    /// Does NOT fetch SOLIDWORKS data or make NG decisions.
    /// Only one user-facing checkbox remains: show transient 3D markers.
    /// The owning CheckHoleResultsForm wires these events to existing actions.
    /// </summary>
    internal sealed class CheckHoleProductionHeader : UserControl
    {
        private readonly Label headline = new Label();
        private readonly Label guidance = new Label();
        private readonly CheckBox show3d = new CheckBox();
        private readonly ModernButton rerun = new ModernButton { Kind = ModernButtonKind.Primary };
        private readonly ModernButton advanced = new ModernButton { Kind = ModernButtonKind.Standard };
        private readonly ModernButton cancel = new ModernButton { Kind = ModernButtonKind.Standard };
        private readonly ToolTip tips = new ToolTip();
        private readonly TableLayoutPanel root = new TableLayoutPanel();
        private readonly FlowLayoutPanel bar = new FlowLayoutPanel();
        private bool updating;
        private bool busy;
        private bool hasReport;

        public event EventHandler RerunRequested;
        public event EventHandler AdvancedRequested;
        public event EventHandler CancelRequested;
        public event Action<bool> PreviewVisibilityRequested;

        public bool PreviewVisible { get { return show3d.Checked; } }

        public CheckHoleProductionHeader()
        {
            Font = TaiTheme.Small;
            BackColor = TaiTheme.Surface;
            ForeColor = TaiTheme.Text;
            Dock = DockStyle.Fill;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0, 0, 0, 4);
            Padding = new Padding(1, 2, 1, 2);

            root.Dock = DockStyle.Top;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.Margin = Padding.Empty;
            root.Padding = Padding.Empty;
            root.ColumnStyles.Clear();
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            for (int i = 0; i < root.RowCount; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            headline.AutoSize = true;
            headline.TextAlign = ContentAlignment.MiddleLeft;
            headline.Font = TaiTheme.Title;
            headline.Text = "Chưa có kết quả kiểm tra";
            headline.Margin = new Padding(0, 0, 0, 3);
            root.Controls.Add(headline, 0, 0);

            guidance.AutoSize = true;
            guidance.TextAlign = ContentAlignment.MiddleLeft;
            guidance.ForeColor = TaiTheme.TextMuted;
            guidance.Font = TaiTheme.Small;
            guidance.Margin = new Padding(0, 0, 0, 4);
            guidance.Text = "Mở Assembly và nhấn Check Hole.";
            root.Controls.Add(guidance, 0, 1);

            bar.Dock = DockStyle.Fill;
            bar.AutoSize = true;
            bar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bar.Margin = new Padding(0, 2, 0, 2);
            bar.Padding = Padding.Empty;
            bar.WrapContents = true;
            root.Controls.Add(bar, 0, 2);

            show3d.Text = "Hiện dấu 3D";
            show3d.Checked = true;
            show3d.AutoSize = true;
            show3d.Margin = new Padding(0, 7, 8, 0);
            show3d.CheckedChanged += (s, e) =>
            {
                if (updating) return;
                Action<bool> handler = PreviewVisibilityRequested;
                if (handler != null) handler(show3d.Checked);
            };
            bar.Controls.Add(show3d);

            ConfigureButton(rerun, "Kiểm tra lại");
            ConfigureButton(advanced, "Nâng cao ▾");
            ConfigureButton(cancel, "Hủy");
            rerun.Click += (s, e) => Raise(RerunRequested);
            advanced.Click += (s, e) => Raise(AdvancedRequested);
            cancel.Click += (s, e) => CancelRequested?.Invoke(this, EventArgs.Empty);
            bar.Controls.Add(rerun);
            bar.Controls.Add(advanced);
            bar.Controls.Add(cancel);

            tips.SetToolTip(show3d, "Hiện hoặc ẩn các dấu tạm trên khung nhìn 3D.");
            SetCounts(null);
            SetBusy(false);
        }

        private static void ConfigureButton(ModernButton button, string title)
        {
            button.Text = title;
            button.Font = TaiTheme.SmallStrong;
            button.AutoSize = true;
            button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            button.MinimumSize = new Size(0, 30);
            button.Padding = new Padding(8, 1, 8, 1);
            button.Margin = new Padding(0, 0, 6, 4);
        }

        private void Raise(EventHandler handler)
        {
            if (busy || handler == null) return;
            handler(this, EventArgs.Empty);
        }

        public void SetBusy(bool isBusy)
        {
            busy = isBusy;
            rerun.Enabled = !isBusy;
            advanced.Enabled = !isBusy;
            cancel.Visible = isBusy;
            show3d.Enabled = !isBusy;
        }

        public void SetCounts(CheckHoleUiCounts counts, double seconds = 0, int? ngRows = null)
        {
            hasReport = counts != null;
            headline.Text = counts == null ? "Chưa có kết quả kiểm tra"
                : string.Format("{0} dòng NG · {1} vị trí cần xem", ngRows ?? counts.TotalNg, counts.Review);
            tips.SetToolTip(headline, seconds > 0 ? "Thời gian kiểm tra " + seconds.ToString("0.00") + " s" : "");
            guidance.Text = counts?.PartialCoverage == true ? "Phạm vi quét chưa đầy đủ."
                : counts?.Unverified > 0 ? "Dữ liệu chưa xác minh nằm trong Nâng cao." : "";
            guidance.Visible = guidance.Text.Length > 0;
            UpdateConstraintWidths();
            SetBusy(busy);
        }

        public void SetNotice(string message)
        {
            if (!hasReport && !string.IsNullOrWhiteSpace(message))
            {
                headline.Text = message;
                guidance.Text = "";
                guidance.Visible = false;
                UpdateConstraintWidths();
            }
        }

        private void UpdateConstraintWidths()
        {
            int width = Math.Max(80, ClientSize.Width - Padding.Horizontal - 2);
            headline.MaximumSize = new Size(width, 0);
            guidance.MaximumSize = new Size(width, 0);
            bar.MaximumSize = new Size(width, 0);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            if (root == null) return base.GetPreferredSize(proposedSize);
            int width = proposedSize.Width > 0 ? proposedSize.Width : ClientSize.Width;
            var content = root.GetPreferredSize(new Size(Math.Max(1, width - Padding.Horizontal), 0));
            return new Size(content.Width + Padding.Horizontal, content.Height + Padding.Vertical);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateConstraintWidths();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tips.Dispose();
            base.Dispose(disposing);
        }

        public void SetPreviewVisibleSilently(bool value)
        {
            updating = true;
            try { show3d.Checked = value; }
            finally { updating = false; }
        }
    }
}
