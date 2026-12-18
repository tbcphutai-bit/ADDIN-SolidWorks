using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Helpers
{
    public class SlotSchemeOverride : IDisposable
    {
        private static readonly string[] SlotTypes = { "holeslot", "cboreslot", "csinkslot" };
        private const string SchemeSubKeyName = "SlotDimScheme";
        private const string CurrentValueName = "current_value";
        // Verified on SOLIDWORKS 2024 (32.5.0): "0" = Arc Center to Arc Center, "1" = Overall (Arc Tangent to Arc Tangent).
        private const string OverallSchemeValue = "1";
        private const int OverallSchemeButtonId = 54810;
        private const string CenterSchemeButtonText = "Scheme1";
        private const string OverallSchemeButtonText = "Scheme2";
        private const int SwCommandPmCancel = -1;
        private const int SwCommandPmOk = -2;
        private const int GwlStyle = -16;
        private const int WsVisible = 0x10000000;
        private const int WsDisabled = 0x08000000;
        private const uint WmCommand = 0x0111;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private SlotSchemeOverride()
        {
        }

        /// <summary>
        /// Sets the Hole Wizard slot dimension scheme default to Overall ("1") without rolling back.
        /// SOLIDWORKS reads this from Hole Wizard\&lt;slotType&gt;\SlotDimScheme\current_value (REG_SZ).
        /// </summary>
        public static bool TryApplyOverallDefault(ISldWorks swApp, out string diagnostic)
        {
            diagnostic = string.Empty;
            if (swApp == null)
            {
                diagnostic = "[Registry] swApp is null.";
                return false;
            }

            try
            {
                string revStr = swApp.RevisionNumber();
                if (string.IsNullOrEmpty(revStr) || !revStr.Contains("."))
                {
                    diagnostic = string.Format(CultureInfo.InvariantCulture, "[Registry] Failed to parse revision number: '{0}'", revStr);
                    return false;
                }

                int major;
                if (!int.TryParse(revStr.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major))
                {
                    diagnostic = string.Format(CultureInfo.InvariantCulture, "[Registry] Invalid major revision: '{0}'", revStr);
                    return false;
                }

                int swYear = 1992 + major;
                string basePath = string.Format(CultureInfo.InvariantCulture, @"Software\SolidWorks\SOLIDWORKS {0}\Hole Wizard", swYear);
                var updated = new List<string>(SlotTypes.Length);

                foreach (string slotType in SlotTypes)
                {
                    string fullPath = string.Format(CultureInfo.InvariantCulture, @"{0}\{1}\{2}", basePath, slotType, SchemeSubKeyName);
                    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(fullPath, true))
                    {
                        if (key != null)
                        {
                            key.SetValue(CurrentValueName, OverallSchemeValue, RegistryValueKind.String);
                            updated.Add(slotType);
                        }
                    }
                }

                if (updated.Count == 0)
                {
                    diagnostic = string.Format(CultureInfo.InvariantCulture, "[Registry] SW{0} ({1}) could not update SlotDimScheme\\current_value.", major, revStr);
                    return false;
                }

                diagnostic = string.Format(CultureInfo.InvariantCulture, "[Registry] SW{0} ({1}) SlotDimScheme\\current_value=1 applied for: {2}", major, revStr, string.Join(" ", updated));
                return true;
            }
            catch (Exception ex)
            {
                diagnostic = string.Format(CultureInfo.InvariantCulture, "[Registry] Unexpected error updating SlotDimScheme: {0} - {1}", ex.GetType().Name, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Kept for existing callers wrapping HoleWizard5 in a using block.
        /// Applies Overall ("1") persistently without reverting back on Dispose.
        /// </summary>
        public static SlotSchemeOverride TrySetOverallScheme(ISldWorks swApp, out string diagnostic)
        {
            return TryApplyOverallDefault(swApp, out diagnostic) ? new SlotSchemeOverride() : null;
        }

        /// <summary>
        /// HoleWizard5 ignores SlotDimScheme and always creates slots using Scheme1 (Center-to-Center).
        /// Opens Edit Definition on the newly created slot feature, selects Scheme2 (Overall), and accepts.
        /// </summary>
        public static bool TryEnsureSlotFeatureOverallScheme(ISldWorks swApp, ModelDoc2 model, Feature feature, out string diagnostic)
        {
            diagnostic = string.Empty;
            if (swApp == null || model == null || feature == null)
            {
                diagnostic = "[SlotScheme] Missing swApp, model, or feature.";
                return false;
            }

            if (swApp.ActiveDoc == null || swApp.IsSame(swApp.ActiveDoc, model) != (int)swObjectEquality.swObjectSame)
            {
                diagnostic = "[SlotScheme] Skipped FeatEditDef because target model is not active.";
                return false;
            }

            if (IsCommandUiActive(swApp))
            {
                diagnostic = "[SlotScheme] Skipped FeatEditDef because another PropertyManager is active.";
                return false;
            }

            IntPtr frameHwnd = GetFrameHandle(swApp);
            if (frameHwnd == IntPtr.Zero)
            {
                diagnostic = "[SlotScheme] SolidWorks frame HWND unavailable.";
                return false;
            }

            bool openedEdit = false;
            try
            {
                model.ClearSelection2(true);
                if (!feature.Select2(false, 0))
                {
                    diagnostic = "[SlotScheme] Failed to select slot feature for FeatEditDef.";
                    return false;
                }

                model.FeatEditDef();
                openedEdit = true;

                IntPtr scheme2Hwnd = IntPtr.Zero;
                int ctrlId = 0;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    scheme2Hwnd = FindScheme2Button(frameHwnd, out ctrlId);
                    if (scheme2Hwnd != IntPtr.Zero)
                    {
                        break;
                    }
                    Application.DoEvents();
                    Thread.Sleep(30);
                }

                if (scheme2Hwnd == IntPtr.Zero)
                {
                    diagnostic = "[SlotScheme] Scheme2 button not found in Hole Wizard PropertyManager.";
                    return false;
                }

                IntPtr parentHwnd = GetParent(scheme2Hwnd);
                if (parentHwnd == IntPtr.Zero)
                {
                    diagnostic = "[SlotScheme] Scheme2 button parent HWND unavailable.";
                    return false;
                }

                // Scheme2 behaves like an idempotent radio button; sending BN_CLICKED keeps it selected.
                SendMessage(parentHwnd, WmCommand, new IntPtr(ctrlId), scheme2Hwnd);
                bool accepted = swApp.RunCommand(SwCommandPmOk, string.Empty);

                for (int attempt = 0; attempt < 8 && IsCommandUiActive(swApp); attempt++)
                {
                    Application.DoEvents();
                    Thread.Sleep(30);
                }

                bool stillActive = IsCommandUiActive(swApp);
                if (!accepted || stillActive)
                {
                    diagnostic = string.Format(CultureInfo.InvariantCulture, "[SlotScheme] Failed to accept Scheme2 edit (accepted={0}, stillActive={1}).", accepted, stillActive);
                    return false;
                }

                openedEdit = false;
                diagnostic = string.Format(CultureInfo.InvariantCulture, "[SlotScheme] Switched slot feature to Scheme2/Overall (ctrlId={0}).", ctrlId);
                return true;
            }
            catch (Exception ex)
            {
                diagnostic = string.Format(CultureInfo.InvariantCulture, "[SlotScheme] Error switching slot feature to Overall: {0} - {1}", ex.GetType().Name, ex.Message);
                return false;
            }
            finally
            {
                if (openedEdit && IsCommandUiActive(swApp))
                {
                    try { swApp.RunCommand(SwCommandPmCancel, string.Empty); } catch { }
                }
                try { model.ClearSelection2(true); } catch { }
            }
        }

        public void Dispose()
        {
            // Intentionally does not revert SlotDimScheme\current_value so Overall stays the default.
        }

        private static bool IsCommandUiActive(ISldWorks swApp)
        {
            try
            {
                int command;
                string title;
                bool uiActive;
                swApp.GetRunningCommandInfo(out command, out title, out uiActive);
                return uiActive;
            }
            catch
            {
                return false;
            }
        }

        private static IntPtr GetFrameHandle(ISldWorks swApp)
        {
            try
            {
                var frame = swApp.Frame() as IFrame;
                if (frame == null)
                {
                    return IntPtr.Zero;
                }
                long hwnd64 = frame.GetHWndx64();
                return hwnd64 != 0 ? new IntPtr(hwnd64) : new IntPtr(frame.GetHWnd());
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private static IntPtr FindScheme2Button(IntPtr frameHwnd, out int ctrlId)
        {
            IntPtr exactMatch = IntPtr.Zero;
            int exactId = 0;
            IntPtr fallbackMatch = IntPtr.Zero;
            int fallbackId = 0;
            var scheme1Parents = new HashSet<IntPtr>();
            var scheme2Candidates = new List<KeyValuePair<IntPtr, int>>();

            EnumChildWindows(frameHwnd, (h, lp) =>
            {
                string cls = ReadClassName(h);
                if (!cls.Equals("Button", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                string txt = ReadWindowText(h);
                if (txt.Equals(CenterSchemeButtonText, StringComparison.Ordinal))
                {
                    scheme1Parents.Add(GetParent(h));
                }
                else if (txt.Equals(OverallSchemeButtonText, StringComparison.Ordinal))
                {
                    int style = GetWindowLong(h, GwlStyle);
                    if ((style & WsVisible) != 0 && (style & WsDisabled) == 0)
                    {
                        scheme2Candidates.Add(new KeyValuePair<IntPtr, int>(h, GetDlgCtrlID(h)));
                    }
                }
                return true;
            }, IntPtr.Zero);

            foreach (var candidate in scheme2Candidates)
            {
                IntPtr parent = GetParent(candidate.Key);
                if (!scheme1Parents.Contains(parent))
                {
                    continue;
                }

                if (candidate.Value == OverallSchemeButtonId)
                {
                    exactMatch = candidate.Key;
                    exactId = candidate.Value;
                    break;
                }

                if (fallbackMatch == IntPtr.Zero)
                {
                    fallbackMatch = candidate.Key;
                    fallbackId = candidate.Value;
                }
            }

            if (exactMatch != IntPtr.Zero)
            {
                ctrlId = exactId;
                return exactMatch;
            }

            ctrlId = fallbackId;
            return fallbackMatch;
        }

        private static string ReadClassName(IntPtr hWnd)
        {
            var sb = new StringBuilder(64);
            GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string ReadWindowText(IntPtr hWnd)
        {
            var sb = new StringBuilder(64);
            GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }
    }
}
