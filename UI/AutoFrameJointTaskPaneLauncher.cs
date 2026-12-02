using System;
using System.Drawing;
using System.Windows.Forms;
using ADDIN.Commands.AutoFrameJoint;
using ADDIN.UI;

namespace ADDIN
{
    /// <summary>
    /// One TaskPane launch tile for the native Auto Frame Joint selection PMP.
    /// All geometry and SOLIDWORKS API work stays in AutoFrameJointCommandEntry.
    /// Do not modify the existing TaskPane Designer, Check Hole or Mirror.
    /// </summary>
    public partial class BomTaskPaneControl
    {
        private ModernButton btnAutoFrameJoint;
        private bool autoFrameJointOpenQueued;

        private void EnsureAutoFrameJointButton()
        {
            if (btnAutoFrameJoint != null || tabModelMacroPage == null)
                return;

            btnAutoFrameJoint = new ModernButton
            {
                Name = "btnAutoFrameJoint",
                Text = "Giao góc Frame",
                Subtitle = "Chọn 2 Frame · Xem trước · Cắt",
                Kind = ModernButtonKind.Tile,
                Icon = TaiIcon.Assembly,
                Tone = ModernButtonTone.Accent,
                Size = new Size(180, 44),
                AutoSize = false,
                Enabled = false,
                TabIndex = 33
            };

            // Defer Open() out of WinForms ModernButton.Click (WM_LBUTTONUP / first-time
            // Accessibility load) so the TaskPane button finishes releasing capture and
            // focus cleanly before SOLIDWORKS creates and shows the native PropertyManagerPage.
            btnAutoFrameJoint.Click += (sender, args) =>
            {
                if (IsDisposed || Disposing || solidWorksClosing || autoFrameJointOpenQueued)
                    return;

                Action launch = () =>
                {
                    autoFrameJointOpenQueued = false;
                    if (IsDisposed || Disposing || solidWorksClosing)
                        return;
                    RunAddinCommand(btnAutoFrameJoint.Text, () =>
                    {
                        if (!CanRunModelMacro(btnAutoFrameJoint))
                            return;
                        try
                        {
                            AutoFrameJointCommandEntry.Open(swApp);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Trace.WriteLine(
                                "[AFJ-LAUNCH] " + ex.ToString());
                            MessageBox.Show(this,
                                "Không thể mở Auto Frame Joint: " + ex.Message,
                                "Auto Frame Joint",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                    });
                };

                if (IsHandleCreated)
                {
                    autoFrameJointOpenQueued = true;
                    try { BeginInvoke(launch); }
                    catch
                    {
                        autoFrameJointOpenQueued = false;
                        throw;
                    }
                }
                else
                {
                    launch();
                }
            };

            tabModelMacroPage.Controls.Add(btnAutoFrameJoint);
            SetBomCommandToolTip(btnAutoFrameJoint,
                "Chọn Frame A và Frame B trong Assembly. " +
                "Mở PropertyManager để chọn Frame A/B, phân tích dài/ngắn " +
                "và xem bản sao hình học hiện tại. Chưa mô phỏng vết cắt, không sửa Part.");
        }
    }
}
