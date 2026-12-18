using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        private CheckHoleReportRow previewFocus;
        private CheckHoleDirectMark[] productionMarks;
        private CheckHoleViewportLayer productionLayer;
        private System.Windows.Forms.Timer productionTimer;
        private IntPtr productionViewHandle;
        private Rectangle productionClip;
        private Point productionOrigin;
        private double[] productionTransform;
        private CheckHolePerspective productionPerspective;
        private int productionFrames, productionRendered, productionLabels;
        private string productionStatus;
        private ViewBookmark checkHoleViewBookmark;
        private readonly Dictionary<int, bool> productionVisibility = new Dictionary<int, bool>();
        private readonly Dictionary<int, int> visibilityProgress = new Dictionary<int, int>();
        private CheckHoleOccluder[] productionOccluders = Array.Empty<CheckHoleOccluder>();
        private bool productionUpdating;
        private double[] visibilityCamera;
        private bool visibilityPending;
        private int visibilityQueries;
        private readonly Stopwatch visibilityClock = new Stopwatch();
        private ModelView reviewMarkerView;
        private DModelViewEvents_Event reviewMarkerEvents;
        private CheckHoleViewportLayer reviewMarkerLayer;
        private Bitmap reviewMarkerBitmap;
        private IntPtr reviewViewHandle;
        private double[] reviewMarkerAnchor;
        private Point? reviewMarkerScreenPoint;
        private bool reviewMarkerPosted;

        public bool ShowTransientMarkers { get; set; } = true;
        private bool UseReviewMarker => AutoCreateMarkers || HasNativeSketchReport;

        private sealed class ViewBookmark
        {
            internal IntPtr Handle;
            internal ModelView View;
            internal double[] Orientation, Translation;
            internal double Scale;
            internal bool Perspective;
            internal int? WireframeMark, PreviousDisplayMode;
        }

        private const int WireframeMode = (int)swViewDisplayMode_e.swViewDisplayMode_Wireframe;

        private void SetProductionPreviewVisible(bool visible)
        {
            ShowTransientMarkers = visible;
            if (!visible) HideReviewMarker();
            try
            {
                if (HasNativeSketchReport) SetNativeSketchVisibility(visible);
                if (visible && focusedReviewRow != null) RefreshReviewMarker();
            }
            catch (Exception ex)
            {
                SetProductionStatus("Chưa đổi được hiển thị dấu 3D: " + ex.Message);
                return;
            }
            RefreshProductionPreview(visible ? "ToggleOn" : "ToggleOff");
        }

        private void PreviewReportRow(CheckHoleReportRow row)
        {
            if (running) return;
            if (row?.IsReview != true)
            {
                focusedReviewRow = null;
                HideReviewMarker();
            }
            previewFocus = row;
            RefreshProductionPreview("Selection");
        }

        private void RefreshReviewMarker()
        {
            var row = focusedReviewRow;
            if (!ShowTransientMarkers || !UseReviewMarker || row?.IsReview != true || !IsPoint(row.ActualCenter))
            {
                HideReviewMarker();
                return;
            }

            ValidateReportView();
            var view = reportModel.IActiveView;
            var handle = view == null ? IntPtr.Zero : new IntPtr(view.GetViewHWndx64());
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Không lấy được khung nhìn để đánh dấu Cần xem.");
            if (reviewViewHandle != handle)
            {
                ClearReviewMarker();
                reviewMarkerView = view;
                reviewViewHandle = handle;
                reviewMarkerEvents = view as DModelViewEvents_Event;
                if (reviewMarkerEvents != null)
                {
                    reviewMarkerEvents.ViewChangeNotify += ReviewMarkerViewChanged;
                    reviewMarkerEvents.RepaintPostNotify += PostReviewMarker;
                }
            }
            reviewMarkerAnchor = row.MissingIntent?.Evidence.LocalInterferenceMm3 == null &&
                reviewAnchors.TryGetValue(row.Id, out CheckHoleDirectMark mark) && IsPoint(mark.Entry)
                ? mark.Entry : row.ActualCenter;
            try { DrawReviewMarker(); }
            catch
            {
                HideReviewMarker();
                throw;
            }
            Debug.WriteLine("[CH_REVIEW] marker row=" + row.Id + " screen=" + reviewMarkerScreenPoint);
        }

        private int ReviewMarkerViewChanged(object view) => PostReviewMarker();

        private int PostReviewMarker()
        {
            if (reviewMarkerPosted || reviewMarkerAnchor == null || reportInvalidated || resultsForm == null
                || !resultsForm.IsHandleCreated || resultsForm.IsDisposed || resultsForm.Disposing) return 0;
            var postedView = reviewMarkerView;
            reviewMarkerPosted = true;
            // Read the view transform after SOLIDWORKS has returned from its drawing event.
            try
            {
                resultsForm.BeginInvoke((System.Windows.Forms.MethodInvoker)(() =>
                {
                    reviewMarkerPosted = false;
                    if (!ReferenceEquals(reviewMarkerView, postedView) || running || reportInvalidated || reportDestroyed ||
                        (checkHoleFrame != IntPtr.Zero && !IsCheckHoleFrameEnabled(checkHoleFrame)))
                        return;
                    try { DrawReviewMarker(); }
                    catch (Exception ex)
                    {
                        HideReviewMarker();
                        Debug.WriteLine("[CH_REVIEW] marker redraw: " + ex.Message);
                    }
                }));
            }
            catch (InvalidOperationException) { reviewMarkerPosted = false; }
            return 0;
        }

        private void DrawReviewMarker()
        {
            if (reviewMarkerAnchor == null || reviewMarkerView == null || reportInvalidated || reportDestroyed) return;
            if (!CheckHoleViewportLayer.GetViewport(reviewViewHandle, out Rectangle client, out Point origin))
            {
                HideReviewMarkerLayer();
                return;
            }
            double[] transform = ToDoubleArray(reviewMarkerView.Transform?.ArrayData);
            if (transform.Length < 13 || transform.Take(13).Any(x => !MissingHolePoint.Finite(x)))
            {
                HideReviewMarkerLayer();
                return;
            }
            CheckHolePerspective perspective = null;
            if (reviewMarkerView.HasPerspective())
            {
                double[] eye = ToDoubleArray(reviewMarkerView.GetEyePoint());
                double distance = reviewMarkerView.GetIsoPlaneDistance();
                if (!IsPoint(eye) || !MissingHolePoint.Finite(distance) || distance <= 0 || transform[12] <= 0)
                {
                    HideReviewMarkerLayer();
                    return;
                }
                perspective = new CheckHolePerspective(eye, distance, transform);
            }
            PointF mapped = CheckHoleMarkPainter.Project(reviewMarkerAnchor, transform, Point.Empty, perspective);
            const int half = 13;
            if (!MissingHolePoint.Finite(mapped.X) || !MissingHolePoint.Finite(mapped.Y)
                || mapped.X < half || mapped.X >= client.Width - half || mapped.Y < half || mapped.Y >= client.Height - half)
            {
                HideReviewMarkerLayer();
                return;
            }
            Point pixel = Point.Round(mapped);
            var screen = new Point(origin.X + pixel.X, origin.Y + pixel.Y);
            if (reviewMarkerScreenPoint == screen) return;
            IntPtr owner = CheckHoleViewportLayer.Root(reviewViewHandle);
            if (owner == IntPtr.Zero) return;
            if (reviewMarkerLayer == null) reviewMarkerLayer = new CheckHoleViewportLayer(owner);
            if (reviewMarkerBitmap == null)
            {
                reviewMarkerBitmap = new Bitmap(2 * half + 1, 2 * half + 1, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var graphics = Graphics.FromImage(reviewMarkerBitmap))
                using (var outline = new Pen(Color.FromArgb(240, 23, 27, 34), 5f))
                using (var stroke = new Pen(Color.White, 2.6f))
                {
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    foreach (Pen pen in new[] { outline, stroke })
                    {
                        graphics.DrawLine(pen, half - 8, half - 8, half + 8, half + 8);
                        graphics.DrawLine(pen, half - 8, half + 8, half + 8, half - 8);
                    }
                }
            }
            reviewMarkerLayer.Present(reviewMarkerBitmap, new Point(screen.X - half, screen.Y - half));
            reviewMarkerScreenPoint = screen;
        }

        private void HideReviewMarkerLayer()
        {
            reviewMarkerLayer?.Hide();
            reviewMarkerScreenPoint = null;
        }

        private void HideReviewMarker()
        {
            reviewMarkerAnchor = null;
            HideReviewMarkerLayer();
        }

        private void ClearReviewMarker()
        {
            HideReviewMarker();
            if (!reportDestroyed && reviewMarkerEvents != null)
            {
                try { reviewMarkerEvents.ViewChangeNotify -= ReviewMarkerViewChanged; } catch { }
                try { reviewMarkerEvents.RepaintPostNotify -= PostReviewMarker; } catch { }
            }
            reviewMarkerEvents = null;
            reviewMarkerView = null;
            reviewViewHandle = IntPtr.Zero;
            reviewMarkerLayer?.Dispose();
            reviewMarkerLayer = null;
            reviewMarkerBitmap?.Dispose();
            reviewMarkerBitmap = null;
        }

        private void RefreshProductionPreview(string reason = "Snapshot", bool resolveSelectedVisibility = false)
        {
            try
            {
                if (AutoCreateMarkers || HasNativeSketchReport)
                {
                    if (lastReport != null)
                        SetProductionStatus(!ShowTransientMarkers ? "Dấu sketch Check Hole đang ẩn."
                            : lastReport.MarkerStatus ?? "Bấm Kiểm tra lại để vẽ sketch cho kết quả này.");
                    return;
                }
                if (!ShowTransientMarkers || lastReport == null)
                {
                    ClearHolePreview(reason);
                    SetProductionStatus(ShowTransientMarkers ? null : "Dấu 3D tạm đã tắt.");
                    return;
                }
                ValidateReportView();
                Cg25ClearCandidatePreview();
                CheckHoleDirectMark[] marks = BuildProductionMarks(out int requested, out int missingAnchor);
                Debug.WriteLine("[CH_UX] version=" + CheckHoleEngineVersion + " doc=" + lastReport.AssemblyTitle
                    + " mode=Production show3d=True reason=" + reason);
                Debug.WriteLine("[CH_UX] snapshot ng=" + (lastReport.NgStacks + lastReport.PatternNg + lastReport.MissingHoles)
                    + " review=" + (lastReport.MissingIntent?.Review ?? 0) + " oneSided=" + (lastReport.MissingIntent?.OneSided ?? 0)
                    + " unverified=" + (lastReport.MissingIntent?.Unverified ?? 0));
                Debug.WriteLine("[CH_MARK] planned=" + requested + " ng=" + marks.Count(m => m.Verdict == CheckHoleUiVerdict.Ng)
                    + " review=" + marks.Count(m => m.Verdict == CheckHoleUiVerdict.Review) + " eligible=" + marks.Length
                    + " missingAnchor=" + missingAnchor);
                if (marks.Length == 0)
                {
                    ClearProductionOverlay(reason);
                    SetProductionStatus(missingAnchor > 0 ? "Các dòng thiếu tọa độ mặt chỉ hiện trong bảng." : null);
                    return;
                }
                productionMarks = marks;
                EnsureProductionGeometry();
                productionTransform = null;
                productionFrames = 0;
                productionTimer = productionTimer ?? new System.Windows.Forms.Timer { Interval = 50 };
                productionTimer.Tick -= ProductionTimerTick;
                productionTimer.Tick += ProductionTimerTick;
                productionTimer.Start();
                UpdateProductionLayer(resolveSelectedVisibility);
            }
            catch (Exception ex)
            {
                ClearHolePreview("RendererError");
                SetProductionStatus("Chưa hiện được dấu 3D. Chọn dòng để tìm vị trí.");
                Debug.WriteLine("[CH_MARK] attach result=FAIL " + ex);
            }
        }

        private CheckHoleDirectMark[] BuildProductionMarks(out int requested, out int missingAnchor, bool nativeSketch = false)
        {
            requested = missingAnchor = 0;
            var marks = new List<CheckHoleDirectMark>();
            var geometry = lastReport.PartRelations?.ExpectedHoleCandidates.ToDictionary(c => c.Id);
            var ordered = lastReport.Rows.Where(r => r.MarkNumber.HasValue)
                .OrderByDescending(r => ReferenceEquals(r, previewFocus))
                .ThenBy(r => CheckHoleUiPolicy.Priority(CheckHoleUiPolicy.Verdict(r))).ThenBy(r => r.MarkNumber);
            foreach (CheckHoleReportRow row in ordered)
            {
                bool selected = ReferenceEquals(row, previewFocus);
                CheckHoleUiVerdict verdict = CheckHoleUiPolicy.Verdict(row);
                if (verdict != CheckHoleUiVerdict.Ng && verdict != CheckHoleUiVerdict.Review
                    && !(selected && verdict == CheckHoleUiVerdict.OneSidedOk)) continue;
                if (nativeSketch && verdict != CheckHoleUiVerdict.Ng && verdict != CheckHoleUiVerdict.Review) continue;
                requested++;
                var mark = new CheckHoleDirectMark { Number = row.MarkNumber.Value, Verdict = verdict, Selected = selected,
                    ReportPoint = row.ActualCenter, Source = row.ReferenceComponent, Target = row.ActualComponent };
                var evidence = row.MissingIntent?.Evidence;
                if (evidence != null)
                {
                    if (evidence.Entry.Valid && evidence.Exit.Valid && geometry != null && geometry.TryGetValue(evidence.Id, out var candidate))
                    {
                        mark.Entry = evidence.Entry.Array();
                        mark.Exit = evidence.Exit.Array();
                        mark.EntryNormal = OutwardNormal(candidate.OverlayEntryNormalWorld, mark.Entry, mark.Exit);
                        mark.ExitNormal = OutwardNormal(candidate.OverlayExitNormalWorld, mark.Exit, mark.Entry);
                        mark.DiameterM = evidence.FiniteDiameter ? evidence.DiameterMm * 0.001 : 0;
                    }
                    mark.Evidence = evidence.Coverage;
                    mark.Label = verdict == CheckHoleUiVerdict.Ng ? "THIẾU LỖ"
                        : verdict == CheckHoleUiVerdict.Review ? "CẦN KIỂM TRA" : "MỘT PHÍA OK";
                }
                else
                {
                    mark.Label = row.Kind == "Pattern" ? "LỆCH PATTERN" : "LỆCH LỖ";
                    mark.Evidence = row.Reason;
                    if (markerRows.TryGetValue(row.Id, out MarkerRow legacy))
                    {
                        HoleAxis reference = legacy.Stack?.Reference ?? legacy.Pattern?.ExpectedHole;
                        HoleAxis target = legacy.Actual ?? legacy.Pattern?.ActualHole;
                        if (legacy.Stack?.Stack.MatchSource == HoleMatchSource.FarMisalignmentRecovery)
                            reference = legacy.Stack.Stack.FarMarkerRelations.FirstOrDefault(r => ReferenceEquals(r.SourceHole, target))?.CounterpartHole ?? reference;
                        if (TryGetClosestMouthPair(reference, target, out double[] referenceMouth, out double[] mouth))
                        {
                            mark.Entry = legacy.Pattern == null ? mouth : ProjectPointToPlaneAlongDirection(legacy.Pattern.ActualCenter, mouth, target.Direction);
                            if (nativeSketch && IsPoint(mark.Entry))
                            {
                                mark.EntryNormal = OutwardNormal(target.Direction, mouth, target.Center);
                                double[] entry = legacy.Pattern == null ? referenceMouth
                                    : ProjectPointToPlaneAlongDirection(legacy.Pattern.ExpectedCenter, referenceMouth, reference.Direction);
                                if (IsPoint(entry) && Distance(entry, mark.Entry) > 1e-10)
                                {
                                    mark.ConnectionStart = entry;
                                    mark.ConnectionStartLocation = reference.ComponentOccurrence + "|" + QuantizePoint(entry, 0.00002);
                                }
                            }
                        }
                    }
                    if (!IsPoint(mark.Entry)) mark.Entry = row.ActualCenter;
                }
                if (!IsPoint(mark.Entry) || (nativeSketch && mark.ConnectionStart == null && !IsDirection(mark.EntryNormal)))
                {
                    missingAnchor++;
                    continue;
                }
                mark.EntryLocation = mark.Target + "|" + QuantizePoint(mark.Entry, 0.00002);
                if (IsPoint(mark.Exit)) mark.ExitLocation = mark.Target + "|" + QuantizePoint(mark.Exit, 0.00002);
                marks.Add(mark);
            }
            return marks.ToArray();
        }

        private static double[] OutwardNormal(double[] normal, double[] front, double[] back)
        {
            if (!IsDirection(normal) || !IsPoint(front) || !IsPoint(back)) return null;
            double[] unit = Normalize(normal);
            return Dot(unit, Subtract(front, back)) < 0 ? Scale(unit, -1) : unit;
        }

        private void ProductionTimerTick(object sender, EventArgs args)
        {
            if (running || reportInvalidated || reportDestroyed || productionPreparingGeometry || productionUpdating) return;
            if (checkHoleFrame != IntPtr.Zero && !IsCheckHoleFrameEnabled(checkHoleFrame)) return;
            productionUpdating = true;
            try { UpdateProductionLayer(); }
            catch (Exception ex)
            {
                ClearProductionOverlay("ViewportUnavailable");
                SetProductionStatus("Viewport chưa hiện được dấu. Chọn dòng để tìm vị trí.");
                Debug.WriteLine("[CH_MARK] draw result=FAIL " + ex.Message);
            }
            finally { productionUpdating = false; }
        }

        private void UpdateProductionLayer(bool resolveSelectedVisibility = false)
        {
            if (productionMarks == null || reportModel == null || reportInvalidated) return;
            ModelView view = reportModel.IActiveView;
            if (view == null) { SuspendProductionLayer(); return; }
            var hwnd = new IntPtr(view.GetViewHWndx64());
            if (checkHoleViewBookmark?.WireframeMark != null
                && (checkHoleViewBookmark.Handle != hwnd || view.DisplayMode != WireframeMode))
                RestoreOccludedView();
            int? wireframeMark = checkHoleViewBookmark?.WireframeMark;
            IntPtr root = CheckHoleViewportLayer.Root(hwnd);
            if (!CheckHoleViewportLayer.IsForeground(root) || !CheckHoleViewportLayer.GetViewport(hwnd, out Rectangle client, out Point origin))
            {
                SuspendProductionLayer();
                return;
            }
            double[] transform = ToDoubleArray(view.Transform?.ArrayData);
            double[] orientation = ToDoubleArray(view.Orientation3?.ArrayData);
            if (transform.Length < 13 || orientation.Length < 9 || transform.Take(13).Any(x => !MissingHolePoint.Finite(x))
                || !IsDirection(new[] { orientation[2], orientation[5], orientation[8] }))
            {
                SuspendProductionLayer();
                return;
            }
            CheckHolePerspective perspective = null;
            if (view.HasPerspective())
            {
                double[] eye = ToDoubleArray(view.GetEyePoint());
                double distance = view.GetIsoPlaneDistance();
                if (!IsPoint(eye) || !MissingHolePoint.Finite(distance) || distance <= 0 || transform[12] <= 0)
                {
                    SuspendProductionLayer();
                    SetProductionStatus("Chưa xác định được góc phối cảnh. Chọn dòng để tìm vị trí.");
                    return;
                }
                perspective = new CheckHolePerspective(eye, distance, transform);
            }
            Rectangle clip = client;
            var visible = ToDoubleArray(view.GetVisibleBox());
            if (visible.Length >= 4 && visible.Take(4).All(MissingHolePoint.Finite))
            {
                // GetVisibleBox returns screen coordinates, Transform returns
                // client pixels in GetViewHWndx64.
                var area = Rectangle.FromLTRB((int)visible[0] - origin.X, (int)visible[1] - origin.Y,
                    (int)visible[2] - origin.X, (int)visible[3] - origin.Y);
                if (area.Width > 20 && area.Height > 20) clip = Rectangle.Intersect(client, area);
            }
            if (clip.Width < 30 || clip.Height < 30) { SuspendProductionLayer(); return; }
            if (productionLayer == null || productionLayer.Owner != root || productionViewHandle != hwnd)
            {
                if (productionLayer != null) Debug.WriteLine("[CH_MARK] clear reason=ViewChange viewId=" + productionViewHandle);
                productionLayer?.Dispose();
                productionLayer = new CheckHoleViewportLayer(root);
                productionViewHandle = hwnd;
                productionTransform = null;
                Debug.WriteLine("[CH_MARK] attach result=OK viewId=" + hwnd + " handler=ProjectedViewport");
            }
            bool perspectiveChanged = perspective == null ? productionPerspective != null : productionPerspective == null
                || perspective.PlaneDistance != productionPerspective.PlaneDistance
                || !perspective.EyeScreen.SequenceEqual(productionPerspective.EyeScreen);
            if (!visibilityPending && !perspectiveChanged && clip == productionClip && origin == productionOrigin && productionTransform != null
                && productionTransform.SequenceEqual(transform)) return;

            var camera = Normalize(new[] { orientation[2], orientation[5], orientation[8] });
            if (visibilityCamera == null || Dot(visibilityCamera, camera) < 0.99998 || perspectiveChanged
                || (perspective != null && !perspective.EyeWorld.SequenceEqual(productionPerspective.EyeWorld)))
            {
                productionVisibility.Clear();
                visibilityProgress.Clear();
                visibilityCamera = camera;
            }
            visibilityClock.Restart();
            visibilityQueries = 0;
            visibilityPending = false;
            using (Bitmap frame = CheckHoleMarkPainter.Paint(productionMarks, transform, camera, clip,
                (mark, point, direction) => (mark.Selected && mark.Number == wireframeMark)
                    || IsDirectMarkVisible(mark, point, direction, perspective?.EyeWorld, resolveSelectedVisibility && mark.Selected),
                out int count, out int labels, perspective))
            {
                if (frame == null) productionLayer.Hide();
                else productionLayer.Present(frame, new Point(origin.X + clip.X, origin.Y + clip.Y));
                productionRendered = count;
                productionLabels = labels;
            }
            productionClip = clip;
            productionOrigin = origin;
            productionTransform = transform;
            productionPerspective = perspective;
            if (++productionFrames == 1 || EnableDiagnostics)
                Debug.WriteLine("[CH_MARK] draw frame=" + productionFrames + " rendered=" + productionRendered
                    + " dropped=" + (productionMarks.Length - productionRendered) + " labels=" + productionLabels
                    + " selected=" + (previewFocus?.MarkNumber ?? 0));
            string status = "Dấu 3D tạm: " + productionRendered + "/" + productionMarks.Length + " trong khung nhìn.";
            if (wireframeMark.HasValue) status += " Vị trí " + wireframeMark + " đang xem qua khung dây tạm.";
            if (productionRendered > productionLabels) status += " Đối chiếu số trên bảng.";
            SetProductionStatus(status);
        }

        private bool IsDirectMarkVisible(CheckHoleDirectMark mark, double[] point, double[] direction, double[] eye, bool resolve)
        {
            if (productionVisibility.TryGetValue(mark.Number, out bool visible)) return visible;
            var start = Add(point, Scale(direction, 0.00006));
            visibilityProgress.TryGetValue(mark.Number, out int next);
            double limit = eye == null ? double.PositiveInfinity : Dot(Subtract(eye, start), direction);
            for (int i = next; i < productionOccluders.Length; ++i)
            {
                CheckHoleOccluder occluder = productionOccluders[i];
                if (mark.EntryNormal == null && string.Equals(occluder.Occurrence, mark.Target, StringComparison.OrdinalIgnoreCase)) continue;
                if (!CheckHoleVisibilityMesh.RayCrossesBox(start, direction, occluder.Bounds, limit)) continue;
                // A row click must resolve the selected ray before deciding to
                // try the opposite face or wireframe. Background frames stay budgeted.
                if (!resolve && (visibilityQueries >= 128 || (visibilityQueries > 0 && visibilityClock.ElapsedMilliseconds >= 12)))
                {
                    visibilityPending = true;
                    visibilityProgress[mark.Number] = i;
                    return false;
                }
                visibilityQueries++;
                if (occluder.Mesh == null || occluder.Mesh.Blocks(start, direction, limit))
                {
                    productionVisibility[mark.Number] = false;
                    visibilityProgress.Remove(mark.Number);
                    return false;
                }
            }
            productionVisibility[mark.Number] = true;
            visibilityProgress.Remove(mark.Number);
            return true;
        }

        private bool IsSelectedProductionMarkOccluded(int number)
        {
            var mark = productionMarks?.FirstOrDefault(m => m.Selected && m.Number == number);
            ModelView view = reportModel?.IActiveView;
            if (mark == null || view == null) return false;
            double[] orientation = ToDoubleArray(view.Orientation3?.ArrayData);
            if (orientation.Length < 9) return false;
            var camera = Normalize(new[] { orientation[2], orientation[5], orientation[8] });
            if (!IsDirection(camera)) return false;
            CheckHolePerspective perspective = null;
            if (view.HasPerspective())
            {
                double[] transform = ToDoubleArray(view.Transform?.ArrayData);
                double[] eye = ToDoubleArray(view.GetEyePoint());
                double distance = view.GetIsoPlaneDistance();
                if (transform.Length < 13 || transform[12] <= 0 || !IsPoint(eye)
                    || transform.Take(13).Any(x => !MissingHolePoint.Finite(x))
                    || !MissingHolePoint.Finite(distance) || distance <= 0) return false;
                perspective = new CheckHolePerspective(eye, distance, transform);
            }
            CheckHoleMarkPainter.FacingSurface(mark, camera, perspective, out double[] point, out _, out double[] direction);
            var start = Add(point, Scale(direction, 0.00006));
            double limit = perspective == null ? double.PositiveInfinity : Dot(Subtract(perspective.EyeWorld, start), direction);
            foreach (CheckHoleOccluder occluder in productionOccluders)
            {
                if (mark.EntryNormal == null && string.Equals(occluder.Occurrence, mark.Target, StringComparison.OrdinalIgnoreCase)) continue;
                if (CheckHoleVisibilityMesh.RayCrossesBox(start, direction, occluder.Bounds, limit)
                    && (occluder.Mesh == null || occluder.Mesh.Blocks(start, direction, limit))) return true;
            }
            return false;
        }

        private void SuspendProductionLayer()
        {
            productionLayer?.Hide();
            productionTransform = null;
        }

        private void SetProductionStatus(string value)
        {
            if (productionStatus == value && lastReport?.IntentPreviewStatus == value) return;
            productionStatus = value;
            if (lastReport != null) lastReport.IntentPreviewStatus = value;
            resultsForm?.SetPreviewStatus(value);
        }

        private void ClearProductionOverlay(string reason)
        {
            RestoreOccludedView();
            if (productionMarks != null || productionLayer != null)
                Debug.WriteLine("[CH_MARK] clear reason=" + reason + " viewId=" + productionViewHandle);
            if (productionTimer != null)
            {
                productionTimer.Stop();
                productionTimer.Tick -= ProductionTimerTick;
                productionTimer.Dispose();
                productionTimer = null;
            }
            productionLayer?.Dispose();
            productionLayer = null;
            productionViewHandle = IntPtr.Zero;
            productionMarks = null;
            productionTransform = null;
            productionPerspective = null;
            productionVisibility.Clear();
            visibilityProgress.Clear();
            if (reason != "ToggleOff")
            {
                productionOccluders = Array.Empty<CheckHoleOccluder>();
                productionGeometryReport = null;
            }
            visibilityCamera = null;
            visibilityPending = false;
            productionRendered = productionLabels = 0;
            productionStatus = null;
        }

        private void SaveCheckHoleView()
        {
            ModelView view = reportModel.IActiveView;
            if (view == null) return;
            var handle = new IntPtr(view.GetViewHWndx64());
            if (checkHoleViewBookmark?.Handle == handle) return;
            ResetCheckHoleView();
            checkHoleViewBookmark = new ViewBookmark { Handle = handle, View = view,
                Orientation = ToDoubleArray(view.Orientation3?.ArrayData),
                Translation = ToDoubleArray(view.Translation3?.ArrayData), Scale = view.Scale2, Perspective = view.HasPerspective() };
            resultsForm?.SetRestoreViewAvailable(true);
        }

        private void ShowOccludedMark(int number)
        {
            ViewBookmark state = checkHoleViewBookmark;
            if (state == null) return;
            int displayMode = state.View.DisplayMode;
            if (displayMode != WireframeMode)
            {
                state.View.DisplayMode = WireframeMode;
                if (state.View.DisplayMode != WireframeMode) return;
                state.PreviousDisplayMode = displayMode;
            }
            state.WireframeMark = number;
            Debug.WriteLine("[CH_MARK] locate result=WIREFRAME selected=" + number + " viewId=" + state.Handle);
            reportModel.GraphicsRedraw2();
            RefreshProductionPreview("SelectionWireframe");
        }

        private void RestoreOccludedView()
        {
            ViewBookmark state = checkHoleViewBookmark;
            if (state?.WireframeMark == null) return;
            int? previousMode = state.PreviousDisplayMode;
            state.WireframeMark = state.PreviousDisplayMode = null;
            productionTransform = null;
            if (!previousMode.HasValue || reportDestroyed) return;
            try
            {
                if (new IntPtr(state.View.GetViewHWndx64()) == state.Handle && state.View.DisplayMode == WireframeMode)
                    state.View.DisplayMode = previousMode.Value;
            }
            catch (Exception ex) { Debug.WriteLine("[CH_MARK] restoreDisplay result=FAIL " + ex.Message); }
        }

        private void RestoreCheckHoleView()
        {
            ViewBookmark state = checkHoleViewBookmark;
            ResetCheckHoleView();
            if (state == null || reportModel == null || reportInvalidated) return;
            try
            {
                ModelView view = reportModel.IActiveView;
                if (view == null || new IntPtr(view.GetViewHWndx64()) != state.Handle) return;
                if (state.Orientation.Length >= 13 && mathUtility.CreateTransform(state.Orientation) is MathTransform orientation)
                    view.Orientation3 = orientation;
                view.Scale2 = state.Scale;
                if (state.Translation.Length >= 3 && mathUtility.CreateVector(state.Translation) is MathVector translation)
                    view.Translation3 = translation;
                if (state.Perspective != view.HasPerspective())
                {
                    if (state.Perspective) view.AddPerspective();
                    else view.RemovePerspective();
                }
                reportModel.ClearSelection2(true);
                reportModel.GraphicsRedraw2();
                PreviewReportRow(null);
            }
            catch (Exception ex) { Debug.WriteLine("[CH_MARK] restoreView result=FAIL " + ex.Message); }
        }

        private void ResetCheckHoleView()
        {
            RestoreOccludedView();
            checkHoleViewBookmark = null;
            resultsForm?.SetRestoreViewAvailable(false);
        }
    }
}
