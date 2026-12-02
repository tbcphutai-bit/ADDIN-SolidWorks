using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using ADDIN.Commands;
using ADDIN.Commands.AutoFrameJoint;
using ADDIN.Commands.CircleFaceTubeLayout;
using SolidWorks.Interop.sldworks;

namespace ADDIN
{
    public partial class BomTaskPaneControl
    {
        private enum AddinCommandGroup { None, MakeHole, BendLine, DxfExport }

        private string runningAddinCommand;
        private int addinCommandCompletionDepth;
        private int deferredAddinCommandCount;
        private bool reportingAddinCommandBlock;

        private void BindAddinCommand(Button button, EventHandler handler, AddinCommandGroup group = AddinCommandGroup.None)
        {
            button.Click += (sender, args) => RunAddinCommand(button.Text, () => handler(sender, args), group);
        }

        internal bool RunAddinCommand(string name, Action action)
        {
            return RunAddinCommand(name, action, AddinCommandGroup.None, true);
        }

        private bool RunAddinCommand(string name, Action action, AddinCommandGroup group = AddinCommandGroup.None,
            bool reportBlocked = true)
        {
            if (IsDisposed || Disposing || solidWorksClosing) return false;
            string active = Volatile.Read(ref runningAddinCommand) ?? ActiveAddinWorkflow(group);
            if (active == null)
                active = Interlocked.CompareExchange(ref runningAddinCommand, name, null);
            if (active != null)
            {
                if (reportBlocked) ReportAddinCommandBlock(active);
                return false;
            }

            try { action(); }
            finally { Volatile.Write(ref runningAddinCommand, null); }
            return true;
        }

        // Native close callbacks clear their page reference before executing accepted
        // work. Keep the command occupied across that handoff and selection restore.
        private void CompleteAddinCommand(Action action)
        {
            Interlocked.Increment(ref addinCommandCompletionDepth);
            try { action(); }
            finally { Interlocked.Decrement(ref addinCommandCompletionDepth); }
        }

        private string ActiveAddinWorkflow(AddinCommandGroup allowed)
        {
            if (addinCommandCompletionDepth != 0 || deferredAddinCommandCount != 0)
                return "Lệnh đang hoàn tất";
            if (drawingBomCommandInProgress) return "Drawing BOM";
            if (nativeModelCommandPage != null) return "Lệnh trong PropertyManager";
            if (autoSplinePage != null) return "Auto Spline";
            if (allowed != AddinCommandGroup.MakeHole && (nativeMakeHolePage != null ||
                makeHolePatternQueued || makeHolePatternPosted || makeHoleNativePatternActive || makeHoleNativeResetPending ||
                makeHoleCommand?.HasPendingHybridPattern == true))
                return "Make hole";
            if (CreateMirrorPartPackage.IsCommandActive) return "Mirror Part";
            if (AutoFrameJointCommandEntry.IsCommandActive) return "Giao góc Frame";
            if (CircleFaceTubeLayoutCommandEntry.IsOpen) return "Tạo ống 架台";
            if (HasCommandWindow(kadaiForm) || kadaiForm?.IsApplying == true) return "Kadai";
            if (HasCommandWindow(bendCheckWindow)) return "Check chấn";
            if (allowed != AddinCommandGroup.BendLine && vCutPropertySetupCommand != null) return "Set bend line";
            if (HasCommandWindow(dxfCheckForm)) return "Check DXF";
            if (HasCommandWindow(bomDxfReviewForm)) return "Kiểm tra DXF đã xuất";
            if (allowed != AddinCommandGroup.DxfExport && bomDxfExportOpen) return "Xuất DXF";
            if (HasCommandWindow(dxfBomDrawingReviewForm)) return "So DXF với bản vẽ";
            if (HasCommandWindow(samePartReviewForm)) return "Same";
            if (HasCommandWindow(balloonReviewForm)) return "Check Balloon";
            if (HasCommandWindow(drawingBomReviewForm)) return "Check Drawing";
            if (actions?.HasActiveCheckReview == true) return "Kết quả kiểm tra BOM";
            if (addinSettings?.IsSaving == true) return "Lưu Settings";
            return null;
        }

        private static bool HasCommandWindow(Form form)
        {
            return form != null && !form.IsDisposed;
        }

        private void ReportAddinCommandBlock(string active)
        {
            // Updating the SOLIDWORKS status bar can itself dispatch messages.
            if (reportingAddinCommandBlock) return;
            reportingAddinCommandBlock = true;
            try
            {
                var frame = swApp?.Frame() as IFrame;
                frame?.SetStatusBarText("TAI TOOL · " + active + ". Hãy hoàn tất hoặc hủy lệnh trước khi chạy lệnh khác.");
            }
            catch (COMException) { }
            catch (InvalidComObjectException) { }
            finally { reportingAddinCommandBlock = false; }
        }
    }
}
