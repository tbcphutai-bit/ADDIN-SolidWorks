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
        private readonly Label assembly = new Label();
        private readonly Label breakdown = new Label();
        private readonly CheckBox show3d = new CheckBox();
        private readonly Button rerun = new Button();
        private readonly Button exportCsv = new Button();
        private readonly Button advanced = new Button();
        private readonly Button cancel = new Button();
        private readonly ToolTip tips = new ToolTip();
        private readonly FlowLayoutPanel bar = new FlowLayoutPanel();
        private bool updating;
        private bool busy;
        private bool hasReport;
        private bool advancedOpen;
        private CheckHoleUiCounts currentCounts;
        private string currentRuleNotice;

        public event EventHandler RerunRequested;
        public event EventHandler ExportRequested;
        public event EventHandler AdvancedRequested;
        public event EventHandler CancelRequested;
        public event Action<bool> PreviewVisibilityRequested;

        public bool PreviewVisible { get { return show3d.Checked; } }

        public CheckHoleProductionHeader()
        {
            Font = new Font("Segoe UI", 9F);
            BackColor = TaiTheme.Surface;
            ForeColor = TaiTheme.Text;
            Dock = DockStyle.Fill;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0, 0, 0, 4);
            Padding = new Padding(1, 2, 1, 2);

            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.AutoSize = true;
            root.ColumnCount = 1;
            root.RowCount = 5;
            root.Margin = Padding.Empty;
            root.Padding = Padding.Empty;
            root.ColumnStyles.Clear();
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            for (int i = 0; i < root.RowCount; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            assembly.AutoSize = false;
            assembly.Dock = DockStyle.Fill;
            assembly.Height = 19;
            assembly.AutoEllipsis = true;
            assembly.Margin = new Padding(0, 0, 0, 2);
            root.Controls.Add(assembly, 0, 0);

            headline.AutoSize = true;
            headline.TextAlign = ContentAlignment.MiddleLeft;
            headline.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            headline.Text = "Chưa có kết quả kiểm tra";
            headline.Margin = new Padding(0, 0, 0, 3);
            root.Controls.Add(headline, 0, 1);

            breakdown.AutoSize = true;
            breakdown.Font = new Font("Segoe UI", 8.5F);
            breakdown.Margin = new Padding(0, 0, 0, 3);
            root.Controls.Add(breakdown, 0, 2);

            guidance.AutoSize = true;
            guidance.TextAlign = ContentAlignment.MiddleLeft;
            guidance.ForeColor = TaiTheme.TextMuted;
            guidance.Font = new Font("Segoe UI", 8.5F);
            guidance.Margin = new Padding(0, 0, 0, 4);
            guidance.Text = "Mở Assembly và nhấn Check Hole.";
            root.Controls.Add(guidance, 0, 3);

            bar.Dock = DockStyle.Fill;
            bar.AutoSize = true;
            bar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bar.Margin = new Padding(0, 2, 0, 2);
            bar.Padding = Padding.Empty;
            bar.WrapContents = true;
            root.Controls.Add(bar, 0, 4);

            show3d.Text = "Hiện dấu 3D";
            show3d.Checked = true;
            show3d.AutoSize = true;
            show3d.Margin = new Padding(0, 4, 4, 0);
            show3d.CheckedChanged += (s, e) =>
            {
                if (updating) return;
                Action<bool> handler = PreviewVisibilityRequested;
                if (handler != null) handler(show3d.Checked);
            };
            bar.Controls.Add(show3d);

            ConfigureButton(rerun, "Kiểm tra lại");
            ConfigureButton(exportCsv, "Xuất CSV");
            ConfigureButton(advanced, "Nâng cao ▾");
            ConfigureButton(cancel, "Hủy");
            rerun.Click += (s, e) => Raise(RerunRequested);
            exportCsv.Click += (s, e) => Raise(ExportRequested);
            advanced.Click += (s, e) => Raise(AdvancedRequested);
            cancel.Click += (s, e) => CancelRequested?.Invoke(this, EventArgs.Empty);
            bar.Controls.Add(rerun);
            bar.Controls.Add(exportCsv);
            bar.Controls.Add(advanced);
            bar.Controls.Add(cancel);

            tips.SetToolTip(show3d, "Hiện hoặc ẩn các dấu tạm trên khung nhìn 3D.");
            tips.SetToolTip(advanced, "Công cụ kiểm tra kỹ thuật, quy tắc và tùy chọn cũ.");
            SetCounts(null, null);
            SetBusy(false);
        }

        private static void ConfigureButton(Button button, string title)
        {
            button.Text = title;
            button.AutoSize = true;
            button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            button.Padding = new Padding(4, 1, 4, 1);
            button.Margin = new Padding(1, 1, 2, 1);
            button.Height = 26;
            button.FlatStyle = FlatStyle.System;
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
            exportCsv.Enabled = hasReport && !isBusy;
            exportCsv.Visible = hasReport && advancedOpen;
            advanced.Enabled = !isBusy;
            cancel.Visible = isBusy;
            show3d.Enabled = !isBusy;
        }

        public void SetCounts(CheckHoleUiCounts counts, string assemblyName, string ruleNotice = null, double seconds = 0)
        {
            hasReport = counts != null;
            currentCounts = counts;
            currentRuleNotice = ruleNotice;
            assembly.Text = assemblyName ?? "";
            tips.SetToolTip(assembly, assembly.Text);
            headline.Text = counts == null ? "Chưa có kết quả kiểm tra"
                : string.Format("{0} NG · {1} cần xem", counts.TotalNg, counts.Review);
            tips.SetToolTip(headline, seconds > 0 ? "Thời gian kiểm tra " + seconds.ToString("0.00") + " s" : "");
            breakdown.Text = hasReport ? CheckHoleUiPolicy.Breakdown(counts) : "";
            UpdateDetailVisibility();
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

        public void SetAdvancedOpen(bool open)
        {
            advancedOpen = open;
            advanced.Text = open ? "Nâng cao ▴" : "Nâng cao ▾";
            UpdateDetailVisibility();
            SetBusy(busy);
        }

        private void UpdateDetailVisibility()
        {
            assembly.Visible = advancedOpen && assembly.Text.Length > 0;
            breakdown.Visible = advancedOpen && hasReport;
            if (currentCounts?.PartialCoverage == true)
                guidance.Text = "Phạm vi quét chưa đầy đủ.";
            else if (!advancedOpen && currentCounts?.Unverified > 0)
                guidance.Text = currentCounts.Unverified + " chưa xác minh";
            else
                guidance.Text = advancedOpen ? currentRuleNotice ?? "" : "";
            guidance.Visible = guidance.Text.Length > 0;
        }

        private void UpdateConstraintWidths()
        {
            int width = Math.Max(80, ClientSize.Width - Padding.Horizontal - 2);
            foreach (Label label in new[] { headline, breakdown, guidance, assembly })
                label.MaximumSize = new Size(width, 0);
            bar.MaximumSize = new Size(width, 0);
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
