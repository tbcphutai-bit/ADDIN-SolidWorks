using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        internal bool ShowInResultsWindow { get; set; }
        internal Action<bool> ResultsWindowVisibilityChanged { get; set; }
        private bool closeResultsWindowAfterRun;

        private void PublishValidationResult(string text)
        {
            if (ShowInResultsWindow) EnsureResultsForm();
            PublishResultText(text);
            OpenResultsWindow();
        }

        private void OpenResultsWindow()
        {
            if (!ShowInResultsWindow || resultsForm == null || resultsForm.IsDisposed) return;
            if (resultsForm.WindowState == FormWindowState.Minimized)
                resultsForm.WindowState = FormWindowState.Normal;
            if (resultsForm.Visible) return;

            IntPtr owner = IntPtr.Zero;
            try { owner = new IntPtr((swApp?.Frame() as IFrame)?.GetHWndx64() ?? 0); }
            catch (COMException) { }

            var screen = owner == IntPtr.Zero ? Screen.FromPoint(Cursor.Position) : Screen.FromHandle(owner);
            resultsForm.PrepareForResultsWindow(screen.WorkingArea);
            if (owner == IntPtr.Zero) resultsForm.Show();
            else resultsForm.Show(new ResultsWindowOwner(owner));
            if (resultsForm?.Visible == true) ResultsWindowVisibilityChanged?.Invoke(true);
        }

        private sealed class ResultsWindowOwner : IWin32Window
        {
            internal ResultsWindowOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; }
        }
    }
}
