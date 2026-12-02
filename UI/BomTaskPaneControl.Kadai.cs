// Isolated Kadai UI integration: no edits to existing command implementation.
using System;
using System.Windows.Forms;
using ADDIN.UI;

namespace ADDIN
{
    public partial class BomTaskPaneControl
    {
        private ModernButton btnKadai;
        private KadaiForm kadaiForm;

        private void EnsureKadaiMacroButton()
        {
            if (tabModelMacroPage == null || btnKadai != null) return;
            btnKadai = new ModernButton { Name = "btnKadai", Text = "Kadai", TabStop = true,
                Subtitle = "Assembly · Preview 3D", Kind = ModernButtonKind.Tile, Icon = TaiIcon.Curve,
                Tone = ModernButtonTone.Accent, AutoSize = false, Visible = true };
            BindAddinCommand(btnKadai, btnKadai_Click);
            tabModelMacroPage.Controls.Add(btnKadai);
            SetBomCommandToolTip(btnKadai, "Kadai: bố trí, Preview 3D và tạo bộ chi tiết trong thư mục mới.");
        }

        private void btnKadai_Click(object sender, EventArgs e)
        {
            if (solidWorksClosing || IsDisposed || Disposing || !CanRunModelMacro(btnKadai)) return;
            if (kadaiForm != null && !kadaiForm.IsDisposed)
            {
                if (kadaiForm.WindowState == FormWindowState.Minimized) kadaiForm.WindowState = FormWindowState.Normal;
                kadaiForm.Activate(); return;
            }
            kadaiForm = new KadaiForm(swApp);
            if (btnKadai != null) btnKadai.Selected = true;
            kadaiForm.FormClosed += (s, args) =>
            {
                if (!((KadaiForm)s).IsApplying) kadaiForm = null;
                if (btnKadai != null && !btnKadai.IsDisposed) btnKadai.Selected = false;
            };
            kadaiForm.Show(this);
        }

        private void CloseKadaiForm()
        {
            if (kadaiForm != null && !kadaiForm.IsDisposed) kadaiForm.Close();
            kadaiForm = null;
            if (btnKadai != null && !btnKadai.IsDisposed) btnKadai.Selected = false;
        }
    }
}
