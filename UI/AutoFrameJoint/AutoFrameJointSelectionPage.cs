using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace ADDIN.UI.AutoFrameJoint
{
    /// <summary>
    /// Native SOLIDWORKS PropertyManager Page for selecting EXACTLY two distinct
    /// Part component occurrences inside a single unified SelectionBox.
    ///
    /// Native Part cuts are delegated only after explicit OK closes the page; no Save.
    /// Read-only analyzer and parametric KEEP / KEEP-CUT previews belong to backend.
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class AutoFrameJointSelectionPage : StandardOleMarshalObject, PropertyManagerPage2Handler9
    {
        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr hWnd);

        private const int GroupSelection = 100;
        private const int BoxFrames = 101;
        private const int GroupActions = 105;
        private const int GroupOptions = 106;
        private const int ButtonCutP1 = 107;
        private const int CheckShowRemoved = 109;
        private const int ComboEqualLengthCover = 112;
        private const int ButtonClearSelection = 113;
        private const int CheckAutoPreview = 114;

        private const int LabelStatus = 104;
        private const int LabelAngle = 121;
        private const int LabelPoint = 122;
        private const int LabelGap = 123;
        private const int LabelJointStatus = 124;
        private const int LabelRole = 125;

        // Single SelectionBox mark (distinct nonzero power of two).
        private const int MarkFrames = 1;

        private const string MessageTitle = "Auto Frame Joint";
        private const string InitialTwoLineMessage =
            "Chọn 2 Frame cần cắt trên mô hình 3D (1: A tím · 2: B vàng).\n" +
            "Bấm \"Xem trước vết cắt\" → kiểm tra → bấm ✓ để cắt.";

        // Remember user's Auto-Preview preference within the current SOLIDWORKS session.
        private static bool rememberedAutoPreview;

        private readonly ISldWorks app;
        private readonly ModelDoc2 assembly;
        private readonly Func<Component2, Component2, string> onAnalyze;
        private readonly Func<Component2, Component2, string> onShowBodies;
        private readonly Func<Component2, Component2, int, string> onPreviewCut;
        private readonly Action onClearPreview;
        // Null return means the selected policy was committed; text means failure.
        private readonly Func<int, string> onEqualLengthCoverChanged;
        private readonly Func<Component2, Component2, string> onApplyCut;
        private readonly Func<string> onSelectionPreviewInvalidated;
        private readonly Action<AutoFrameJointSelectionPage> onClosed;

        private int closeReason;
        private int selectionRevision, committedSelectionRevision, observedSelectionRevision;
        private bool currentPairValidated, applyOnCloseReady;
        private string applyCloseSkipReason;
        private Component2 applyA, applyB;
        private int applySelectionRevision;
        private bool closedActionPending, afterCloseReturned;
        private DSldWorksEvents_Event closedActionEvents;
        private bool closedActionIdleHooked, closedActionIdleObserved, closedActionPosted;
        private int closedActionIdleDepth;
        private System.Windows.Forms.Control closedActionDispatcher;
        private System.Windows.Forms.MethodInvoker pendingClosedAction;

        private PropertyManagerPage2 page;
        private PropertyManagerPageSelectionbox selectionFrames;
        private PropertyManagerPageButton cutP1Button;
        private PropertyManagerPageButton clearSelectionButton;
        private PropertyManagerPageCheckbox autoPreviewCheckbox;
        private PropertyManagerPageCheckbox showRemovedCheckbox;
        private PropertyManagerPageCombobox equalCoverCombobox;
        private readonly List<object> ownedControls = new List<object>();

        private bool autoPreviewEnabled;
        private bool previewEverStarted;
        private bool showRemovedMaterial, previewSucceeded, pendingPresentationRefresh, handlingOptions, mutatingOptionControl;
        private int equalLengthCoverChoice, equalCoverRevision, requestedPreviewCandidate;
        private bool equalCoverUpdatePending, equalCoverCommitFailed;
        private string optionStatusMessage;
        private Component2 equalCoverPairA, equalCoverPairB;
        private int autoPreviewAttemptedRevision = -1;

        // R50: native UI work requires activation, the owner thread and a live epoch.
        private readonly int ownerThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
        private int pageEpoch;
        private volatile bool nativeActivated;
        private volatile bool controlsFaulted;
        private bool showInProgress;
        private bool readyRefreshQueued;
        private bool backendActionQueued;
        private bool initialFocusApplied;
        private bool userInteractedWithPage;
        private bool programmaticFocusOrSelection;
        private bool closeNotified;
        private readonly Dictionary<int, string> cachedStatusText = new Dictionary<int, string>();

        private bool messageUpdatesUnavailable;
        private bool okayButtonUpdatesUnavailable;
        private int okayButtonFailureCount;
        private bool? publishedOkayButtonState;
        private string lastPublishedMessage;

        private volatile bool shown;
        private volatile bool closing;
        private bool handlingAnalyze;
        private bool handlingShowBodies;
        private bool handlingCutPreview;
        private bool handlingClearSelection;
        private bool updatingReadyState;

        // Lightweight WinForms HWND schedules deferred UI work on the owner STA thread.
        // Selection callbacks must never call SOLIDWORKS COM selection/control APIs inline.
        private System.Windows.Forms.Control deferredFocusWindow;
        private System.Windows.Forms.Timer focusGuardTimer;
        private System.Windows.Forms.Timer autoPreviewTimer;
        private int autoPreviewPendingRevision = -1;
        private bool selectionRefreshQueued;
        private bool clearSelectionQueued;
        private bool previewNeedsCleanup;
        private bool previewCandidateSurvivable;
        private bool finishQueued, finishRequested, finishCloseIssued;
        private int selectionCallbackDepth, flowSequence, lastFocusBox;
        private int callbackCount, deferredCount;
        private Component2 committedA, committedB;
        private string committedNameA, committedNameB;

        private readonly List<Component2> initialComponents = new List<Component2>(2);

        // Keep preview/analysis association while the exact same two component occurrences
        // remain selected in the same A/B order. Do not use Name2 as identity.
        private Component2 analyzedA;
        private Component2 analyzedB;
        private string lastAnalysisMessage;
        private string lastPreviewMessage;
        private string[] lastGeometryLines;

        public AutoFrameJointSelectionPage(
            ISldWorks app,
            Func<Component2, Component2, string> onAnalyze,
            Func<Component2, Component2, string> onShowBodies,
            Func<Component2, Component2, int, string> onPreviewCut,
            Action onClearPreview,
            Action<AutoFrameJointSelectionPage> onClosed,
            Func<Component2, Component2, string> onApplyCut = null,
            Func<int, string> onEqualLengthCoverChanged = null,
            Func<string> onSelectionPreviewInvalidated = null)
        {
            this.app = app;
            this.onAnalyze = onAnalyze;
            this.onShowBodies = onShowBodies;
            this.onPreviewCut = onPreviewCut;
            this.onClearPreview = onClearPreview;
            this.onClosed = onClosed;
            this.onApplyCut = onApplyCut;
            this.onEqualLengthCoverChanged = onEqualLengthCoverChanged;
            this.onSelectionPreviewInvalidated = onSelectionPreviewInvalidated;
            this.assembly = app == null ? null : app.ActiveDoc as ModelDoc2;
            this.autoPreviewEnabled = rememberedAutoPreview;
        }

        public bool IsOpen { get { return (shown && !closing) || closedActionPending; } }
        internal bool IsCommandActive => (shown && !closeNotified) || closedActionPending;

        public void Show()
        {
            if (shown) return;
            if (closing)
                throw new InvalidOperationException("Trang đã đóng; hãy tạo phiên Auto Frame Joint mới.");
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != ownerThreadId)
                throw new InvalidOperationException("Auto Frame Joint phải mở trên thread UI đã tạo trang.");
            if (assembly == null || assembly.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY)
                throw new InvalidOperationException("Hãy mở Assembly trước khi dùng Auto Frame Joint.");

            System.Threading.Interlocked.Increment(ref pageEpoch);
            nativeActivated = false;
            controlsFaulted = false;
            cachedStatusText.Clear();
            messageUpdatesUnavailable = false;
            okayButtonUpdatesUnavailable = false;
            okayButtonFailureCount = 0;
            publishedOkayButtonState = null;
            previewCandidateSurvivable = false;
            previewEverStarted = false;
            lastPublishedMessage = null;
            ownedControls.Clear();
            callbackCount = 0;
            deferredCount = 0;
            autoPreviewAttemptedRevision = -1;
            autoPreviewPendingRevision = -1;
            userInteractedWithPage = false;
            initialComponents.Clear();

            int error = 0;
            const int options =
                (int)swPropertyManagerPageOptions_e.swPropertyManagerOptions_OkayButton |
                (int)swPropertyManagerPageOptions_e.swPropertyManagerOptions_CancelButton |
                (int)swPropertyManagerPageOptions_e.swPropertyManagerOptions_LockedPage;
            try
            {
                // Preserve 1 or 2 valid pre-selected Part components before clearing
                // raw selection so SOLIDWORKS never injects unmarked junk on Show2(0).
                CaptureInitialSelection();
                try { assembly.ClearSelection2(true); }
                catch (Exception clearEx) { Trace.WriteLine("[AFJ-SEL] Pre-show ClearSelection2 skipped: " + clearEx.Message); }

                // Move Win32 focus out of the WinForms TaskPane button into SOLIDWORKS
                // before showing the native PropertyManagerPage.
                FocusSolidWorksFrame();

                page = app.CreatePropertyManagerPage("AUTO FRAME JOINT", options, this, ref error)
                    as PropertyManagerPage2;
                if (page == null || error != (int)swPropertyManagerPageStatus_e.swPropertyManagerPage_Okay)
                    throw new InvalidOperationException("Không tạo được PropertyManager Page. Mã lỗi: " + error);

                BuildControls();
                InitializeDeferredFocusWindow();
                if (deferredFocusWindow == null)
                    throw new InvalidOperationException("Không tạo được bộ điều phối UI. Hãy mở lại lệnh.");
                InitializeClosedActionIdleBarrier();

                shown = true;
                showInProgress = true;
                int status;
                try { status = page.Show2(0); }
                finally { showInProgress = false; }
                if (status != (int)swPropertyManagerPageStatus_e.swPropertyManagerPage_Okay)
                    throw new InvalidOperationException("Không hiển thị được PropertyManager. Mã lỗi: " + status);

                Trace.WriteLine("[AFJ-R52-CAPTION] status_channel=PAGE_MESSAGE single_box=True no_runtime_label_writes=True");
                TraceFlow("SHOW", "source=R52_SINGLE_BOX MVID=" + typeof(AutoFrameJointSelectionPage).Assembly.ManifestModule.ModuleVersionId +
                    " preview_callback=" + (onPreviewCut != null) + " preselected=" + initialComponents.Count +
                    " auto_preview=" + autoPreviewEnabled);
                Trace.WriteLine("[AFJ-R50] SHOW epoch=" + pageEpoch + " owner=" + ownerThreadId);
                Trace.WriteLine("[AFJ-R54] CLOSE_POLICY=ALLOW_TEARDOWN_VALID_PAIR_ONLY MVID=" + typeof(AutoFrameJointSelectionPage).Assembly.ManifestModule.ModuleVersionId);

                RestoreInitialSelection();
                if (IsUiLive(pageEpoch) && selectionFrames != null && callbackCount < 2)
                    TrySetSelectionBoxFocus(pageEpoch, "SHOW_SYNC");

                UpdateReadyState();
                QueueInitialFocus();
            }
            catch
            {
                closing = true;
                shown = false;
                nativeActivated = false;
                showInProgress = false;
                System.Threading.Interlocked.Increment(ref pageEpoch);
                DisposeDeferredFocusWindow();
                DetachClosedActionIdleBarrier();
                PropertyManagerPage2 failedPage = page;
                page = null;
                selectionFrames = null;
                cutP1Button = null;
                clearSelectionButton = null;
                autoPreviewCheckbox = null;
                showRemovedCheckbox = null;
                equalCoverCombobox = null;
                ReleaseNativePageControls(failedPage, ownedControls);
                throw;
            }
        }

        private void FocusSolidWorksFrame()
        {
            try
            {
                IFrame frame = app == null ? null : app.Frame() as IFrame;
                if (frame == null) return;
                long rawHandle = frame.GetHWndx64();
                if (rawHandle != 0)
                    SetFocus(new IntPtr(rawHandle));
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-PMP] FocusSolidWorksFrame skipped: " + ex.Message);
            }
        }

        private void SetSolidWorksStatusBar(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return;
            try
            {
                IFrame frame = app == null ? null : app.Frame() as IFrame;
                if (frame != null) frame.SetStatusBarText("Auto Frame Joint · " + text.Replace("\r", " ").Replace("\n", " "));
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-PMP] Status bar update skipped: " + ex.Message);
            }
        }

        private void CaptureInitialSelection()
        {
            initialComponents.Clear();
            if (assembly == null) return;
            try
            {
                SelectionMgr mgr = assembly.SelectionManager as SelectionMgr;
                if (mgr == null) return;
                int count = mgr.GetSelectedObjectCount2(-1);
                if (count <= 0) return;

                var resolved = new List<Component2>(2);
                for (int i = 1; i <= count; i++)
                {
                    Component2 comp = ResolveComponentAt(mgr, i, -1);
                    if (comp == null) continue;
                    ModelDoc2 doc = comp.GetModelDoc2() as ModelDoc2;
                    if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART) continue;

                    bool duplicate = false;
                    for (int k = 0; k < resolved.Count; k++)
                    {
                        if (ConclusivelySame(comp, resolved[k]))
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (duplicate) continue;
                    if (resolved.Count >= 2)
                    {
                        // More than two distinct Parts pre-selected: ambiguous, start clean.
                        resolved.Clear();
                        return;
                    }
                    resolved.Add(comp);
                }

                for (int i = 0; i < resolved.Count; i++)
                    initialComponents.Add(resolved[i]);
            }
            catch (Exception ex)
            {
                initialComponents.Clear();
                Trace.WriteLine("[AFJ-SEL] CaptureInitialSelection skipped: " + ex.Message);
            }
        }

        private void RestoreInitialSelection()
        {
            if (initialComponents.Count == 0 || !IsUiLive(pageEpoch) || assembly == null) return;
            programmaticFocusOrSelection = true;
            try
            {
                SelectionMgr mgr = assembly.SelectionManager as SelectionMgr;
                if (mgr == null) return;
                int restored = 0;
                for (int i = 0; i < initialComponents.Count; i++)
                {
                    Component2 comp = initialComponents[i];
                    if (comp == null) continue;
                    SelectData data = mgr.CreateSelectData();
                    data.Mark = MarkFrames;
                    if (comp.Select4(true, data, false))
                        restored++;
                }
                if (restored > 0)
                {
                    callbackCount = restored;
                    selectionRevision++;
                    TraceFlow("PRESELECT_RESTORED", "count=" + restored);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-SEL] RestoreInitialSelection skipped: " + ex.Message);
            }
            finally
            {
                programmaticFocusOrSelection = false;
                initialComponents.Clear();
            }
        }

        private bool TrySetSelectionBoxFocus(int epoch, string reason)
        {
            // Never dereference a native PMP child-control RCW after Preview/Display3.
            if (previewEverStarted || selectionFrames == null || !IsUiLive(epoch)) return false;
            programmaticFocusOrSelection = true;
            try
            {
                if (selectionFrames.GetSelectionFocus())
                {
                    lastFocusBox = BoxFrames;
                    return true;
                }
                selectionFrames.SetSelectionFocus();
                bool focused = IsUiLive(epoch) && selectionFrames.GetSelectionFocus();
                if (focused) lastFocusBox = BoxFrames;
                TraceFlow("SELECTION_FOCUS", "reason=" + reason + " focused=" + focused);
                return focused;
            }
            catch (Exception ex)
            {
                TraceUiFault("set selection focus (" + reason + ")", ex, false);
                return false;
            }
            finally
            {
                programmaticFocusOrSelection = false;
            }
        }

        private void InitializeDeferredFocusWindow()
        {
            System.Windows.Forms.Control dispatcher = null;
            try
            {
                dispatcher = new System.Windows.Forms.Control();
                IntPtr handle = dispatcher.Handle;
                deferredFocusWindow = dispatcher;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-SEL] Deferred focus unavailable: " + ex);
                if (dispatcher != null) dispatcher.Dispose();
                deferredFocusWindow = null;
            }
        }

        private void InitializeClosedActionIdleBarrier()
        {
            if (closedActionIdleHooked) return;
            closedActionEvents = app as DSldWorksEvents_Event;
            if (closedActionEvents == null)
                throw new InvalidOperationException("SOLIDWORKS idle event is required before opening this page.");
            closedActionEvents.OnIdleNotify += OnNativeIdleForClosedAction;
            closedActionIdleHooked = true;
        }

        private void DetachClosedActionIdleBarrier()
        {
            if (!closedActionIdleHooked) { closedActionEvents = null; return; }
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != ownerThreadId)
            {
                TraceFlow("AFJ_R60_IDLE_GATE", "detach withheld on wrong owner thread");
                return;
            }
            var events = closedActionEvents;
            closedActionIdleHooked = false;
            closedActionEvents = null;
            try { if (events != null) events.OnIdleNotify -= OnNativeIdleForClosedAction; }
            catch (Exception ex) { TraceUiFault("detach closed action idle barrier", ex, false); }
        }

        // SOLIDWORKS reports a genuine idle notification after the native
        // close command settles. This native callback only posts managed work:
        // no model API, active-document switch, Hide, cleanup or event detach.
        private int OnNativeIdleForClosedAction()
        {
            closedActionIdleDepth++;
            try
            {
                if (!closeNotified || !afterCloseReturned || !closedActionPending ||
                    closedActionPosted || pendingClosedAction == null ||
                    System.Threading.Thread.CurrentThread.ManagedThreadId != ownerThreadId) return 0;
                closedActionIdleObserved = true;
                var dispatcher = closedActionDispatcher;
                if (dispatcher == null || dispatcher.IsDisposed || !dispatcher.IsHandleCreated)
                { TraceFlow("AFJ_R60_IDLE_GATE", "idle observed but retained owner dispatcher unavailable; no native work"); return 0; }
                try
                {
                    closedActionPosted = true;
                    dispatcher.BeginInvoke(pendingClosedAction);
                    TraceFlow("AFJ_R60_IDLE_GATE", "native_idle_observed=True posted=True model_work_inside_idle=False");
                }
                catch (Exception ex)
                { closedActionPosted = false; TraceUiFault("post after native idle; no inline fallback", ex, false); }
                return 0;
            }
            finally { closedActionIdleDepth--; }
        }

        private void QueueSelectionRefresh()
        {
            if (!IsUiLive(pageEpoch) || finishRequested) return;
            if (selectionRefreshQueued) return;
            selectionRefreshQueued = true;
            if (!PostUi("selection refresh", delegate
            {
                selectionRefreshQueued = false;
                if (finishRequested) { TryQueueFinish(); return; }
                if (IsBackendBusy()) { TraceFlow("SELECTION_REFRESH_DEFER", "backend busy"); return; }

                int epoch = pageEpoch;
                if (!IsSameDocumentActive() || !IsUiLive(epoch)) return;
                ApplyReadyState();
            })) selectionRefreshQueued = false;
        }

        private void QueueClearSelection()
        {
            if (!IsUiLive(pageEpoch) || finishRequested || clearSelectionQueued) return;
            if (IsBackendBusy() || backendActionQueued)
            {
                TraceFlow("CLEAR_SELECTION_REJECT", "backend busy");
                return;
            }
            clearSelectionQueued = true;
            if (!PostUi("clear selection", delegate
            {
                clearSelectionQueued = false;
                if (finishRequested || IsBackendBusy() || backendActionQueued) return;
                PerformClearSelection();
            })) clearSelectionQueued = false;
        }

        private void PerformClearSelection()
        {
            int epoch = pageEpoch;
            if (!IsUiLive(epoch) || !IsSameDocumentActive() || IsBackendBusy()) return;
            handlingClearSelection = true;
            try
            {
                CancelAutoPreviewTimer();
                if (previewSucceeded || previewNeedsCleanup || lastPreviewMessage != null)
                {
                    if (onSelectionPreviewInvalidated != null)
                        onSelectionPreviewInvalidated();
                }
                if (!IsUiLive(epoch)) return;
                ClearAnalysisResult();
                previewNeedsCleanup = false;
                optionStatusMessage = null;
                autoPreviewAttemptedRevision = -1;
                committedA = null;
                committedB = null;
                committedNameA = null;
                committedNameB = null;
                callbackCount = 0;
                deferredCount = 0;
                currentPairValidated = false;
                selectionRevision++;
                try { assembly.ClearSelection2(true); }
                catch (Exception clearEx) { TraceUiFault("clear selection button", clearEx, false); }
                TraceFlow("CLEAR_SELECTION_DONE", "rev=" + selectionRevision);
            }
            finally
            {
                handlingClearSelection = false;
            }
            if (!IsUiLive(epoch)) return;
            ApplyReadyState();
            TrySetSelectionBoxFocus(epoch, "AFTER_CLEAR_BUTTON");
        }

        private void QueueFinishPage()
        {
            TraceFlow("FINISH_REQUEST", "busy=" + IsBackendBusy() + " backendQueued=" + backendActionQueued);
            if (!IsUiLive(pageEpoch) || finishCloseIssued) return;
            finishRequested = true;
            CancelAutoPreviewTimer();
            TryQueueFinish();
        }

        private void TryQueueFinish()
        {
            if (!finishRequested || finishQueued || finishCloseIssued || !IsUiLive(pageEpoch)) return;
            if (IsBackendBusy() || backendActionQueued)
            {
                TraceFlow("FINISH_WAIT", "request retained until backend returns; no native close inline");
                return;
            }
            finishQueued = true;
            if (!PostUi("finish", delegate
            {
                finishQueued = false;
                if (!finishRequested || finishCloseIssued) return;
                if (IsBackendBusy() || backendActionQueued)
                {
                    TraceFlow("FINISH_WAIT", "backend became busy; request retained");
                    return;
                }
                if (page == null) return;
                if (onApplyCut != null)
                {
                    Component2 currentA, currentB;
                    string selectionReason;
                    if (!TryReadSelection(out currentA, out currentB, out selectionReason, true))
                    {
                        finishRequested = false;
                        TraceFlow("APPLY_FINISH_REJECT", selectionReason);
                        UpdateReadyState();
                        return;
                    }
                }
                finishCloseIssued = true;
                var timer = Stopwatch.StartNew();
                try
                {
                    TraceFlow("FINISH_CLOSE_BEGIN", "OK intent; native Cut runs after page close");
                    page.Close(true);
                    TraceFlow("FINISH_CLOSE_RETURN", "ms=" + timer.ElapsedMilliseconds + " closing=" + closing);
                }
                catch (Exception ex)
                {
                    finishCloseIssued = false;
                    finishRequested = false;
                    TraceUiFault("finish close", ex, false);
                }
            })) finishQueued = false;
        }

        private void CancelFocusGuardTimer()
        {
            var timer = focusGuardTimer;
            focusGuardTimer = null;
            if (timer == null) return;
            try { timer.Stop(); timer.Dispose(); }
            catch (Exception ex) { TraceUiFault("focus guard timer dispose", ex, false); }
        }

        private void CancelAutoPreviewTimer()
        {
            autoPreviewPendingRevision = -1;
            var timer = autoPreviewTimer;
            autoPreviewTimer = null;
            if (timer == null) return;
            try { timer.Stop(); timer.Dispose(); }
            catch (Exception ex) { TraceUiFault("auto preview timer dispose", ex, false); }
        }

        private void DisposeDeferredFocusWindow()
        {
            CancelFocusGuardTimer();
            CancelAutoPreviewTimer();
            System.Windows.Forms.Control dispatcher = deferredFocusWindow;
            deferredFocusWindow = null;
            readyRefreshQueued = false;
            backendActionQueued = false;
            selectionRefreshQueued = false;
            clearSelectionQueued = false;
            finishQueued = false;
            finishRequested = false;
            finishCloseIssued = false;
            if (dispatcher == null) return;
            try { dispatcher.Dispose(); }
            catch (Exception ex) { TraceUiFault("dispatcher dispose", ex, false); }
        }

        private void BuildControls()
        {
            int groupOptions =
                (int)swAddGroupBoxOptions_e.swGroupBoxOptions_Visible |
                (int)swAddGroupBoxOptions_e.swGroupBoxOptions_Expanded;
            int controlOptions =
                (int)swAddControlOptions_e.swControlOptions_Visible |
                (int)swAddControlOptions_e.swControlOptions_Enabled;
            short align =
                (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge;

            // Fixed 2-line initial banner set ONCE before Show2(0) so controls below never jump.
            // During normal 0->1->2 selection, we only update the SOLIDWORKS status bar so
            // SetMessage3 never interrupts or shifts the PMP right as the user clicks Preview.
            try
            {
                bool initialMsgOk = page.SetMessage3(
                    InitialTwoLineMessage,
                    (int)swPropertyManagerPageMessageVisibility.swMessageBoxVisible,
                    (int)swPropertyManagerPageMessageExpanded.swMessageBoxExpand,
                    MessageTitle);
                if (initialMsgOk) lastPublishedMessage = InitialTwoLineMessage;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-R52-CAPTION] PRE_SHOW_MESSAGE_SKIP " + ex.Message);
            }

            PropertyManagerPageGroup selectionGroup = page.AddGroupBox(
                GroupSelection, "1. Chọn 2 Frame (1: A tím · 2: B vàng)", groupOptions)
                as PropertyManagerPageGroup;
            if (selectionGroup == null)
                throw new InvalidOperationException("Không tạo được nhóm chọn Frame.");
            ownedControls.Add(selectionGroup);

            selectionFrames = selectionGroup.AddControl2(
                BoxFrames,
                (short)swPropertyManagerPageControlType_e.swControlType_Selectionbox,
                "Hai Frame giao nhau", align, controlOptions,
                "Click chọn 2 Frame trên 3D (hoặc chọn sẵn trước khi mở lệnh). Click lại Frame cũ để bỏ chọn.")
                as PropertyManagerPageSelectionbox;
            if (selectionFrames != null) ownedControls.Add(selectionFrames);

            // Dedicated action group keeps buttons cleanly separated from the active SelectionBox
            // and initializes them via PropertyManagerPageButton.Caption (matching MakeHole/NativeCommand PMPs).
            PropertyManagerPageGroup actionGroup = page.AddGroupBox(
                GroupActions, "2. Xem trước & Thao tác", groupOptions)
                as PropertyManagerPageGroup;
            if (actionGroup == null)
                throw new InvalidOperationException("Không tạo được nhóm thao tác.");
            ownedControls.Add(actionGroup);

            cutP1Button = actionGroup.AddControl2(
                ButtonCutP1,
                (short)swPropertyManagerPageControlType_e.swControlType_Button,
                "Xem trước vết cắt", align, controlOptions,
                "Tính và hiển thị hình xem trước vết cắt cho 2 Frame đã chọn.")
                as PropertyManagerPageButton;
            if (cutP1Button != null)
            {
                cutP1Button.Caption = "Xem trước vết cắt";
                ownedControls.Add(cutP1Button);
            }

            clearSelectionButton = actionGroup.AddControl2(
                ButtonClearSelection,
                (short)swPropertyManagerPageControlType_e.swControlType_Button,
                "Chọn lại hai Frame", align, controlOptions,
                "Xóa lựa chọn và bản xem trước hiện tại để chọn cặp Frame khác.")
                as PropertyManagerPageButton;
            if (clearSelectionButton != null)
            {
                clearSelectionButton.Caption = "Chọn lại hai Frame";
                ownedControls.Add(clearSelectionButton);
            }

            PropertyManagerPageGroup optionsGroup = page.AddGroupBox(
                GroupOptions, "Tùy chọn", groupOptions)
                as PropertyManagerPageGroup;
            if (optionsGroup == null)
                throw new InvalidOperationException("Không tạo được nhóm tùy chọn.");
            ownedControls.Add(optionsGroup);

            autoPreviewCheckbox = optionsGroup.AddControl2(
                CheckAutoPreview,
                (short)swPropertyManagerPageControlType_e.swControlType_Checkbox,
                "Tự động xem trước khi chọn đủ 2 Frame", align, controlOptions,
                "Mặc định tắt để tránh chờ khi chọn nhầm; bật nếu muốn tự tính xem trước ngay sau khi chọn đủ 2 Frame.")
                as PropertyManagerPageCheckbox;
            if (autoPreviewCheckbox != null) ownedControls.Add(autoPreviewCheckbox);

            showRemovedCheckbox = optionsGroup.AddControl2(
                CheckShowRemoved,
                (short)swPropertyManagerPageControlType_e.swControlType_Checkbox,
                "Hiện phần vật liệu cắt bỏ", align, controlOptions,
                "Bật để xem thêm phần vật liệu sẽ cắt bỏ trên hình xem trước.")
                as PropertyManagerPageCheckbox;
            if (showRemovedCheckbox != null) ownedControls.Add(showRemovedCheckbox);

            equalCoverCombobox = optionsGroup.AddControl2(
                ComboEqualLengthCover,
                (short)swPropertyManagerPageControlType_e.swControlType_Combobox,
                "Bên che khi hai Frame bằng nhau", align, controlOptions,
                "Chỉ dùng khi hai Frame có chiều dài thực bằng nhau. Các cặp khác luôn ưu tiên Frame ngắn che.")
                as PropertyManagerPageCombobox;
            if (equalCoverCombobox != null) ownedControls.Add(equalCoverCombobox);

            if (selectionFrames == null || cutP1Button == null ||
                clearSelectionButton == null || autoPreviewCheckbox == null ||
                showRemovedCheckbox == null || equalCoverCombobox == null)
                throw new InvalidOperationException(
                    "Thiếu một hoặc nhiều điều khiển của PropertyManager.");

            autoPreviewCheckbox.Checked = autoPreviewEnabled;
            showRemovedCheckbox.Checked = false;
            equalCoverCombobox.Style = (int)swPropMgrPageComboBoxStyle_e.swPropMgrPageComboBoxStyle_EditBoxReadOnly;
            equalCoverCombobox.AddItems(new[]
            {
                "Chưa chọn bên che",
                "Frame A che (mục 1 · tím)",
                "Frame B che (mục 2 · vàng)"
            });
            equalCoverCombobox.CurrentSelection = 0;

            selectionFrames.Mark = MarkFrames;
            selectionFrames.SingleEntityOnly = false;
            selectionFrames.AllowMultipleSelectOfSameEntity = false;
            selectionFrames.AllowSelectInMultipleBoxes = false;
            selectionFrames.Height = 46;

            // SOLIDWORKS selection rules:
            // FACES + EDGES + COMPONENTS (without swSelCOMPSDONTOVERRIDE) promotes clicks
            // on any face/edge directly to the owning Part Component occurrence.
            int[] filter =
            {
                (int)swSelectType_e.swSelFACES,
                (int)swSelectType_e.swSelEDGES,
                (int)swSelectType_e.swSelCOMPONENTS
            };
            selectionFrames.SetSelectionFilters(filter);
        }

        private bool IsSameDocumentActive()
        {
            try
            {
                ModelDoc2 current = app.ActiveDoc as ModelDoc2;
                return current != null && assembly != null &&
                    app.IsSame(current, assembly) ==
                        (int)swObjectEquality.swObjectSame;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-PMP] Active document check: " + ex.Message);
                return false;
            }
        }

        // Must be conclusively different. swObjectUnsupported (2) is not
        // a safe basis for permitting two component instances.
        private bool DefinitelyDifferent(Component2 x, Component2 y)
        {
            if (x == null || y == null) return false;
            try
            {
                return app.IsSame(x, y) ==
                    (int)swObjectEquality.swObjectNotSame;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-PMP] Component identity check: " + ex.Message);
                return false;
            }
        }

        private Component2 ResolveComponentAt(SelectionMgr mgr, int oneBasedIndex, int mark)
        {
            if (mgr == null || oneBasedIndex < 1) return null;
            Component2 component = mgr.GetSelectedObjectsComponent4(oneBasedIndex, mark) as Component2;
            if (component != null) return component;
            object selected = mgr.GetSelectedObject6(oneBasedIndex, mark);
            component = selected as Component2;
            if (component != null) return component;
            IEntity entity = selected as IEntity;
            if (entity != null) return entity.GetComponent() as Component2;
            return null;
        }

        /// <summary>
        /// Reads selected Frame components STRICTLY from assembly.SelectionManager.
        /// Never calls IPropertyManagerPageSelectionbox.ItemCount or get_SelectionIndex
        /// because SOLIDWORKS 2024 can invalidate native child-control RCWs after
        /// heavy Preview/Display3 work and crash with AccessViolationException in sldapiu.dll.
        /// </summary>
        private int ReadSelectedComponents(out Component2 first, out Component2 second, out string route)
        {
            RequireDeferredSelectionRead();
            first = null;
            second = null;
            route = "EMPTY";
            if (assembly == null) { TraceFlow("SELECTION_READ_REJECT", "no bound assembly"); return 0; }
            SelectionMgr mgr = assembly.SelectionManager as SelectionMgr;
            if (mgr == null) { TraceFlow("SELECTION_READ_REJECT", "no SelectionMgr"); return 0; }

            var items = new List<Component2>(3);
            int totalCount = 0;

            int markCount = mgr.GetSelectedObjectCount2(MarkFrames);
            if (markCount > 0 && (callbackCount <= 0 || markCount == callbackCount))
            {
                totalCount = markCount;
                route = "MARK_SELECTION_MGR";
                for (int i = 1; i <= markCount; i++)
                {
                    Component2 comp = ResolveComponentAt(mgr, i, MarkFrames);
                    if (comp != null) items.Add(comp);
                }
            }
            else if (markCount > 0 || callbackCount > 0)
            {
                // Fallback if SOLIDWORKS stored items with a different mark.
                int allCount = mgr.GetSelectedObjectCount2(-1);
                if (allCount > 0 && (markCount == 0 || allCount == callbackCount))
                {
                    totalCount = allCount;
                    route = "ALL_MARK_FALLBACK";
                    for (int i = 1; i <= allCount; i++)
                    {
                        Component2 comp = ResolveComponentAt(mgr, i, -1);
                        if (comp != null) items.Add(comp);
                    }
                }
                else if (markCount > 0)
                {
                    totalCount = markCount;
                    route = "MARK_SELECTION_MGR";
                    for (int i = 1; i <= markCount; i++)
                    {
                        Component2 comp = ResolveComponentAt(mgr, i, MarkFrames);
                        if (comp != null) items.Add(comp);
                    }
                }
            }

            if (items.Count >= 1) first = items[0];
            if (items.Count >= 2) second = items[1];

            committedA = first;
            committedB = second;
            committedNameA = DeferredComponentName(first);
            committedNameB = DeferredComponentName(second);
            deferredCount = totalCount;

            TraceFlow("SELECTION_READ", "count=" + totalCount + " resolved=" + items.Count +
                " route=" + route + " A=" + committedNameA + " B=" + committedNameB);
            return totalCount;
        }

        private void TraceSelectionState(bool ready, string reason)
        {
            RequireDeferredSelectionRead();
            Trace.WriteLine("[AFJ-SEL] READY=" + ready + " count=" + deferredCount + " reason=" + reason.Replace("\n", " | "));
            TraceFlow("READY", "ready=" + ready + " deferredCount=" + deferredCount +
                " A=" + committedNameA + " B=" + committedNameB + " reason=" + reason.Replace("\n", " | "));
        }

        /// <summary>
        /// When deepCheck=false, only query selection box/marks and COM identities.
        /// Reading Part documents belongs to explicit Preview/Apply actions, never
        /// OnSelectionboxListChanged.
        /// </summary>
        private bool TryReadSelection(out Component2 a, out Component2 b,
                                      out string reason, bool deepCheck)
        {
            RequireDeferredSelectionRead();
            int readRevision = selectionRevision;
            currentPairValidated = false;
            a = null;
            b = null;
            if (!IsSameDocumentActive())
            {
                reason = "Assembly đang mở đã thay đổi.\nHãy đóng lệnh và mở lại.";
                return false;
            }

            string route;
            int totalCount = ReadSelectedComponents(out a, out b, out route);
            if (readRevision != selectionRevision)
            {
                reason = "Lựa chọn vừa thay đổi.\nĐang cập nhật lại danh sách Frame...";
                return false;
            }

            observedSelectionRevision = readRevision;
            callbackCount = totalCount;
            TraceFlow("SELECTION_SNAPSHOT", "observed=" + observedSelectionRevision +
                " count=" + totalCount + " pair_present=" + (totalCount == 2 && a != null && b != null));

            if (totalCount == 0)
            {
                reason = InitialTwoLineMessage;
                return false;
            }
            if (totalCount == 1 || a == null || b == null)
            {
                if (totalCount == 1 && a != null)
                    reason = "Đã chọn 1/2 Frame — chọn tiếp Frame thứ 2.\nBấm Xem trước vết cắt → kiểm tra → bấm ✓ để cắt.";
                else if (totalCount > 2)
                    reason = "Chỉ chọn đúng 2 Frame (hiện có " + totalCount + ").\nHãy bấm \"Chọn lại hai Frame\".";
                else
                    reason = "Chưa đọc được đủ 2 chi tiết Frame.\nHãy bấm \"Chọn lại hai Frame\" rồi chọn lại.";
                return false;
            }
            if (totalCount > 2)
            {
                reason = "Chỉ chọn đúng 2 Frame (hiện có " + totalCount + ").\nHãy bấm \"Chọn lại hai Frame\".";
                return false;
            }

            if (!DefinitelyDifferent(a, b))
            {
                reason = "Hai mục đang chọn thuộc cùng một Frame.\nHãy bỏ chọn một mục hoặc bấm \"Chọn lại hai Frame\".";
                return false;
            }

            if (deepCheck)
            {
                ModelDoc2 docA = a.GetModelDoc2() as ModelDoc2;
                ModelDoc2 docB = b.GetModelDoc2() as ModelDoc2;
                if (docA == null || docB == null)
                {
                    reason = "Part chưa được tải (Lightweight).\nHãy Resolve thủ công rồi thử lại.";
                    return false;
                }
                if (docA.GetType() != (int)swDocumentTypes_e.swDocPART ||
                    docB.GetType() != (int)swDocumentTypes_e.swDocPART)
                {
                    reason = "Chỉ hỗ trợ 2 chi tiết Part (không nhận Subassembly).\nHãy bấm \"Chọn lại hai Frame\".";
                    return false;
                }
            }

            if (readRevision != selectionRevision)
            {
                reason = "Lựa chọn vừa thay đổi.\nĐang cập nhật lại danh sách Frame...";
                return false;
            }

            committedSelectionRevision = readRevision;
            currentPairValidated = true;
            reason = deepCheck
                ? "Hai Frame hợp lệ để tính xem trước."
                : "Đã đủ 2/2 Frame (1: A tím · 2: B vàng).\nBấm \"Xem trước vết cắt\" để kiểm tra trước khi cắt.";
            return true;
        }

        private void ClearAnalysisResult()
        {
            analyzedA = null;
            analyzedB = null;
            lastAnalysisMessage = null;
            lastPreviewMessage = null;
            previewSucceeded = false;
            previewCandidateSurvivable = false;
            lastGeometryLines = null;
        }

        private void StoreAnalysisResult(Component2 a, Component2 b, string message)
        {
            lastPreviewMessage = null;
            analyzedA = a;
            analyzedB = b;
            if (String.IsNullOrEmpty(message))
            {
                lastAnalysisMessage = message;
                return;
            }

            string[] lines = message.Replace("\r", "").Split('\n');
            lastAnalysisMessage = lines[0];
            if (lines.Length >= 6 &&
                lines[0].StartsWith("Đã tính giao góc", StringComparison.Ordinal))
                lastGeometryLines = lines;
        }

        private void UpdateGeometryLabels()
        {
            int epoch = pageEpoch;
            string[] lines = lastGeometryLines;
            if (lines != null && lines.Length < 6) lines = null;
            if (!CacheStatusText(LabelAngle, lines == null ? "Góc hai trục: chưa tính" : lines[1], epoch)) return;
            if (!CacheStatusText(LabelPoint, lines == null ? "XYZ gần nhất: chưa tính" : lines[2], epoch)) return;
            if (!CacheStatusText(LabelGap, lines == null ? "Khoảng cách trục: chưa tính" : lines[3], epoch)) return;
            if (!CacheStatusText(LabelJointStatus, lines == null ? "Trạng thái: chưa tính" : lines[4], epoch)) return;
            CacheStatusText(LabelRole, lines == null ? "Dài/ngắn: chưa tính" : lines[5], epoch);
        }

        private bool IsPreviousPair(Component2 a, Component2 b)
        {
            return analyzedA != null && analyzedB != null &&
                ConclusivelySame(a, analyzedA) &&
                ConclusivelySame(b, analyzedB);
        }

        private bool ConclusivelySame(Component2 a, Component2 b)
        {
            if (a == null || b == null) return false;
            try
            {
                return app.IsSame(a, b) ==
                    (int)swObjectEquality.swObjectSame;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("[AFJ-PMP] Stored identity check: " + ex.Message);
                return false;
            }
        }

        private void UpdateReadyState()
        {
            // Queue only. Never mutate native controls in a backend finally
            // or inside a SOLIDWORKS selection/button callback.
            if (!IsUiLive(pageEpoch) || readyRefreshQueued) return;
            readyRefreshQueued = true;
            if (!PostUi("ready refresh", delegate
            {
                readyRefreshQueued = false;
                if (!IsBackendBusy()) ApplyReadyState();
            })) readyRefreshQueued = false;
        }

        private void PerformAnalyze()
        {
            int epoch = pageEpoch;
            if (!IsUiLive(epoch) || IsBackendBusy()) return;
            Component2 a = null, b = null;
            handlingAnalyze = true;
            try
            {
                string reason;
                if (!TryReadSelection(out a, out b, out reason, true))
                {
                    if (IsUiLive(epoch)) { ClearAnalysisResult(); lastAnalysisMessage = reason; }
                    return;
                }
                if (!IsUiLive(epoch)) return;
                bool previousPair = IsPreviousPair(a, b);
                if (!IsUiLive(epoch)) return;
                if (!previousPair) ClearAnalysisResult();
                lastPreviewMessage = null;
                if (!CacheStatusText(LabelStatus, "Đang tính trục và giao góc 3D...", epoch)) return;
                if (!IsUiLive(epoch)) return;
                Trace.WriteLine("[AFJ-R50] BACKEND BEGIN Analyze epoch=" + epoch);
                string result = onAnalyze == null ? "Đã chọn 2 Frame. Chưa nối bộ phân tích." : onAnalyze(a, b);
                Trace.WriteLine("[AFJ-R50] BACKEND END Analyze epoch=" + epoch);
                if (!IsActionPairCurrent(a, b, epoch)) return;
                StoreAnalysisResult(a, b, String.IsNullOrWhiteSpace(result) ? "Không nhận được kết quả phân tích." : result);
            }
            catch (Exception ex)
            {
                TraceUiFault("Analyze", ex, false);
                if (IsUiLive(epoch))
                {
                    if (a != null && b != null) StoreAnalysisResult(a, b, "Lỗi phân tích — xem Output.");
                    else ClearAnalysisResult();
                }
            }
            finally
            {
                handlingAnalyze = false;
                QueueAfterAction(epoch);
            }
        }

        private void PerformShowBodies()
        {
            int epoch = pageEpoch;
            if (!IsUiLive(epoch) || IsBackendBusy()) return;
            Component2 a = null, b = null;
            handlingShowBodies = true;
            try
            {
                string reason;
                if (!TryReadSelection(out a, out b, out reason, true))
                {
                    if (IsUiLive(epoch)) { ClearAnalysisResult(); lastAnalysisMessage = reason; }
                    return;
                }
                if (!IsUiLive(epoch)) return;
                bool previousPair = IsPreviousPair(a, b);
                if (!IsUiLive(epoch)) return;
                if (!previousPair) ClearAnalysisResult();
                lastPreviewMessage = null;
                if (!CacheStatusText(LabelStatus, "Đang tạo bản xem Frame A/B...", epoch)) return;
                if (!IsUiLive(epoch)) return;
                Trace.WriteLine("[AFJ-R50] BACKEND BEGIN Show A/B epoch=" + epoch);
                string result = onShowBodies == null ? "Chưa kết nối bộ hiển thị A/B." : onShowBodies(a, b);
                Trace.WriteLine("[AFJ-R50] BACKEND END Show A/B epoch=" + epoch);
                if (!IsActionPairCurrent(a, b, epoch)) return;
                StoreAnalysisResult(a, b, String.IsNullOrWhiteSpace(result) ? "Không nhận được trạng thái Preview." : result.Replace("\r", " ").Replace("\n", " "));
            }
            catch (Exception ex)
            {
                TraceUiFault("Show A/B", ex, false);
                if (IsUiLive(epoch))
                {
                    if (a != null && b != null) StoreAnalysisResult(a, b, "Lỗi hiển thị A/B — xem Output.");
                    else ClearAnalysisResult();
                }
            }
            finally
            {
                handlingShowBodies = false;
                QueueAfterAction(epoch);
            }
        }

        private void QueueCutCandidate(int candidate)
        {
            if (candidate != 1 && candidate != 2) return;
            CancelAutoPreviewTimer();
            QueueBackendAction(2, candidate);
        }

        internal void RecordPreviewOutcome(bool succeeded)
        {
            previewSucceeded = succeeded;
            previewCandidateSurvivable = false;
            if (succeeded) okayButtonFailureCount = 0;
            UpdateReadyState();
        }

        private void QueueEqualCoverUpdate()
        {
            if (!equalCoverUpdatePending || equalCoverCommitFailed || !IsUiLive(pageEpoch) || IsBackendBusy() || backendActionQueued) return;
            QueueBackendAction(3, 0);
        }

        private void PerformEqualCoverUpdate()
        {
            int epoch = pageEpoch, revision = equalCoverRevision, choice = equalLengthCoverChoice;
            if (!IsUiLive(epoch) || IsBackendBusy() || !equalCoverUpdatePending) return;
            handlingOptions = true;
            try
            {
                TraceFlow("COVER_POLICY_BEGIN", "choice=" + choice + " revision=" + revision);
                string failure = onEqualLengthCoverChanged == null
                    ? (choice == 0 ? null : "Chưa cập nhật được bên che. Hãy đóng lệnh rồi mở lại.")
                    : onEqualLengthCoverChanged(choice);
                TraceFlow("COVER_POLICY_END", "choice=" + choice + " failure=" + (failure ?? "NONE"));
                if (!IsUiLive(epoch)) return;
                if (revision != equalCoverRevision) return;
                equalCoverUpdatePending = !String.IsNullOrEmpty(failure);
                equalCoverCommitFailed = equalCoverUpdatePending;
                optionStatusMessage = failure ?? "Đã đổi bên che cho cặp Frame bằng nhau.\nBấm \"Xem trước vết cắt\" để kiểm tra lại.";
                if (!equalCoverUpdatePending)
                    autoPreviewAttemptedRevision = -1;
            }
            catch (Exception ex)
            {
                TraceUiFault("equal-length cover policy", ex, false);
                equalCoverCommitFailed = true;
                equalCoverUpdatePending = true;
                optionStatusMessage = "Không đổi được bên che.\nHãy thử lại trước khi xem trước hoặc áp dụng.";
            }
            finally
            {
                handlingOptions = false;
                QueueAfterAction(epoch);
            }
        }

        private void ResetEqualCoverForPair(Component2 a, Component2 b, int epoch)
        {
            if (equalLengthCoverChoice == 0 || (ConclusivelySame(a, equalCoverPairA) && ConclusivelySame(b, equalCoverPairB))) return;
            equalLengthCoverChoice = 0;
            equalCoverRevision++;
            equalCoverUpdatePending = true;
            equalCoverCommitFailed = false;
            previewSucceeded = false;
            previewCandidateSurvivable = false;
            equalCoverPairA = null;
            equalCoverPairB = null;
            optionStatusMessage = "Cặp Frame đã thay đổi.\nNếu hai Frame bằng nhau, hãy chọn lại bên che.";
            if (!previewEverStarted && IsUiLive(epoch) && equalCoverCombobox != null)
            {
                mutatingOptionControl = true;
                try { equalCoverCombobox.CurrentSelection = 0; }
                finally { mutatingOptionControl = false; }
            }
            QueueEqualCoverUpdate();
        }

        private void PerformCutCandidate(int candidate)
        {
            int epoch = pageEpoch;
            TraceFlow("PREVIEW_ACTION_ENTER", "candidate=" + candidate);
            if (!IsUiLive(epoch) || IsBackendBusy()) { TraceFlow("PREVIEW_ACTION_REJECT", "page/owner/busy"); return; }
            if (equalCoverUpdatePending)
            {
                requestedPreviewCandidate = candidate;
                equalCoverCommitFailed = false;
                QueueEqualCoverUpdate();
                return;
            }

            int policyRevision = equalCoverRevision;
            previewSucceeded = false;
            previewCandidateSurvivable = false;
            pendingPresentationRefresh = false;
            optionStatusMessage = null;
            Component2 a = null, b = null;
            handlingCutPreview = true;
            System.Windows.Forms.Cursor previousCursor = System.Windows.Forms.Cursor.Current;
            try
            {
                string reason;
                if (!TryReadSelection(out a, out b, out reason, true))
                {
                    TraceFlow("PREVIEW_SELECTION_REJECT", reason.Replace("\n", " | "));
                    if (IsUiLive(epoch))
                    {
                        ClearAnalysisResult();
                        lastPreviewMessage = reason;
                    }
                    return;
                }
                if (!IsUiLive(epoch)) return;
                autoPreviewAttemptedRevision = selectionRevision;
                bool previousPair = IsPreviousPair(a, b);
                if (!IsUiLive(epoch)) return;
                if (!previousPair) ClearAnalysisResult();

                const string busyBanner = "Đang tính xem trước vết cắt...\nVui lòng chờ SolidWorks xử lý hình học.";
                if (!CacheStatusText(LabelStatus, busyBanner, epoch)) return;
                PublishBannerText(busyBanner, epoch);
                SetSolidWorksStatusBar("Đang tính xem trước vết cắt, vui lòng chờ...");
                try { System.Windows.Forms.Cursor.Current = System.Windows.Forms.Cursors.WaitCursor; } catch { }

                if (!IsUiLive(epoch)) return;
                previewEverStarted = true;
                Trace.WriteLine("[AFJ-R50] BACKEND BEGIN Preview P" + candidate + " epoch=" + epoch);
                TraceFlow("PREVIEW_CALLBACK_BEGIN", "candidate=" + candidate + " bound=" + (onPreviewCut != null));
                string result = onPreviewCut == null ? "Chưa nối backend Preview." : onPreviewCut(a, b, candidate);
                TraceFlow("PREVIEW_CALLBACK_END", "candidate=" + candidate);
                Trace.WriteLine("[AFJ-R50] BACKEND END Preview P" + candidate + " epoch=" + epoch);
                if (!IsActionPairCurrent(a, b, epoch) || policyRevision != equalCoverRevision)
                {
                    previewNeedsCleanup |= previewSucceeded;
                    previewSucceeded = false;
                    TraceFlow("PREVIEW_RESULT_DROP", "page/pair/policy changed");
                    return;
                }
                previewNeedsCleanup = false;
                analyzedA = a;
                analyzedB = b;
                lastPreviewMessage = String.IsNullOrWhiteSpace(result) ? "Không nhận được kết quả Preview." : result;
                SetSolidWorksStatusBar(lastPreviewMessage);
            }
            catch (Exception ex)
            {
                TraceUiFault("Preview P" + candidate, ex, false);
                if (IsUiLive(epoch))
                {
                    analyzedA = a;
                    analyzedB = b;
                    previewSucceeded = false;
                    lastPreviewMessage = "Chưa tạo được hình xem trước.\nHãy bấm Chọn lại hoặc thử lại.";
                }
            }
            finally
            {
                try { System.Windows.Forms.Cursor.Current = previousCursor; } catch { }
                handlingCutPreview = false;
                pendingPresentationRefresh = previewSucceeded && candidate != (showRemovedMaterial ? 2 : 1);
                QueueAfterAction(epoch);
            }
        }

        private void ScheduleAutoPreviewIfEligible(int epoch, int targetRevision, bool immediate)
        {
            if (!autoPreviewEnabled || !IsUiLive(epoch) || finishRequested || IsBackendBusy() ||
                backendActionQueued || equalCoverUpdatePending || equalCoverCommitFailed || previewSucceeded)
                return;
            if (autoPreviewAttemptedRevision == targetRevision) return;
            if (autoPreviewPendingRevision == targetRevision && autoPreviewTimer != null) return;

            CancelAutoPreviewTimer();
            autoPreviewPendingRevision = targetRevision;
            if (immediate)
            {
                autoPreviewPendingRevision = -1;
                autoPreviewAttemptedRevision = targetRevision;
                TraceFlow("AUTO_PREVIEW_TRIGGER", "mode=IMMEDIATE rev=" + targetRevision);
                QueueCutCandidate(showRemovedMaterial ? 2 : 1);
                return;
            }

            try
            {
                var timer = new System.Windows.Forms.Timer { Interval = 250 };
                autoPreviewTimer = timer;
                timer.Tick += delegate
                {
                    if (!Object.ReferenceEquals(autoPreviewTimer, timer)) return;
                    CancelAutoPreviewTimer();
                    if (!IsUiLive(epoch) || !autoPreviewEnabled || finishRequested ||
                        IsBackendBusy() || backendActionQueued || equalCoverUpdatePending ||
                        equalCoverCommitFailed || previewSucceeded)
                        return;
                    if (selectionRevision != targetRevision || !currentPairValidated || deferredCount != 2)
                        return;
                    autoPreviewAttemptedRevision = targetRevision;
                    TraceFlow("AUTO_PREVIEW_TRIGGER", "mode=DEBOUNCED rev=" + targetRevision);
                    QueueCutCandidate(showRemovedMaterial ? 2 : 1);
                };
                timer.Start();
            }
            catch (Exception ex)
            {
                CancelAutoPreviewTimer();
                TraceUiFault("schedule auto preview timer", ex, false);
            }
        }

        // ---------------- Native PMP callback methods ----------------
        public void AfterActivation()
        {
            if (!shown || closing || controlsFaulted) return;
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != ownerThreadId)
            {
                controlsFaulted = true;
                Trace.WriteLine("[AFJ-R50] ACTIVATION rejected: owner thread mismatch");
                return;
            }
            nativeActivated = true;
            Trace.WriteLine("[AFJ-R50] ACTIVATED epoch=" + pageEpoch);
            UpdateReadyState();
            QueueInitialFocus();
        }

        public void OnClose(int reason)
        {
            TraceFlow("CLOSE", "reason=" + reason);
            if (closing || closeNotified) { TraceFlow("CLOSE_DUPLICATE", "already captured"); return; }
            CancelFocusGuardTimer();
            CancelAutoPreviewTimer();
            bool okay = reason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay;
            bool idle = !IsBackendBusy() && !backendActionQueued && !equalCoverUpdatePending;
            bool complete = currentPairValidated && committedA != null && committedB != null;
            bool current = selectionRevision == committedSelectionRevision;
            applyOnCloseReady = okay && onApplyCut != null && idle && complete && current && previewSucceeded;
            applyCloseSkipReason = !okay ? "CANCEL_OR_OTHER_CLOSE" : onApplyCut == null ? "NO_APPLY_CALLBACK" :
                !complete ? "INCOMPLETE_OR_INVALID_PAIR" : !current ? "SELECTION_CHANGED" :
                !idle ? "BACKEND_BUSY_OR_QUEUED" : !previewSucceeded ? "NO_VALID_REVIEWED_PREVIEW" : "NONE";
            closeReason = reason;
            applyA = applyOnCloseReady ? committedA : null;
            applyB = applyOnCloseReady ? committedB : null;
            applySelectionRevision = selectionRevision;
            finishRequested = false;
            finishQueued = false;
            closing = true;
            nativeActivated = false;
            System.Threading.Interlocked.Increment(ref pageEpoch);
            Trace.WriteLine("[AFJ-R54] CLOSE no_exception=True apply_eligible=" + applyOnCloseReady +
                " skip=" + applyCloseSkipReason + " revision=" + selectionRevision +
                " observed=" + observedSelectionRevision + " validated=" + committedSelectionRevision);
            Trace.WriteLine("[AFJ-APPLY] CLOSING reason=" + reason + " epoch=" + pageEpoch + "; eligible apply posted after native AfterClose returns");
        }

        public void AfterClose()
        {
            if (closeNotified) return;
            closeNotified = true;
            afterCloseReturned = false;
            TraceFlow("AFTER_CLOSE", "managed teardown only; native work deferred");
            System.Windows.Forms.Control closeDispatcher = deferredFocusWindow;
            deferredFocusWindow = null;
            bool eligible = applyOnCloseReady &&
                closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay &&
                onApplyCut != null && applyA != null && applyB != null;
            Component2 capturedA = applyA, capturedB = applyB;
            int capturedRevision = applySelectionRevision;
            committedA = null;
            committedB = null;
            committedNameA = null;
            committedNameB = null;
            closing = true;
            shown = false;
            nativeActivated = false;
            System.Threading.Interlocked.Increment(ref pageEpoch);
            PropertyManagerPage2 nativePage = page;
            List<object> controlsToRelease = new List<object>(ownedControls);
            ownedControls.Clear();
            ClearAnalysisResult();
            cachedStatusText.Clear();
            DisposeDeferredFocusWindow();
            page = null;
            selectionFrames = null;
            cutP1Button = null;
            clearSelectionButton = null;
            autoPreviewCheckbox = null;
            showRemovedCheckbox = null;
            equalCoverCombobox = null;
            equalCoverPairA = null;
            equalCoverPairB = null;
            applyA = null;
            applyB = null;
            applyOnCloseReady = false;
            try { QueueClosedPageAction(closeDispatcher, eligible, capturedA, capturedB, capturedRevision, nativePage, controlsToRelease); }
            finally
            {
                TraceFlow("AFTER_CLOSE_RETURN", "no Apply/Hide/session cleanup ran in native callback");
                afterCloseReturned = true;
            }
        }

        private static void ReleaseOwnedComControl(object control)
        {
            if (control == null || !Marshal.IsComObject(control)) return;
            try { Marshal.FinalReleaseComObject(control); }
            catch (COMException) { }
            catch (InvalidComObjectException) { }
        }

        private static void ReleaseNativePageControls(PropertyManagerPage2 nativePage, List<object> controls)
        {
            // Release RCWs owned strictly by this PropertyManagerPage on the UI STA thread
            // after native teardown settles, before another page can reuse native pointers.
            if (controls != null)
            {
                for (int i = controls.Count - 1; i >= 0; i--)
                    ReleaseOwnedComControl(controls[i]);
                controls.Clear();
            }
            ReleaseOwnedComControl(nativePage);
        }

        private void QueueClosedPageAction(System.Windows.Forms.Control dispatcher, bool eligible,
            Component2 capturedA, Component2 capturedB, int capturedRevision,
            PropertyManagerPage2 nativePage, List<object> controlsToRelease)
        {
            closedActionPending = true;
            closedActionIdleObserved = false;
            closedActionPosted = false;
            closedActionDispatcher = dispatcher;
            System.Windows.Forms.Timer fallbackTimer = null;
            var gateWatch = Stopwatch.StartNew();
            int passiveUiTicks = 0;
            int busyTicks = 0;
            bool finished = false;
            Action disposeTimer = delegate
            {
                var timer = fallbackTimer;
                fallbackTimer = null;
                if (timer == null) return;
                try { timer.Stop(); timer.Dispose(); }
                catch (Exception ex) { TraceUiFault("closed action fallback timer dispose", ex, false); }
            };
            try
            {
                if (System.Threading.Thread.CurrentThread.ManagedThreadId != ownerThreadId ||
                    dispatcher == null || dispatcher.IsDisposed || !dispatcher.IsHandleCreated)
                    throw new InvalidOperationException("Closed-page owner dispatcher unavailable; no native work was run inline.");
                pendingClosedAction = (System.Windows.Forms.MethodInvoker)delegate
                {
                    if (finished) return;
                    if (!afterCloseReturned || closedActionIdleDepth != 0 ||
                        (!closedActionIdleObserved && gateWatch.ElapsedMilliseconds < 250))
                    {
                        closedActionPosted = false;
                        TraceFlow("AFJ_R60_IDLE_GATE", "waiting for next native idle after close/idle callback unwinds");
                        return;
                    }
                    if (System.Threading.Thread.CurrentThread.ManagedThreadId != ownerThreadId ||
                        System.Threading.Thread.CurrentThread.GetApartmentState() != System.Threading.ApartmentState.STA)
                    {
                        finished = true;
                        disposeTimer();
                        TraceFlow("CLOSED_ACTION_REJECT", "callback not returned or wrong owner STA; native work withheld");
                        closedActionPending = false;
                        pendingClosedAction = null;
                        closedActionDispatcher = null;
                        try { dispatcher.Dispose(); } catch (Exception ex) { TraceUiFault("closed dispatcher dispose", ex, false); }
                        return;
                    }

                    bool abortBusyCommand = false;
                    string busyCommandTitle = null;
                    if (app != null)
                    {
                        int command; string commandTitle; bool commandUi;
                        try
                        {
                            app.GetRunningCommandInfo(out command, out commandTitle, out commandUi);
                            bool inProgress = app.CommandInProgress;
                            TraceFlow("AFJ_R60_IDLE_GATE", "post_idle command=" + command + " title=" + (commandTitle ?? "") +
                                " command_ui=" + commandUi + " command_in_progress=" + inProgress +
                                " native_idle_observed=" + closedActionIdleObserved + " elapsed_ms=" + gateWatch.ElapsedMilliseconds);
                            if (inProgress)
                            {
                                busyTicks++;
                                if (gateWatch.ElapsedMilliseconds < 3000 && busyTicks < 15)
                                {
                                    closedActionPosted = false;
                                    closedActionIdleObserved = false;
                                    TraceFlow("AFJ_R60_IDLE_GATE", "native command still active; wait next idle, no modeling");
                                    return;
                                }
                                abortBusyCommand = true;
                                busyCommandTitle = commandTitle;
                                TraceFlow("AFJ_R60_IDLE_GATE", "timeout waiting for CommandInProgress; releasing session cleanly");
                            }
                            else if (commandUi)
                            {
                                passiveUiTicks++;
                                if (passiveUiTicks < 2 && gateWatch.ElapsedMilliseconds < 350)
                                {
                                    closedActionPosted = false;
                                    closedActionIdleObserved = false;
                                    TraceFlow("AFJ_R60_IDLE_GATE", "passive command_ui active; brief settle before apply");
                                    return;
                                }
                                TraceFlow("AFJ_R60_IDLE_GATE", "proceeding with passive command_ui=" + (String.IsNullOrEmpty(commandTitle) ? command.ToString() : commandTitle));
                            }
                        }
                        catch (Exception ex)
                        {
                            if (gateWatch.ElapsedMilliseconds < 1500)
                            {
                                closedActionPosted = false;
                                closedActionIdleObserved = false;
                                TraceUiFault("post-idle native command state unavailable; retry", ex, false);
                                return;
                            }
                            abortBusyCommand = true;
                            TraceUiFault("post-idle native command state unavailable after timeout; releasing session", ex, false);
                        }
                    }

                    finished = true;
                    disposeTimer();
                    var closeTimer = Stopwatch.StartNew();
                    try
                    {
                        TraceFlow("CLOSED_ACTION_BEGIN", "native AfterClose and idle callbacks returned; original owner STA");
                        if (abortBusyCommand)
                        {
                            Trace.WriteLine("[AFJ-R60] APPLY_SKIPPED reason=NATIVE_COMMAND_IN_PROGRESS_TIMEOUT title=" + (busyCommandTitle ?? ""));
                            if (eligible && app != null)
                            {
                                string busyNote = String.IsNullOrWhiteSpace(busyCommandTitle) ? "" : " (" + busyCommandTitle.Trim() + ")";
                                app.SendMsgToUser2(
                                    "Chưa áp dụng cắt vì SOLIDWORKS đang bận lệnh khác" + busyNote + ". Hãy thoát lệnh đang mở rồi thử lại.",
                                    (int)swMessageBoxIcon_e.swMbInformation, (int)swMessageBoxBtn_e.swMbOk);
                            }
                        }
                        else if (eligible && capturedRevision == selectionRevision && capturedA != null && capturedB != null)
                        {
                            TraceFlow("APPLY_CALLBACK_BEGIN", "posted after native close idle barrier; captured revision=" + capturedRevision);
                            string result = onApplyCut(capturedA, capturedB);
                            TraceFlow("APPLY_CALLBACK_END", result ?? "No apply result");
                        }
                        else
                        {
                            Trace.WriteLine("[AFJ-R60] APPLY_SKIPPED reason=" +
                                (eligible ? "SELECTION_REVISION_CHANGED_AFTER_CLOSE" : (applyCloseSkipReason ?? "NO_CAPTURED_ELIGIBLE_PAIR")));
                            if (closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay)
                            {
                                string prompt = applyCloseSkipReason == "INCOMPLETE_OR_INVALID_PAIR"
                                    ? "Chưa áp dụng cắt. Hãy mở lại lệnh, chọn đủ hai Frame rồi xem trước vết cắt."
                                    : "Chưa áp dụng cắt. Hãy mở lại lệnh và xem trước vết cắt trước khi nhấn dấu tích.";
                                app.SendMsgToUser2(prompt, (int)swMessageBoxIcon_e.swMbInformation, (int)swMessageBoxBtn_e.swMbOk);
                            }
                        }
                    }
                    catch (Exception ex) { TraceUiFault("posted apply after close", ex, false); }
                    finally
                    {
                        disposeTimer();
                        capturedA = null;
                        capturedB = null;
                        try { if (onClearPreview != null) onClearPreview(); }
                        catch (Exception ex) { TraceUiFault("posted preview cleanup", ex, false); }
                        closedActionPending = false;
                        closedActionPosted = false;
                        pendingClosedAction = null;
                        closedActionDispatcher = null;
                        DetachClosedActionIdleBarrier();
                        ReleaseNativePageControls(nativePage, controlsToRelease);
                        nativePage = null;
                        try { if (onClosed != null) onClosed(this); }
                        catch (Exception ex) { TraceUiFault("posted page closed callback", ex, false); }
                        TraceFlow("CLOSED_ACTION_END", "apply/cleanup/onClosed returned ms=" + closeTimer.ElapsedMilliseconds);
                        try { dispatcher.Dispose(); }
                        catch (Exception ex) { TraceUiFault("closed dispatcher dispose", ex, false); }
                    }
                };
                fallbackTimer = new System.Windows.Forms.Timer { Interval = 250 };
                fallbackTimer.Tick += delegate
                {
                    if (finished || !closeNotified || !afterCloseReturned || !closedActionPending ||
                        closedActionPosted || pendingClosedAction == null || closedActionIdleDepth != 0)
                        return;
                    if (dispatcher.IsDisposed || !dispatcher.IsHandleCreated) return;
                    try
                    {
                        closedActionPosted = true;
                        dispatcher.BeginInvoke(pendingClosedAction);
                        TraceFlow("AFJ_R60_IDLE_GATE", "fallback_timer_posted elapsed_ms=" + gateWatch.ElapsedMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        closedActionPosted = false;
                        TraceUiFault("fallback timer post for closed action", ex, false);
                    }
                };
                fallbackTimer.Start();
                TraceFlow("AFJ_R60_IDLE_GATE", "armed=True native_idle_observed=False posted=False fallback_timer_ms=250 session ownership retained");
            }
            catch (Exception ex)
            {
                finished = true;
                disposeTimer();
                closedActionPending = false;
                pendingClosedAction = null;
                closedActionDispatcher = null;
                TraceUiFault("arm closed action; cleanup remains pending, no inline fallback", ex, false);
                try { if (dispatcher != null) dispatcher.Dispose(); }
                catch (Exception disposeError) { TraceUiFault("closed dispatcher dispose", disposeError, false); }
            }
        }

        public bool OnHelp()
        {
            try
            {
                if (app != null)
                {
                    app.SendMsgToUser2(
                        "AUTO FRAME JOINT:\n\n" +
                        "1. Chọn 2 Frame cần cắt (có thể chọn sẵn 2 chi tiết trên 3D trước khi mở lệnh).\n" +
                        "   Mục 1 = Frame A (màu tím), Mục 2 = Frame B (màu vàng).\n" +
                        "2. Bấm \"Xem trước vết cắt\" (hoặc bật \"Tự động xem trước\").\n" +
                        "3. Kiểm tra vết cắt tạm; khi xoay mô hình lỡ click chi tiết thứ 3 sẽ không làm mất Preview.\n" +
                        "   Muốn đổi Frame, click lại Frame cũ để bỏ chọn hoặc bấm \"Chọn lại hai Frame\".\n" +
                        "4. Bấm dấu tích xanh ✓ để thực hiện cắt, hoặc dấu X để hủy.",
                        (int)swMessageBoxIcon_e.swMbInformation, (int)swMessageBoxBtn_e.swMbOk);
                }
            }
            catch { }
            return true;
        }

        public bool OnPreviousPage() { return false; }
        public bool OnNextPage() { return false; }
        public bool OnPreview() { return false; }
        public void OnWhatsNew() { }
        public void OnUndo() { }
        public void OnRedo() { }
        public bool OnTabClicked(int id)
        {
            TraceFlow("TAB_CLICKED", "id=" + id);
            return true;
        }
        public void OnGroupExpand(int id, bool expanded)
        {
            TraceFlow("GROUP_EXPAND", "id=" + id + " expanded=" + expanded);
        }
        public void OnGroupCheck(int id, bool isChecked) { }

        public void OnCheckboxCheck(int id, bool isChecked)
        {
            if (closing || closeNotified) return;
            userInteractedWithPage = true;
            if (id == CheckAutoPreview)
            {
                if (autoPreviewEnabled == isChecked) return;
                autoPreviewEnabled = isChecked;
                rememberedAutoPreview = isChecked;
                TraceFlow("AUTO_PREVIEW_OPTION", "enabled=" + isChecked);
                if (!isChecked)
                {
                    CancelAutoPreviewTimer();
                }
                else if (currentPairValidated && deferredCount == 2 && !previewSucceeded &&
                    !IsBackendBusy() && !backendActionQueued && !equalCoverUpdatePending && !equalCoverCommitFailed)
                {
                    int epoch = pageEpoch;
                    int rev = selectionRevision;
                    autoPreviewAttemptedRevision = -1;
                    PostUi("auto preview toggled on", delegate
                    {
                        ScheduleAutoPreviewIfEligible(epoch, rev, true);
                    });
                }
                return;
            }

            if (id != CheckShowRemoved || showRemovedMaterial == isChecked) return;
            showRemovedMaterial = isChecked;
            TraceFlow("DISPLAY_OPTION", "show_removed=" + isChecked);
            if (previewSucceeded)
            {
                pendingPresentationRefresh = true;
                if (!IsBackendBusy() && !backendActionQueued)
                    QueueCutCandidate(isChecked ? 2 : 1);
            }
        }

        public void OnOptionCheck(int id) { }

        public void OnButtonPress(int id)
        {
            userInteractedWithPage = true;
            TraceFlow("BUTTON", "id=" + id + " onPreviewCut_bound=" + (onPreviewCut != null));
            Trace.WriteLine("[AFJ-R50] BUTTON id=" + id + " epoch=" + pageEpoch);
            if (id == ButtonCutP1) QueueCutCandidate(showRemovedMaterial ? 2 : 1);
            else if (id == ButtonClearSelection) QueueClearSelection();
        }

        public void OnTextboxChanged(int id, string value) { }
        public void OnNumberboxChanged(int id, double value) { }
        public void OnComboboxEditChanged(int id, string value) { }

        public void OnComboboxSelectionChanged(int id, int item)
        {
            if (id != ComboEqualLengthCover || mutatingOptionControl || closing || closeNotified || item < 0 || item > 2 || item == equalLengthCoverChoice) return;
            userInteractedWithPage = true;
            CancelAutoPreviewTimer();
            equalLengthCoverChoice = item;
            equalCoverRevision++;
            equalCoverUpdatePending = true;
            equalCoverCommitFailed = false;
            previewSucceeded = false;
            previewCandidateSurvivable = false;
            requestedPreviewCandidate = 0;
            pendingPresentationRefresh = false;
            equalCoverPairA = committedA;
            equalCoverPairB = committedB;
            optionStatusMessage = "Đã đổi bên che cho cặp Frame bằng nhau.\nBấm \"Xem trước vết cắt\" để kiểm tra lại.";
            TraceFlow("COVER_POLICY_OPTION", "choice=" + item + " queued_only=True");
            QueueEqualCoverUpdate();
            UpdateReadyState();
        }

        public void OnListboxSelectionChanged(int id, int item) { }

        public void OnSelectionboxFocusChanged(int id)
        {
            selectionCallbackDepth++;
            try
            {
                if (!programmaticFocusOrSelection) userInteractedWithPage = true;
                TraceFlow("FOCUS_ENTER", "box=" + id);
                if (id == BoxFrames) lastFocusBox = id;
                TraceFlow("FOCUS_EXIT", "box=" + id);
            }
            finally { selectionCallbackDepth--; }
        }

        public void OnSelectionboxListChanged(int id, int count)
        {
            selectionCallbackDepth++;
            try
            {
                if (!programmaticFocusOrSelection && !handlingClearSelection) userInteractedWithPage = true;
                TraceFlow("LIST_ENTER", "box=" + id + " count=" + count);
                if (closing || closeNotified) { TraceFlow("LIST_REJECT", "closed page; captured revision preserved"); return; }
                if (id != BoxFrames) { TraceFlow("LIST_REJECT", "unknown box"); return; }
                if (handlingClearSelection)
                {
                    callbackCount = count;
                    if (count == 0) { committedA = null; committedNameA = null; committedB = null; committedNameB = null; }
                    TraceFlow("LIST_EXIT", "cleared via button");
                    return;
                }

                bool hadValidPreview = previewSucceeded || previewCandidateSurvivable;
                previewNeedsCleanup |= hadValidPreview || lastPreviewMessage != null;
                previewCandidateSurvivable = hadValidPreview && count == 2 && !equalCoverUpdatePending;
                selectionRevision++;
                currentPairValidated = false;
                previewSucceeded = false;
                callbackCount = count;
                if (count < 2)
                {
                    autoPreviewAttemptedRevision = -1;
                    if (count == 0) { committedA = null; committedNameA = null; committedB = null; committedNameB = null; }
                    else { committedB = null; committedNameB = null; }
                }
                QueueSelectionRefresh();
                TraceFlow("LIST_EXIT", "queued only; no COM selection read");
            }
            finally { selectionCallbackDepth--; }
        }

        public void OnSelectionboxCalloutCreated(int id) { }
        public void OnSelectionboxCalloutDestroyed(int id) { }

        /// <summary>
        /// Accept up to 2 Part occurrences in the single SelectionBox.
        /// Once 2 Frames are selected, stray 3rd-part clicks while rotating/inspecting
        /// are rejected cleanly so the active Preview and OK button are never lost.
        /// Leaves itemText unchanged so SOLIDWORKS always shows real component names
        /// consistently for both pre-selected and directly clicked Frames.
        /// </summary>
        public bool OnSubmitSelection(int id, object selection, int type, ref string itemText)
        {
            selectionCallbackDepth++;
            bool accepted = false;
            string reason = "REJECT_UNKNOWN";
            long started = Stopwatch.GetTimestamp();
            TraceFlow("SUBMIT_ENTER", "box=" + id + " type=" + type);
            try
            {
                userInteractedWithPage = true;
                if (id != BoxFrames) { reason = "REJECT_BOX_ID"; return false; }
                if (!IsUiLive(pageEpoch)) { reason = "REJECT_PAGE_STATE_OR_OWNER"; return false; }
                if (IsBackendBusy() || handlingClearSelection) { reason = "REJECT_BACKEND_BUSY"; return false; }
                if (selection == null) { reason = "REJECT_NULL_DISPATCH"; return false; }
                if (type != (int)swSelectType_e.swSelCOMPONENTS &&
                    type != (int)swSelectType_e.swSelFACES &&
                    type != (int)swSelectType_e.swSelEDGES)
                { reason = "REJECT_FILTER_TYPE"; return false; }

                Component2 candidate = selection as Component2;
                if (candidate == null && !(selection is IEntity))
                { reason = "REJECT_NO_COMPONENT_OR_ENTITY_INTERFACE"; return false; }

                // Protect an already-complete pair (and its reviewed Preview / OK button)
                // from stray viewport clicks. callbackCount is updated synchronously on every
                // OnSelectionboxListChanged, so immediate deselect->reselect stays responsive.
                int activeCount = callbackCount;
                if (activeCount >= 2)
                {
                    reason = "REJECT_PAIR_ALREADY_COMPLETE";
                    return false;
                }

                if (candidate != null && activeCount == 1 && committedA != null && Object.ReferenceEquals(candidate, committedA))
                {
                    reason = "REJECT_DUPLICATE_CACHED_REFERENCE";
                    return false;
                }

                bool hadValidPreview = previewSucceeded || previewCandidateSurvivable;
                previewNeedsCleanup |= hadValidPreview || lastPreviewMessage != null;
                previewCandidateSurvivable = false;
                selectionRevision++;
                currentPairValidated = false;
                previewSucceeded = false;
                accepted = true;
                reason = "ACCEPT_SINGLE_BOX_PENDING_DEFERRED_IDENTITY";
                return true;
            }
            catch (Exception ex)
            {
                reason = "REJECT_EXCEPTION HRESULT=0x" + ex.HResult.ToString("X8");
                TraceFlow("SUBMIT_EXCEPTION", ex.GetType().FullName + " " + ex.Message);
                return false;
            }
            finally
            {
                double ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                TraceFlow("SUBMIT_EXIT", "box=" + id + " type=" + type + " accepted=" + accepted +
                    " reason=" + reason + " ms=" + ms.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                selectionCallbackDepth--;
            }
        }

        public int OnActiveXControlCreated(int id, bool status) { return 0; }
        public void OnSliderPositionChanged(int id, double value) { }
        public void OnSliderTrackingCompleted(int id, double value) { }
        public bool OnKeystroke(int wparam, int message, int lparam, int id) { return false; }
        public void OnPopupMenuItem(int id) { TraceFlow("POPUP_MENU", "id=" + id); }
        public void OnPopupMenuItemUpdate(int id, ref int value) { }
        public void OnGainedFocus(int id) { TraceFlow("CONTROL_GAINED_FOCUS", "id=" + id); }
        public void OnLostFocus(int id) { TraceFlow("CONTROL_LOST_FOCUS", "id=" + id); }
        public int OnWindowFromHandleControlCreated(int id, bool status) { return 0; }
        public void OnListboxRMBUp(int id, int x, int y) { }
        public void OnNumberBoxTrackingCompleted(int id, double value) { }

        // Managed-only callback diagnostics: no COM properties or native controls.
        private void TraceFlow(string stage, string detail)
        {
            Trace.WriteLine("[AFJ-R52] stage=" + stage + " seq=" + (++flowSequence) + " epoch=" + pageEpoch +
                " thread=" + System.Threading.Thread.CurrentThread.ManagedThreadId + " owner=" + ownerThreadId +
                " cbDepth=" + selectionCallbackDepth + " focusCache=" + lastFocusBox +
                " callbackCount=" + callbackCount + " deferredCount=" + deferredCount +
                " shown=" + shown + " closing=" + closing + " activated=" + nativeActivated +
                " faulted=" + controlsFaulted + " " + detail);
        }

        private void RequireDeferredSelectionRead()
        {
            if (selectionCallbackDepth != 0)
                throw new InvalidOperationException("R52: COM selection/control work attempted inside a selection callback");
        }

        private string DeferredComponentName(Component2 component)
        {
            RequireDeferredSelectionRead();
            if (component == null) return "NONE";
            try { return component.Name2; }
            catch (Exception ex) { TraceFlow("COMPONENT_NAME_UNAVAILABLE", "HRESULT=0x" + ex.HResult.ToString("X8")); return "UNAVAILABLE"; }
        }

        private bool IsBackendBusy()
        {
            return handlingAnalyze || handlingShowBodies || handlingCutPreview || handlingOptions || handlingClearSelection;
        }

        private bool IsUiLive(int epoch)
        {
            return epoch == System.Threading.Volatile.Read(ref pageEpoch) &&
                shown && !closing && nativeActivated && !showInProgress && !controlsFaulted &&
                System.Threading.Thread.CurrentThread.ManagedThreadId == ownerThreadId;
        }

        private bool PostUi(string operation, Action action)
        {
            int epoch = pageEpoch;
            if (!IsUiLive(epoch)) { TraceFlow("POST_REJECT", operation + " page/owner"); return false; }
            TraceFlow("POST_REQUEST", operation);
            System.Windows.Forms.Control dispatcher = deferredFocusWindow;
            if (dispatcher == null || dispatcher.IsDisposed || !dispatcher.IsHandleCreated)
            {
                Trace.WriteLine("[AFJ-R50] POST rejected: dispatcher unavailable " + operation);
                return false;
            }
            try
            {
                dispatcher.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate
                {
                    if (!IsUiLive(epoch))
                    {
                        Trace.WriteLine("[AFJ-R50] DROP stale/inactive UI work " + operation + " epoch=" + epoch);
                        return;
                    }
                    try { RequireDeferredSelectionRead(); TraceFlow("POST_RUN", operation); action(); TraceFlow("POST_END", operation); }
                    catch (Exception ex) { TraceUiFault(operation, ex, true); }
                });
                return true;
            }
            catch (Exception ex)
            {
                TraceUiFault("post " + operation, ex, true);
                return false;
            }
        }

        private void TraceUiFault(string operation, Exception ex, bool blockControls)
        {
            if (blockControls)
            {
                controlsFaulted = true;
                readyRefreshQueued = false;
                CancelFocusGuardTimer();
                CancelAutoPreviewTimer();
            }
            Trace.WriteLine("[AFJ-R50] FAULT " + operation + " epoch=" + pageEpoch +
                " owner=" + ownerThreadId + " thread=" + System.Threading.Thread.CurrentThread.ManagedThreadId +
                " HRESULT=0x" + ex.HResult.ToString("X8") + " " + ex.GetType().FullName + " " + ex.Message);
            Trace.WriteLine(ex.StackTrace);
        }

        private bool CacheStatusText(int id, string text, int epoch)
        {
            if (!IsUiLive(epoch) || selectionCallbackDepth != 0) return false;
            text = text ?? String.Empty;
            string previous;
            if (cachedStatusText.TryGetValue(id, out previous) && previous == text) return true;
            // Managed snapshot only. Never dereference a native label RCW.
            cachedStatusText[id] = text;
            Trace.WriteLine("[AFJ-R52-CAPTION] STATUS_CACHE id=" + id + " epoch=" + epoch + " text=" + text.Replace("\r", " ").Replace("\n", " | "));
            return true;
        }

        /// <summary>
        /// Keeps the top PMP message banner strictly 2 short lines so controls below
        /// never shift vertically when selecting or previewing. Full details go to
        /// the SOLIDWORKS status bar and Output trace.
        /// </summary>
        private string FormatCompactPmpMessage(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return InitialTwoLineMessage;
            string clean = raw.Replace("\r", "").Trim();
            if (clean.Contains("\n"))
            {
                string[] parts = clean.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) return parts[0].Trim() + "\n" + parts[1].Trim();
                if (parts.Length == 1) return parts[0].Trim() + "\nBấm Xem trước vết cắt → kiểm tra → bấm ✓.";
            }

            if (clean.StartsWith("Đã tạo xem trước", StringComparison.OrdinalIgnoreCase))
            {
                string cover = clean.IndexOf("Frame A che", StringComparison.OrdinalIgnoreCase) >= 0 ? "Frame A che"
                    : clean.IndexOf("Frame B che", StringComparison.OrdinalIgnoreCase) >= 0 ? "Frame B che"
                    : "Đã tính vết cắt";
                string note = clean.IndexOf("chưa được xác nhận", StringComparison.OrdinalIgnoreCase) >= 0 ? " · kiểm tra mép" : "";
                return "Xem trước OK · " + cover + " (khe 0,10 mm)" + note + ".\nNhấn dấu tích xanh ✓ để cắt, hoặc Chọn lại / X.";
            }
            if (clean.IndexOf("chiều dài bằng nhau", StringComparison.OrdinalIgnoreCase) >= 0 ||
                clean.IndexOf("hai Frame bằng nhau", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Hai Frame dài bằng nhau — chọn 'Bên che' bên dưới.\nSau đó bấm \"Xem trước vết cắt\".";
            }
            if (clean.IndexOf("Chưa xác định được vết cắt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                clean.IndexOf("Chưa tạo được hình xem trước", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Chưa tạo được xem trước cho cặp Frame này.\nKiểm tra vị trí giao hoặc bấm \"Chọn lại hai Frame\".";
            }

            if (clean.Length > 72) clean = clean.Substring(0, 69) + "...";
            return clean + "\nBấm Xem trước vết cắt → kiểm tra → bấm ✓ để cắt.";
        }

        private void PublishBannerText(string twoLineText, int epoch)
        {
            if (!IsUiLive(epoch) || selectionCallbackDepth != 0 || page == null || messageUpdatesUnavailable) return;
            if (String.IsNullOrEmpty(twoLineText) || twoLineText == lastPublishedMessage) return;
            try
            {
                Trace.WriteLine("[AFJ-R52-CAPTION] MESSAGE_BEGIN epoch=" + epoch + " chars=" + twoLineText.Length);
                bool accepted = page.SetMessage3(twoLineText,
                    (int)swPropertyManagerPageMessageVisibility.swMessageBoxVisible,
                    lastPublishedMessage == null
                        ? (int)swPropertyManagerPageMessageExpanded.swMessageBoxExpand
                        : (int)swPropertyManagerPageMessageExpanded.swMessageBoxMaintainExpandState,
                    MessageTitle);
                Trace.WriteLine("[AFJ-R52-CAPTION] MESSAGE_END epoch=" + epoch + " accepted=" + accepted);
                if (!IsUiLive(epoch)) return;
                if (accepted) lastPublishedMessage = twoLineText;
                else messageUpdatesUnavailable = true;
            }
            catch (Exception ex)
            {
                messageUpdatesUnavailable = true;
                Trace.WriteLine("[AFJ-R52-CAPTION] MESSAGE_UNAVAILABLE HRESULT=0x" + ex.HResult.ToString("X8") + " " + ex.GetType().FullName + " " + ex.Message);
            }
        }

        private void PublishStatusMessage(bool updateTopBanner)
        {
            int epoch = pageEpoch;
            if (!IsUiLive(epoch) || selectionCallbackDepth != 0 || IsBackendBusy() || page == null) return;
            string status;
            if (!cachedStatusText.TryGetValue(LabelStatus, out status) || String.IsNullOrEmpty(status)) return;
            SetSolidWorksStatusBar(status);
            if (!updateTopBanner) return;
            string compact = FormatCompactPmpMessage(status);
            PublishBannerText(compact, epoch);
            // SetMessage3 can steal focus from the active SelectionBox.
            // Restore SelectionBox focus only while selecting and BEFORE Preview starts.
            if (!previewEverStarted && IsUiLive(epoch) && deferredCount < 2)
                TrySetSelectionBoxFocus(epoch, "AFTER_MESSAGE");
        }

        private void PublishOkayButtonState(bool enable, int epoch)
        {
            if (!IsUiLive(epoch) || selectionCallbackDepth != 0 || page == null || okayButtonUpdatesUnavailable) return;
            if (publishedOkayButtonState.HasValue && publishedOkayButtonState.Value == enable) return;
            try
            {
                TraceFlow("OKAY_BUTTON_BEGIN", "enable=" + enable);
                bool accepted = page.EnableButton((int)swPropertyManagerPageButtons_e.swPropertyManagerPageButton_Ok, enable);
                TraceFlow("OKAY_BUTTON_END", "enable=" + enable + " accepted=" + accepted);
                if (!IsUiLive(epoch)) return;
                if (accepted)
                {
                    publishedOkayButtonState = enable;
                    okayButtonFailureCount = 0;
                }
                else
                {
                    TraceFlow("OKAY_BUTTON_DEFER", "enable=" + enable + " failures=" + (okayButtonFailureCount + 1));
                    if (enable && publishedOkayButtonState == false && ++okayButtonFailureCount <= 3)
                        UpdateReadyState();
                }
            }
            catch (Exception error)
            {
                if (++okayButtonFailureCount >= 3) okayButtonUpdatesUnavailable = true;
                TraceUiFault("native OK availability; managed apply guard remains required", error, false);
            }
        }

        private void ApplyReadyState()
        {
            if (finishRequested) { TryQueueFinish(); return; }
            int epoch = pageEpoch;
            if (!IsUiLive(epoch) || IsBackendBusy() || updatingReadyState) return;
            updatingReadyState = true;
            try
            {
                Component2 a, b;
                string reason;
                bool ready = TryReadSelection(out a, out b, out reason, false);
                if (!IsUiLive(epoch) || !IsSameDocumentActive()) return;
                TraceSelectionState(ready, reason);
                if (!IsUiLive(epoch)) return;

                bool previousPair = ready && IsPreviousPair(a, b);
                if (!IsUiLive(epoch)) return;

                string previewCleanupMessage = null;
                bool preservedPreview = previewCandidateSurvivable && previousPair && !equalCoverUpdatePending;
                previewCandidateSurvivable = false;
                if (preservedPreview)
                {
                    previewNeedsCleanup = false;
                    previewSucceeded = true;
                    TraceFlow("PREVIEW_PRESERVED", "same Frame A/B pair kept; retaining reviewed Preview and OK enabled");
                }
                else if (previewNeedsCleanup)
                {
                    previewNeedsCleanup = false;
                    if (onSelectionPreviewInvalidated != null)
                        previewCleanupMessage = onSelectionPreviewInvalidated();
                    if (!IsUiLive(epoch)) return;
                    ClearAnalysisResult();
                    previousPair = false;
                }
                if (!previousPair) ClearAnalysisResult();
                ResetEqualCoverForPair(a, b, epoch);

                bool canApply = ready && previousPair && previewSucceeded && !equalCoverUpdatePending &&
                    !backendActionQueued && selectionRevision == committedSelectionRevision;
                if (previewSucceeded && !canApply)
                {
                    TraceFlow("OKAY_BLOCKED_AFTER_PREVIEW", "ready=" + ready + " previousPair=" + previousPair +
                        " coverPending=" + equalCoverUpdatePending + " queued=" + backendActionQueued +
                        " rev=" + selectionRevision + " committedRev=" + committedSelectionRevision);
                }
                PublishOkayButtonState(canApply, epoch);

                string status = ready && !String.IsNullOrEmpty(optionStatusMessage) ? optionStatusMessage :
                    ready && !String.IsNullOrEmpty(lastPreviewMessage) ? lastPreviewMessage :
                    (ready && !String.IsNullOrEmpty(lastAnalysisMessage) ? lastAnalysisMessage : reason);
                if (!CacheStatusText(LabelStatus, previewCleanupMessage ?? status, epoch)) return;
                UpdateGeometryLabels();

                // Only call SetMessage3 on explicit Preview/error/cleanup/cover notices
                // (or to reset a prior Preview banner when cleared back to 0/2), never
                // during routine 0->1->2 selection picks (which go to the status bar
                // so the PMP layout and Preview button hit-testing are never disturbed).
                bool isRoutineSelectionProgress =
                    previewCleanupMessage == null &&
                    String.IsNullOrEmpty(optionStatusMessage) &&
                    String.IsNullOrEmpty(lastPreviewMessage) &&
                    String.IsNullOrEmpty(lastAnalysisMessage) &&
                    (deferredCount == 0 || deferredCount == 1 || ready);
                bool needBannerReset = deferredCount == 0 &&
                    lastPublishedMessage != null &&
                    lastPublishedMessage != InitialTwoLineMessage;
                PublishStatusMessage(!isRoutineSelectionProgress || needBannerReset);

                if (ready && !previewSucceeded && autoPreviewEnabled)
                    ScheduleAutoPreviewIfEligible(epoch, selectionRevision, false);
                else if (!ready)
                    CancelAutoPreviewTimer();
            }
            catch (Exception ex) { TraceUiFault("ready refresh", ex, true); }
            finally { updatingReadyState = false; }
        }

        private bool IsActionPairCurrent(Component2 a, Component2 b, int epoch)
        {
            if (!IsUiLive(epoch)) return false;
            Component2 currentA, currentB;
            string reason;
            bool ready = TryReadSelection(out currentA, out currentB, out reason, false);
            if (!IsUiLive(epoch) || !ready) return false;
            bool sameA = ConclusivelySame(a, currentA);
            if (!IsUiLive(epoch) || !sameA) return false;
            bool sameB = ConclusivelySame(b, currentB);
            return IsUiLive(epoch) && sameB;
        }

        private void QueueAfterAction(int epoch)
        {
            if (!IsUiLive(epoch)) return;
            if (finishRequested) { TryQueueFinish(); return; }
            UpdateReadyState();
            if (equalCoverUpdatePending && !equalCoverCommitFailed) { QueueEqualCoverUpdate(); return; }
            if (requestedPreviewCandidate != 0 && !equalCoverUpdatePending)
            {
                int mode = requestedPreviewCandidate;
                requestedPreviewCandidate = 0;
                QueueCutCandidate(mode);
                return;
            }
            if (pendingPresentationRefresh && previewSucceeded && !equalCoverUpdatePending)
            {
                QueueCutCandidate(showRemovedMaterial ? 2 : 1);
                return;
            }
            if (previewNeedsCleanup) QueueSelectionRefresh();
        }

        private void QueueBackendAction(int kind, int candidate)
        {
            TraceFlow("ACTION_REQUEST", "kind=" + kind + " candidate=" + candidate);
            if (!IsUiLive(pageEpoch) || IsBackendBusy() || backendActionQueued || finishRequested || finishCloseIssued)
            { TraceFlow("ACTION_REJECT", "page/owner/busy/queued/finish gate"); return; }
            backendActionQueued = true;
            if (!PostUi("backend kind=" + kind, delegate
            {
                backendActionQueued = false;
                var timer = Stopwatch.StartNew();
                try
                {
                    TraceFlow("ACTION_RUN", "kind=" + kind + " candidate=" + candidate);
                    if (IsBackendBusy() || finishRequested || finishCloseIssued)
                    { TraceFlow("ACTION_REJECT", "busy/finish after posting"); return; }
                    int epoch = pageEpoch;
                    if (kind == 2 || kind == 3) PublishOkayButtonState(false, epoch);
                    if (kind == 3) PerformEqualCoverUpdate();
                    else if (kind == 2) PerformCutCandidate(candidate);
                    else if (kind == 0) PerformAnalyze();
                    else if (kind == 1) PerformShowBodies();
                }
                finally
                {
                    TraceFlow("ACTION_END", "kind=" + kind + " candidate=" + candidate + " ms=" + timer.ElapsedMilliseconds);
                    TryQueueFinish();
                }
            })) { backendActionQueued = false; TraceFlow("ACTION_POST_FAILED", "kind=" + kind); TryQueueFinish(); }
        }

        private void QueueInitialFocus()
        {
            if (!IsUiLive(pageEpoch) || initialFocusApplied) return;
            int epoch = pageEpoch;
            PostUi("initial focus", delegate
            {
                if (finishRequested || initialFocusApplied || selectionFrames == null || !IsUiLive(epoch)) return;
                initialFocusApplied = true;
                if (!IsSameDocumentActive()) return;
                Component2 a, b;
                string route;
                int count = ReadSelectedComponents(out a, out b, out route);
                if (!IsUiLive(epoch)) return;
                if (count < 2)
                {
                    FocusSolidWorksFrame();
                    bool focused = TrySetSelectionBoxFocus(epoch, "INITIAL_POST");
                    // One-shot verification after TaskPane button Click finishes unwinding.
                    ArmInitialFocusGuard(epoch, focused);
                }
            });
        }

        private void ArmInitialFocusGuard(int epoch, bool alreadyFocused)
        {
            CancelFocusGuardTimer();
            if (previewEverStarted || !IsUiLive(epoch) || userInteractedWithPage || deferredCount >= 2) return;
            try
            {
                var timer = new System.Windows.Forms.Timer { Interval = alreadyFocused ? 150 : 90 };
                focusGuardTimer = timer;
                timer.Tick += delegate
                {
                    if (!Object.ReferenceEquals(focusGuardTimer, timer)) return;
                    CancelFocusGuardTimer();
                    if (previewEverStarted || !IsUiLive(epoch) || userInteractedWithPage || finishRequested ||
                        IsBackendBusy() || deferredCount >= 2 || selectionFrames == null)
                        return;
                    try
                    {
                        if (!selectionFrames.GetSelectionFocus())
                        {
                            FocusSolidWorksFrame();
                            TrySetSelectionBoxFocus(epoch, "INITIAL_GUARD_RETRY");
                        }
                    }
                    catch (Exception ex)
                    {
                        TraceUiFault("initial focus guard retry", ex, false);
                    }
                };
                timer.Start();
            }
            catch (Exception ex)
            {
                CancelFocusGuardTimer();
                TraceUiFault("arm initial focus guard", ex, false);
            }
        }
    }
}
