using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ADDIN.Commands;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.UI
{
    internal sealed class NativeRepairScan
    {
        internal Face2 Face;
        internal List<LenhMakeHole.RepairHoleGroup> Groups;
    }

    internal sealed class NativeRepairDraft
    {
        internal readonly List<LenhMakeHole.RepairHoleGroup> Groups;
        internal readonly string[] Targets;
        internal NativeRepairDraft(List<LenhMakeHole.RepairHoleGroup> groups)
        { Groups = groups ?? new List<LenhMakeHole.RepairHoleGroup>(); Targets = new string[Groups.Count]; }

        internal bool TryBatch(out List<LenhMakeHole.RepairHoleBatchItem> items, out string message)
        {
            items = new List<LenhMakeHole.RepairHoleBatchItem>();
            for (int i = 0; i < Groups.Count; i++)
            {
                string text = (Targets[i] ?? "").Trim();
                if (text.Length == 0) continue;
                bool slot; double diameter, width, length; string normalized;
                MakeHoleOptions parsed; string parseMessage;
                if (!new MakeHolePageValues { SizeText = text.Replace("×", "x") }.TryGetOptions(out parsed, out parseMessage) ||
                    !LenhMakeHole.TryParseRepairTargetText(parsed.HoleSizeText, out slot, out diameter, out width, out length, out normalized) ||
                    !MakeHolePageValues.Positive(diameter) || (slot && (!MakeHolePageValues.Positive(width) || !MakeHolePageValues.Positive(length))))
                { message = "Nhóm " + (i + 1) + ": nhập 4.2 (tròn) hoặc 5x25 (slot); để trống để bỏ qua."; return false; }
                var group = Groups[i];
                // Preserve entered precision when a confirmation reopens the draft.
                normalized = slot ? parsed.LooseType : diameter.ToString("0.###############", CultureInfo.InvariantCulture);
                items.Add(new LenhMakeHole.RepairHoleBatchItem {
                    SourceEquivalentDiameterMm = group.EquivalentDiameterMm, SourceWidthMm = group.WidthMm,
                    SourceHeightMm = group.HeightMm, SourceCount = group.Count, SourceDisplayText = group.DisplayText,
                    RepairAsLoose = slot, RepairDiameterMm = diameter, RepairSlotWidthMm = width,
                    RepairSlotLengthMm = length, RepairInputText = normalized });
            }
            message = items.Count == 0 ? "Nhập kích thước mới trực tiếp vào cột Repair trong bảng." :
                "Sẵn sàng: Repair " + items.Count + " nhóm" +
                (Groups.Count > items.Count ? ", bỏ qua " + (Groups.Count - items.Count) + " nhóm để trống." : ".") + " Bấm ✓.";
            return items.Count > 0;
        }
    }


    // Display overlays identify the scanned loops without changing the selected
    // source face, feature colors, geometry or the document's saved state.
    internal sealed class NativeRepairHolePreview : IDisposable
    {
        private readonly List<Edge> edges = new List<Edge>();
        private readonly Action redraw;
        internal int EdgeCount { get { return edges.Count; } }
        internal NativeRepairHolePreview(Action redraw) { this.redraw = redraw; }
        internal void Show(LenhMakeHole.RepairHoleGroup group)
        {
            Clear(false);
            if (group != null)
            {
                foreach (var candidate in group.Candidates)
                {
                    if (candidate == null) continue;
                    foreach (var edge in candidate.Edges)
                    {
                        if (edge == null || edges.Any(previous => ReferenceEquals(previous, edge) || previous.Equals(edge))) continue;
                        try { edge.Display(4, 1.0, 0.35, 0.0, true); edges.Add(edge); }
                        catch (COMException) { } catch (InvalidComObjectException) { }
                    }
                }
            }
            Refresh();
        }
        internal void Clear(bool refresh = true)
        {
            bool hadEdges = edges.Count > 0;
            foreach (var edge in edges)
            {
                try { edge.Display(4, 1.0, 0.35, 0.0, false); }
                catch (COMException) { } catch (InvalidComObjectException) { }
            }
            edges.Clear();
            if (refresh && hadEdges) Refresh();
        }
        private void Refresh()
        {
            try { redraw?.Invoke(); }
            catch (COMException) { } catch (InvalidComObjectException) { }
        }
        public void Dispose() { Clear(); }
    }

    internal sealed class NativeRepairHoleTable : NativeResultTableHost
    {
        private const int RepairColumn = 4;
        internal readonly DataGridView Grid = CreateGrid("RepairHoleGrid", false);
        internal event Action<RepairHoleRowViewModel> RowActivated;
        internal event Action<RepairHoleRowViewModel, string> InputChanged;

        private bool loading;
        private TextBoxBase editor;
        private RepairHoleRowViewModel editingRow;
        private NativeRepairEditorKeys editorKeys;

        internal NativeRepairHoleTable()
        {
            Column(Grid, "Type", "Loại", 42);
            Column(Grid, "Current", "Hiện tại", 61);
            Column(Grid, "Count", "SL", 30);
            Column(Grid, "Recommendation", "RCM", 64);
            Grid.Columns.Add(new DataGridViewTextBoxColumn {
                Name = "Repair", HeaderText = "Repair", SortMode = DataGridViewColumnSortMode.NotSortable,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 70, MaxInputLength = 80,
                DefaultCellStyle = new DataGridViewCellStyle {
                    BackColor = Color.FromArgb(255, 252, 225), ForeColor = Color.FromArgb(15, 23, 42),
                    SelectionBackColor = Color.FromArgb(255, 244, 190), SelectionForeColor = Color.FromArgb(15, 23, 42),
                    Alignment = DataGridViewContentAlignment.MiddleCenter }
            });
            Grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            Grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            Grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            Grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

            var examples = new Label { Dock = DockStyle.Top, Height = 41, TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 0, 0, 0), ForeColor = Color.FromArgb(13, 53, 96),
                Text = "Lỗ tròn   4.2 → Ø4.2 mm\r\nLỗ slot   5x25 → Slot 5×25 mm" };
            var guide = new Label { Dock = DockStyle.Bottom, Height = 40, TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(3, 0, 0, 0),
                Text = "Bấm dòng để tô sáng lỗ trên 3D.\r\nNhập cột Repair (mm). Để trống để bỏ qua." };
            Controls.Add(Grid);
            Controls.Add(guide);
            Controls.Add(examples);

            Grid.CurrentCellChanged += (sender, args) => ActivateCurrentRow();
            Grid.CellClick += OnCellClick;
            Grid.CellBeginEdit += (sender, args) => args.Cancel = loading || Released || args.ColumnIndex != RepairColumn;
            Grid.EditingControlShowing += OnEditorShowing;
            Grid.CellEndEdit += OnCellEndEdit;
        }

        internal void LoadRows(IEnumerable<RepairHoleRowViewModel> rows)
        {
            loading = true;
            try
            {
                Grid.CancelEdit();
                DetachEditor();
                Grid.Rows.Clear();
                foreach (var row in rows)
                {
                    int index = Grid.Rows.Add(row.HoleTypeText, row.CurrentSizeText, row.Count,
                        row.RecommendationText, row.RepairInput);
                    Grid.Rows[index].Tag = row;
                    Grid.Rows[index].Cells[3].ToolTipText = row.RecommendationText;
                }
                if (Grid.Rows.Count > 0)
                    Grid.CurrentCell = Grid.Rows[0].Cells[0];
            }
            finally { loading = false; }
            ActivateCurrentRow();
        }

        private void ActivateCurrentRow()
        {
            if (!loading && !Released && Grid.CurrentRow?.Tag is RepairHoleRowViewModel row)
                RowActivated?.Invoke(row);
        }

        private void OnCellClick(object sender, DataGridViewCellEventArgs args)
        {
            if (loading || Released || args.RowIndex < 0 || args.ColumnIndex != RepairColumn ||
                Grid.CurrentCellAddress.Y != args.RowIndex || Grid.IsCurrentCellInEditMode) return;
            Grid.Focus();
            Grid.BeginEdit(true);
        }

        private void OnEditorShowing(object sender, DataGridViewEditingControlShowingEventArgs args)
        {
            DetachEditor();
            if (loading || Released || Grid.CurrentCellAddress.X != RepairColumn ||
                !(args.Control is TextBoxBase text) ||
                !(Grid.CurrentRow?.Tag is RepairHoleRowViewModel row)) return;

            editingRow = row;
            editor = text;
            editor.TextChanged += OnEditorTextChanged;
            editorKeys = new NativeRepairEditorKeys(editor);
        }

        private void OnEditorTextChanged(object sender, EventArgs args)
        {
            if (!loading && !Released && editingRow != null)
                InputChanged?.Invoke(editingRow, editor.Text);
        }

        private void OnCellEndEdit(object sender, DataGridViewCellEventArgs args)
        {
            DetachEditor();
            if (loading || Released || args.ColumnIndex != RepairColumn || args.RowIndex < 0 ||
                args.RowIndex >= Grid.Rows.Count) return;

            // After Esc the cell still holds the previous committed value.
            // Keep the draft aligned whether the edit was committed or undone.
            var displayed = Grid.Rows[args.RowIndex];
            if (displayed.Tag is RepairHoleRowViewModel row)
                InputChanged?.Invoke(row, Convert.ToString(displayed.Cells[RepairColumn].Value, CultureInfo.InvariantCulture));
        }

        private void DetachEditor()
        {
            editorKeys?.Dispose();
            editorKeys = null;
            if (editor != null) editor.TextChanged -= OnEditorTextChanged;
            editor = null;
            editingRow = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DetachEditor();
            base.Dispose(disposing);
        }
    }

    // The native SolidWorks loop can process accelerators before a hosted
    // editor receives its keyboard messages. Route only messages addressed to
    // the active in-cell edit HWND, and only for the lifetime of that edit.
    internal sealed class NativeRepairEditorKeys : IDisposable
    {
        private const int GetMessageHook = 3;
        private const uint KeyDown = 0x0100, DeadChar = 0x0103;
        private static readonly MessageHook Callback = Route;
        [ThreadStatic] private static NativeRepairEditorKeys current;
        [ThreadStatic] private static IntPtr hook;
        private readonly TextBoxBase editor;

        internal NativeRepairEditorKeys(TextBoxBase editor)
        {
            this.editor = editor;
            current = this;
            if (hook == IntPtr.Zero)
                hook = SetWindowsHookEx(GetMessageHook, Callback, IntPtr.Zero, GetCurrentThreadId());
            if (hook == IntPtr.Zero)
                System.Diagnostics.Debug.WriteLine("[REPAIR HOLE INPUT] Keyboard route unavailable, error " + Marshal.GetLastWin32Error());
        }

        private static IntPtr Route(int code, IntPtr wParam, IntPtr lParam)
        {
            var editor = current?.editor;
            if (code == 0 && wParam == new IntPtr(1) && lParam != IntPtr.Zero &&
                editor != null && editor.IsHandleCreated && !editor.IsDisposed)
            {
                var message = Marshal.PtrToStructure<NativeMessage>(lParam);
                if (message.Id >= KeyDown && message.Id <= DeadChar &&
                    message.Window == editor.Handle && GetFocus() == message.Window)
                {
                    // Replace the queued message after capturing it. WinForms
                    // handles navigation/shortcuts, and the native EDIT HWND
                    // receives normal key and character messages exactly once.
                    var consumed = message;
                    consumed.Id = 0; // WM_NULL
                    consumed.WParam = consumed.LParam = IntPtr.Zero;
                    Marshal.StructureToPtr(consumed, lParam, false);
                    try
                    {
                        var formsMessage = Message.Create(message.Window, (int)message.Id, message.WParam, message.LParam);
                        if (!editor.PreProcessMessage(ref formsMessage))
                        {
                            if (message.Id == KeyDown) TranslateMessage(ref message);
                            DispatchMessage(ref message);
                        }
                    }
                    catch (Exception ex)
                    {
                        // A managed exception must never escape a native hook.
                        System.Diagnostics.Debug.WriteLine("[REPAIR HOLE INPUT] " + ex.Message);
                    }
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        public void Dispose()
        {
            if (current != this) return;
            current = null;
            if (hook != IntPtr.Zero && UnhookWindowsHookEx(hook)) hook = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMessage
        {
            internal IntPtr Window;
            internal uint Id;
            internal IntPtr WParam, LParam;
            internal uint Time;
            internal int X, Y;
            internal uint Reserved;
        }

        private delegate IntPtr MessageHook(int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int type, MessageHook callback, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr GetFocus();
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMessage message);
        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref NativeMessage message);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class RepairHolePropertyManagerPage : NativeCommandPropertyManagerPage
    {
        private const int FaceId = 2, ScanId = 3, TableId = 11, ResetId = 14;
        private readonly Func<NativeRepairScan> scan;
        private readonly Action<Face2, List<LenhMakeHole.RepairHoleGroup>, List<LenhMakeHole.RepairHoleBatchItem>> repair;
        private readonly Action resetCache;
        private PropertyManagerPageSelectionbox faceBox;
        private NativeRepairHoleTable tableHost;
        private NativeRepairDraft draft = new NativeRepairDraft(null);
        private Face2 scannedFace, selectedFace;
        private bool selectionPending, readyUpdatePending;
        private Face2 attemptedFace;
        private string scanError;
        private int selectionRequest;
        private int faceSelectionCount = -1;
        private int previousPanelWidth, expandedPanelWidth;
        private NativeRepairHolePreview holePreview;
        private RepairHoleRowViewModel previewRow;
        private int previewRequest;

        internal List<RepairHoleRowViewModel> Rows { get; } = new List<RepairHoleRowViewModel>();

        internal RepairHolePropertyManagerPage(ISldWorks app, Func<NativeRepairScan> scan,
            Action<Face2, List<LenhMakeHole.RepairHoleGroup>, List<LenhMakeHole.RepairHoleBatchItem>> repair,
            Action resetCache, Action<NativeCommandPropertyManagerPage> closed)
            : base(app, "REPAIR HOLE", closed)
        { this.scan = scan; this.repair = repair; this.resetCache = resetCache; }
        protected override bool Supports(int type) { return type == (int)swDocumentTypes_e.swDocPART; }
        protected override bool UsesSelectionBoxes { get { return true; } }
        protected override int SelectionMark(object item, int type)
        { return type == (int)swSelectType_e.swSelFACES && item is Face2 ? 1 : 0; }
        protected override void OnPreparingPage()
        {
            tableHost = new NativeRepairHoleTable { Width = 280, Height = 260 };
            tableHost.RowActivated += OnPreviewRow;
            tableHost.InputChanged += OnRowInputChanged;
            holePreview = new NativeRepairHolePreview(() => {
                if (Same(App.ActiveDoc, Model)) Model.GraphicsRedraw2();
            });
            previousPanelWidth = Model.GetFeatureManagerWidth();
            int minimumWidth = (int)Math.Ceiling(360.0 * tableHost.DeviceDpi / 96.0);
            if (previousPanelWidth > 0 && previousPanelWidth < minimumWidth && Model.SetFeatureManagerWidth(minimumWidth) == 0)
                expandedPanelWidth = Model.GetFeatureManagerWidth();
        }
        protected override void BuildControls()
        {
            // Picking the face scans it at once; the button only repeats the scan.
            var source = Group(1, "1. Mặt cần Repair");
            faceBox = Selection(source, FaceId, "Mặt phẳng", 1, swSelectType_e.swSelFACES);
            Button(source, ScanId, "Quét lại");

            var targets = Group(10, "2. Kích thước Repair (mm)");
            var tableWindow = (PropertyManagerPageWindowFromHandle)Control(targets, TableId,
                swPropertyManagerPageControlType_e.swControlType_WindowFromHandle, "Bảng Repair",
                "Bấm dòng để tô sáng lỗ trên 3D. Nhập kích thước trực tiếp vào cột Repair.");
            tableWindow.Height = 205;
            // The supported native HWND host needs no additional COM registration.
            if (!tableWindow.SetWindowHandlex64(tableHost.Handle.ToInt64()))
                throw new InvalidOperationException("Không mở được bảng nhập Repair.");

            Button(targets, ResetId, "Xóa bảng");
        }
        protected override void OnShown()
        {
            faceSelectionCount = -1;
            faceBox.SetSelectionFocus();
            RequestFaceRefresh();
        }
        private Face2 ReadSelectedFace()
        {
            // In SW2024, querying ItemCount on the selection widget alongside
            // a WindowFromHandle host can terminate SOLIDWORKS. This command
            // accepts exactly one face, so read the sole model pick instead.
            if (faceSelectionCount == 0 || faceSelectionCount > 1) return null;
            var manager = Manager;
            if (manager == null || manager.GetSelectedObjectCount2(-1) != 1) return null;
            var face = manager.GetSelectedObject6(1, -1) as Face2;
            var surface = face == null ? null : face.GetSurface() as Surface;
            return surface != null && surface.IsPlane() ? face : null;
        }
        private void PopulateRows()
        {
            ++previewRequest;
            previewRow = null;
            holePreview?.Clear();
            Rows.Clear();
            for (int i = 0; i < draft.Groups.Count; i++)
            {
                var group = draft.Groups[i];
                string recommendation = (group.RecommendedDisplayText ?? "").Replace("Ø", "").Trim();
                Rows.Add(new RepairHoleRowViewModel {
                    Group = group, HoleTypeText = group.IsSlotFamily ? "Slot" : "Méo",
                    CurrentSizeText = group.IsSlotFamily
                        ? group.SeedSlotWidthMm.ToString("0.##", CultureInfo.InvariantCulture) + "x" + group.SeedSlotLengthMm.ToString("0.##", CultureInfo.InvariantCulture)
                        : "Ø" + group.EquivalentDiameterMm.ToString("0.00", CultureInfo.InvariantCulture),
                    Count = group.Count, RecommendationText = recommendation.Length == 0 ? "-" : recommendation,
                    RepairInput = draft.Targets[i] ?? "" });
            }
            tableHost.LoadRows(Rows);
        }

        private void OnRowInputChanged(RepairHoleRowViewModel row, string input)
        {
            if (!Interactive || selectionPending) return;
            int index = Rows.IndexOf(row);
            if (index < 0 || index >= draft.Targets.Length) return;

            string value = input ?? "";
            if (row.RepairInput == value) return;
            row.RepairInput = draft.Targets[index] = value;

            // Cache edits synchronously but update the native PMP after the
            // keyboard callback returns. Accept/close reads only this draft.
            if (readyUpdatePending) return;
            readyUpdatePending = true;
            tableHost.BeginInvoke((Action)(() => {
                readyUpdatePending = false;
                UpdateReady();
            }));
        }

        private void ClearScan()
        {
            scannedFace = null; scanError = null; draft = new NativeRepairDraft(null);
            PopulateRows(); resetCache?.Invoke();
        }

        private void OnPreviewRow(RepairHoleRowViewModel row)
        {
            if (!Interactive || selectionPending || scannedFace == null || row == previewRow || !Rows.Contains(row)) return;
            previewRow = row;
            int request = ++previewRequest;
            tableHost.BeginInvoke((Action)(() => {
                if (!Interactive || selectionPending || request != previewRequest || !ContextMatches()) return;
                if (!Rows.Contains(row)) return;
                try { holePreview.Show(row.Group); }
                catch (COMException ex) { System.Diagnostics.Debug.WriteLine("[REPAIR HOLE PREVIEW] " + ex.Message); }
                catch (InvalidComObjectException) { }
            }));
        }

        // Reads the hole groups of the selected face into the table. An expected
        // failure goes to the page message, not to a dialog: the user may have
        // clicked a face without holes on the way to the right one.
        private void RunScan()
        {
            ClearScan();
            attemptedFace = selectedFace;
            try
            {
                var result = scan();
                if (result == null || result.Face == null || result.Groups == null || result.Groups.Count == 0)
                    throw new InvalidOperationException("Không tìm thấy nhóm lỗ cần Repair trên mặt này.");
                if (!Same(result.Face, selectedFace)) throw new InvalidOperationException("Mặt đã chọn thay đổi trong khi quét; hãy chọn lại.");
                scannedFace = result.Face; draft = new NativeRepairDraft(result.Groups);
                PopulateRows();
            }
            catch (InvalidOperationException ex) { scanError = ex.Message; }
        }
        internal void RestoreDraft(Face2 face, List<LenhMakeHole.RepairHoleGroup> groups,
            List<LenhMakeHole.RepairHoleBatchItem> items)
        {
            if (!Interactive) return;
            if (selectionPending)
            {
                tableHost.BeginInvoke((Action)(() => {
                    if (Interactive && !selectionPending) RestoreDraft(face, groups, items);
                }));
                return;
            }
            Handle(() => {
                if (selectionPending || !Same(face, selectedFace)) return;
                scannedFace = face; draft = new NativeRepairDraft(groups);
                for (int i = 0; i < draft.Groups.Count; i++)
                {
                    var group = draft.Groups[i];
                    var item = items.FirstOrDefault(x => x.SourceEquivalentDiameterMm == group.EquivalentDiameterMm &&
                        x.SourceWidthMm == group.WidthMm && x.SourceHeightMm == group.HeightMm &&
                        x.SourceCount == group.Count && x.SourceDisplayText == group.DisplayText);
                    draft.Targets[i] = item == null ? "" : item.RepairInputText;
                }
                PopulateRows();
            });
        }
        public override void OnButtonPress(int id)
        {
            Handle(() => {
                if (id == ResetId) { ClearScan(); faceBox.SetSelectionFocus(); return; }
                if (id != ScanId) return;
                if (selectionPending || selectedFace == null) throw new InvalidOperationException("Chọn một mặt phẳng trước khi quét.");
                RunScan();
            });
        }
        public override void OnSelectionboxListChanged(int id, int count)
        {
            if (!Interactive || id != FaceId) return;
            faceSelectionCount = count;
            RequestFaceRefresh();
        }
        private void RequestFaceRefresh()
        {
            if (!Interactive) return;
            int request = ++selectionRequest;
            selectionPending = true; selectedFace = null; UpdateReady();
            // Read model selection after the native selection callback has returned.
            tableHost.BeginInvoke((Action)(() => {
                if (!Interactive || request != selectionRequest) return;
                Handle(() => {
                    selectedFace = ReadSelectedFace(); selectionPending = false;
                    if (scannedFace != null && !Same(scannedFace, selectedFace)) ClearScan();
                    // No confirmation click: a newly picked face is scanned here, once.
                    if (selectedFace == null) attemptedFace = null;
                    else if (scannedFace == null && !Same(attemptedFace, selectedFace)) RunScan();
                });
            }));
        }
        public override bool OnSubmitSelection(int id, object item, int type, ref string text)
        {
            if (Closing || id != FaceId || SelectionMark(item, type) != 1) return false;
            try { var surface = ((Face2)item).GetSurface() as Surface; return surface != null && surface.IsPlane(); }
            catch { return false; }
        }
        protected override bool Validate(out string message)
        {
            if (selectionPending) { message = "Đang đọc mặt đã chọn…"; return false; }
            if (scannedFace == null || !Same(scannedFace, selectedFace))
            { message = selectedFace != null && scanError != null ? scanError : "Chọn 1 mặt phẳng có lỗ cần Repair."; return false; }
            List<LenhMakeHole.RepairHoleBatchItem> items;
            return draft.TryBatch(out items, out message);
        }
        protected override Action CaptureAccepted()
        {
            string message;
            if (!Validate(out message)) throw new InvalidOperationException(message);
            List<LenhMakeHole.RepairHoleBatchItem> items;
            if (!draft.TryBatch(out items, out message)) throw new InvalidOperationException(message);
            var face = scannedFace; var groups = draft.Groups;
            return () => repair(face, groups, items);
        }
        protected override void OnReleased(bool accepted)
        {
            ++previewRequest; previewRow = null;
            holePreview?.Dispose(); holePreview = null;
            ++selectionRequest; selectionPending = false;
            Rows.Clear();
            if (tableHost != null)
            {
                tableHost.RowActivated -= OnPreviewRow;
                tableHost.InputChanged -= OnRowInputChanged;
                tableHost.Release();
                tableHost.Dispose();
            }
            if (previousPanelWidth > 0 && expandedPanelWidth > 0 && Same(App.ActiveDoc, Model) && Model.GetFeatureManagerWidth() == expandedPanelWidth)
                Model.SetFeatureManagerWidth(previousPanelWidth);
            tableHost = null; faceBox = null;
            selectedFace = scannedFace = attemptedFace = null; scanError = null; draft = new NativeRepairDraft(null);
            if (!accepted) resetCache?.Invoke();
        }
    }
}
