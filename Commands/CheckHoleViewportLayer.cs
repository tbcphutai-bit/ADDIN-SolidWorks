using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ADDIN.Commands
{
    // One click-through, non-activating layer owned by the SOLIDWORKS frame.
    // Its pixels are drawn at the model view's client coordinates.
    internal sealed class CheckHoleViewportLayer : NativeWindow, IDisposable
    {
        internal readonly IntPtr Owner;
        private bool shown;

        internal CheckHoleViewportLayer(IntPtr owner)
        {
            Owner = owner;
            CreateHandle(new CreateParams { Parent = owner, Style = unchecked((int)0x80000000),
                ExStyle = 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080 });
        }

        internal static bool GetViewport(IntPtr view, out Rectangle client, out Point screenOrigin)
        {
            client = Rectangle.Empty;
            screenOrigin = Point.Empty;
            if (view == IntPtr.Zero || !IsWindowVisible(view)
                || !GetClientRect(view, out NativeRect rect) || rect.Right < 30 || rect.Bottom < 30
                || !ClientToScreen(view, ref screenOrigin)) return false;
            client = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return true;
        }

        internal static IntPtr Root(IntPtr window) => GetAncestor(window, 2);
        internal static bool IsForeground(IntPtr owner) => owner != IntPtr.Zero && Root(GetForegroundWindow()) == owner;

        internal void Present(Bitmap bitmap, Point screen)
        {
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) throw new InvalidOperationException("Không tạo được lớp dấu 3D.");
            IntPtr dib = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                var info = new BitmapHeader { Size = 40, Width = bitmap.Width, Height = -bitmap.Height, Planes = 1, Bits = 32 };
                dib = CreateDIBSection(dc, ref info, 0, out IntPtr buffer, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || buffer == IntPtr.Zero) throw new InvalidOperationException("Không tạo được bộ đệm dấu 3D.");
                old = SelectObject(dc, dib);
                var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int bytes = bitmap.Width * 4;
                    if (data.Stride == bytes) CopyMemory(buffer, data.Scan0, (UIntPtr)(bytes * bitmap.Height));
                    else
                        for (int y = 0; y < bitmap.Height; ++y)
                            CopyMemory(IntPtr.Add(buffer, y * bytes), IntPtr.Add(data.Scan0, y * data.Stride), (UIntPtr)bytes);
                }
                finally { bitmap.UnlockBits(data); }

                var source = Point.Empty;
                var size = bitmap.Size;
                var blend = new AlphaBlend { Alpha = 255, Format = 1 };
                if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref screen, ref size, dc, ref source, 0, ref blend, 2))
                    throw new InvalidOperationException("Không cập nhật được lớp dấu 3D (" + Marshal.GetLastWin32Error() + ").");
                if (!shown) ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
                shown = true;
            }
            finally
            {
                if (old != IntPtr.Zero && old != new IntPtr(-1)) SelectObject(dc, old);
                if (dib != IntPtr.Zero) DeleteObject(dib);
                DeleteDC(dc);
            }
        }

        internal void Hide()
        {
            if (shown && Handle != IntPtr.Zero) ShowWindow(Handle, 0);
            shown = false;
        }

        public void Dispose()
        {
            Hide();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; } // HTTRANSPARENT
            if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; } // MA_NOACTIVATE
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapHeader
        {
            public int Size, Width, Height;
            public short Planes, Bits;
            public int Compression, ImageSize, XResolution, YResolution, ColorsUsed, ColorsImportant;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct AlphaBlend { public byte Operation, Flags, Alpha, Format; }

        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr window,
            IntPtr destination, ref Point origin, ref Size size, IntPtr source, ref Point offset, uint color,
            ref AlphaBlend blend, uint flags);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage,
            out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] private static extern void CopyMemory(IntPtr dest, IntPtr source, UIntPtr length);
    }
}
