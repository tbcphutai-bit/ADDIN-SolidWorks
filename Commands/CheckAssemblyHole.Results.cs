using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        public bool EnableDiagnostics { get; set; }
        public bool AutoCreateMarkers { get; set; } = true;
        // Keep the proven close behavior until the deferred rebuild path has a CAD benchmark.
        public bool UseDeferredMarkerRebuild { get; set; }
        private bool running;
        private bool cancelRequested;
        private bool closeRequested;
        private long lastMessagePump;
        private CheckHoleResultsForm resultsForm;
        private CheckHoleReport lastReport;
        private ModelDoc2 reportModel;
        private AssemblyDoc reportEvents;
        private DSldWorksEvents_Event reportApplicationEvents;
        private WindowsFormsSynchronizationContext reportUiContext;
        private bool reportInvalidated;
        private bool reportDestroyed;
        private string reportState;
        private CheckHoleReport nativeSketchReport;
        private string nativeRedSketchName, nativeOverviewSketchName, nativeDetailSketchName;
        private readonly Dictionary<string, Component2> reportComponents =
            new Dictionary<string, Component2>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, MarkerRow> markerRows = new Dictionary<int, MarkerRow>();
        public event Action<Control> ResultsViewReady;

        private sealed class MarkerRow
        {
            public HoleStackResult Stack;
            public HoleAxis Actual;
            public PatternIssue Pattern;
        }

        private sealed class ReviewRegion
        {
            public int Zone;
            public string Name;
            public IReadOnlyList<CheckHoleReportRow> Rows;
            public double[] Normal;
        }

        private readonly List<ReviewRegion> reviewRegions = new List<ReviewRegion>();
        private readonly Dictionary<int, CheckHoleDirectMark> reviewAnchors = new Dictionary<int, CheckHoleDirectMark>();
        private readonly HashSet<int> reviewedEvidenceIds = new HashSet<int>();
        private int[] reviewZones = Array.Empty<int>();
        private double[] reviewBox;
        private int reviewLongAxis;
        private int reviewRegionIndex = -1;
        private int? reviewDrawnPointId;
        private CheckHoleReportRow reviewPoint;
        private double reviewScaleM;

        private void ResetReviewRegions()
        {
            reviewRegions.Clear();
            reviewAnchors.Clear();
            reviewedEvidenceIds.Clear();
            reviewZones = Array.Empty<int>();
            reviewBox = null;
            reviewRegionIndex = -1;
            reviewDrawnPointId = null;
            reviewPoint = null;
        }

        private void PrepareReviewRegions(bool preserveViewed = false)
        {
            var previous = preserveViewed ? reviewedEvidenceIds.ToArray() : Array.Empty<int>();
            ResetReviewRegions();
            var rows = lastReport.Rows.Where(r => r.MissingIntent?.Verdict == MissingHoleVerdict.REVIEW_REQUIRED).ToArray();
            if (rows.Length != 0)
            {
                reviewBox = ToDoubleArray((reportModel as AssemblyDoc)?.GetBox(0));
                if (reviewBox.Length != 6 || !reviewBox.All(MissingHolePoint.Finite)
                    || Enumerable.Range(0, 3).Any(axis => reviewBox[axis + 3] < reviewBox[axis]))
                {
                    var positions = rows.Select(r => r.ActualCenter).Where(IsPoint).ToArray();
                    reviewBox = positions.Length == 0 ? new double[6]
                        : Enumerable.Range(0, 3).Select(axis => positions.Min(p => p[axis]))
                            .Concat(Enumerable.Range(0, 3).Select(axis => positions.Max(p => p[axis]))).ToArray();
                }
                var axes = Enumerable.Range(0, 3).OrderByDescending(axis => reviewBox[axis + 3] - reviewBox[axis]).ToArray();
                reviewLongAxis = axes[0];
                double span = Distance(new[] { reviewBox[0], reviewBox[1], reviewBox[2] },
                    new[] { reviewBox[3], reviewBox[4], reviewBox[5] });
                reviewScaleM = Math.Max(0.005, Math.Min(0.055, span * 0.009));
                double regionSpan = Math.Max(0.08, span * 0.35);
                var marks = BuildProductionMarks(out _, out _, nativeSketch: true)
                    .Where(m => m.Verdict == CheckHoleUiVerdict.Review).ToDictionary(m => m.Number);
                foreach (var row in rows)
                {
                    if (row.MarkNumber.HasValue && marks.TryGetValue(row.MarkNumber.Value, out CheckHoleDirectMark mark))
                        reviewAnchors.Add(row.Id, mark);
                }

                foreach (var zone in rows.GroupBy(r => ReviewZoneOf(
                    reviewAnchors.TryGetValue(r.Id, out CheckHoleDirectMark mark) ? mark.Entry : r.ActualCenter))
                    .OrderBy(g => g.Key))
                {
                    foreach (var component in zone.Where(r => reviewAnchors.ContainsKey(r.Id))
                        .GroupBy(r => r.ActualComponent ?? r.ReferenceComponent ?? "Chi tiết", StringComparer.OrdinalIgnoreCase))
                    {
                        var pending = component.OrderBy(r => r.Id).ToList();
                        string partName = component.Key.Split('/').Last();
                        while (pending.Count > 0)
                        {
                            var seed = reviewAnchors[pending[0].Id];
                            var group = pending.Where(r =>
                            {
                                var mark = reviewAnchors[r.Id];
                                return Dot(seed.EntryNormal, mark.EntryNormal) >= 0.95
                                    && Math.Abs(Dot(Subtract(mark.Entry, seed.Entry), seed.EntryNormal)) <= 0.004
                                    && Distance(mark.Entry, seed.Entry) <= regionSpan;
                            }).OrderBy(r => Distance(reviewAnchors[r.Id].Entry, seed.Entry)).Take(12).ToArray();
                            reviewRegions.Add(new ReviewRegion { Zone = zone.Key, Name = partName, Rows = group, Normal = seed.EntryNormal });
                            var grouped = new HashSet<CheckHoleReportRow>(group);
                            pending.RemoveAll(grouped.Contains);
                        }
                    }
                    var unplaced = zone.Where(r => !reviewAnchors.ContainsKey(r.Id)).ToArray();
                    if (unplaced.Length != 0)
                        reviewRegions.Add(new ReviewRegion { Zone = zone.Key, Name = "Chưa định vị được", Rows = unplaced });
                }
                reviewZones = reviewRegions.Select(r => r.Zone).Distinct().ToArray();
                var currentIds = new HashSet<int>(rows.Select(r => r.MissingIntent.Evidence.Id));
                reviewedEvidenceIds.UnionWith(previous.Where(currentIds.Contains));
                Debug.WriteLine("[CH_REVIEW] total=" + rows.Length + " zones=" + reviewZones.Length
                    + " pages=" + reviewRegions.Count + " anchors=" + reviewAnchors.Count);
            }
            PublishReviewProgress();
        }

        private bool IsReviewed(CheckHoleReportRow row) => reviewedEvidenceIds.Contains(row.MissingIntent.Evidence.Id);

        private int ReviewZoneOf(double[] point)
        {
            if (!IsPoint(point)) return 1;
            double extent = reviewBox[reviewLongAxis + 3] - reviewBox[reviewLongAxis];
            if (extent <= 1e-9) return 1;
            double fraction = (point[reviewLongAxis] - reviewBox[reviewLongAxis]) / extent;
            return fraction < 1.0 / 3 ? 0 : fraction < 2.0 / 3 ? 1 : 2;
        }

        private void PublishReviewProgress()
        {
            var labels = reviewZones.Select(zone =>
            {
                var rows = reviewRegions.Where(region => region.Zone == zone).SelectMany(region => region.Rows).ToArray();
                return "Vùng " + (zone + 1) + " · " + rows.Count(IsReviewed) + "/" + rows.Length;
            }).ToArray();
            var current = reviewRegionIndex >= 0 ? reviewRegions[reviewRegionIndex] : null;
            int index = current == null ? -1 : Array.IndexOf(reviewZones, current.Zone);
            string point = reviewPoint != null ? "Điểm #" + reviewPoint.MarkNumber
                + " · " + (IsReviewed(reviewPoint) ? "Đã xem" : "Chưa xem")
                : current != null ? current.Name + " · " + current.Rows.Count + " điểm" : null;
            resultsForm?.SetReviewProgress(labels, index, reviewedEvidenceIds.Count, reviewRegions.Sum(r => r.Rows.Count),
                point, reviewPoint != null && !IsReviewed(reviewPoint),
                reviewRegions.Any(r => r.Rows.Any(row => !IsReviewed(row) && IsPoint(row.ActualCenter))));
        }

        private static void AddReviewStroke(List<CheckHoleDirectMark> strokes, double[] start, double[] end, System.Drawing.Color color)
        {
            strokes.Add(new CheckHoleDirectMark
            {
                ConnectionStart = start, Entry = end, SketchColor = System.Drawing.ColorTranslator.ToWin32(color)
            });
        }

        private Feature BuildReviewDetailSketch(CheckHoleDirectMark mark, HashSet<string> before)
        {
            var strokes = new List<CheckHoleDirectMark>();
            BuildPerpendicularFrame(mark.EntryNormal, out double[] u, out double[] v);
            double[] center = Add(mark.Entry, Scale(mark.EntryNormal, 0.00015));
            double radius = Math.Max(0.003, Math.Min(reviewScaleM * .42, 0.014));
            var axes = new[] { u, v, Scale(u, -1), Scale(v, -1) };
            for (int i = 0; i < axes.Length; i++)
                AddReviewStroke(strokes, Add(center, Scale(axes[i], radius)),
                    Add(center, Scale(axes[(i + 1) % axes.Length], radius)), System.Drawing.Color.White);
            return CreateHoleMarkerSketch(reportModel, strokes,
                System.Drawing.Color.White, ReviewDetailPrefix, before);
        }

        private void SyncReviewSketch(CheckHoleReportRow point)
        {
            if (!HasNativeSketchReport || !ShowTransientMarkers || reviewDrawnPointId == point?.Id) return;
            ValidateNativeSketchEditTarget();
            var model = reportModel;
            Feature feature = null;
            if (point != null && reviewAnchors.TryGetValue(point.Id, out CheckHoleDirectMark mark))
            {
                var before = GetTopLevelFeatureNames(model);
                try
                {
                    feature = BuildReviewDetailSketch(mark, before);
                }
                catch
                {
                    DeleteNewMarkerSketches(model, before);
                    throw;
                }
            }
            DeleteActiveReviewSketch(nativeDetailSketchName);
            nativeDetailSketchName = null;
            if (feature != null)
            {
                feature.Name = ReviewDetailPrefix + "-001";
                nativeDetailSketchName = SafeFeatureName(feature);
            }
            reviewDrawnPointId = point?.Id;
            SetNativeSketchVisibility(true);
        }

        private void FocusReviewPoint(CheckHoleReportRow point)
        {
            try
            {
                running = true;
                SyncReviewSketch(point);
                reviewPoint = point;
            }
            finally { running = false; FlushReportInvalidation(); }
        }

        private Feature GetActiveMarkerSketch(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var feature = (reportModel as AssemblyDoc)?.FeatureByName(name) as Feature;
            return feature != null && IsCheckHoleSketch(feature) ? feature : null;
        }

        private void DeleteActiveReviewSketch(string name)
        {
            Feature sketch = GetActiveMarkerSketch(name);
            if (sketch == null) return;
            reportModel.ClearSelection2(true);
            try
            {
                if (!sketch.Select2(false, 0) || !reportModel.Extension.DeleteSelection2(0))
                    throw new InvalidOperationException("Không dọn được sketch vùng: " + name);
            }
            finally { reportModel.ClearSelection2(true); }
        }

        private void OpenReviewRegion(int index)
        {
            if (index < -1 || index >= reviewRegions.Count || running) return;
            try
            {
                ValidateReportView();
                running = true;
                SyncReviewSketch(null);
                reviewRegionIndex = index;
                reviewPoint = null;
                if (index < 0) RestoreCheckHoleView();
                else if (reviewRegions[index].Normal != null)
                {
                    SaveCheckHoleView();
                    OrientViewAxis(reviewRegions[index].Normal, false);
                    ZoomToReviewRegion(reviewRegions[index]);
                    reportModel.GraphicsRedraw2();
                }
                PublishReviewProgress();
            }
            catch (Exception ex) { PublishResultText("Chưa mở được vùng: " + ex.Message); }
            finally { running = false; FinishResultsUi(); FlushReportInvalidation(); }
        }

        private void OpenReviewZone(int index)
        {
            if (index == -1) { OpenReviewRegion(-1); return; }
            if (index < 0 || index >= reviewZones.Length) return;
            int zone = reviewZones[index];
            int first = reviewRegions.FindIndex(r => r.Zone == zone && r.Rows.Any(row => !IsReviewed(row) && IsPoint(row.ActualCenter)));
            OpenReviewRegion(first >= 0 ? first : reviewRegions.FindIndex(r => r.Zone == zone));
        }

        private void ZoomToReviewRegion(ReviewRegion region)
        {
            var points = region.Rows.Select(r => reviewAnchors[r.Id].Entry).ToArray();
            ZoomToModelPoints(points, Math.Max(0.012, reviewScaleM * 2));
        }

        private void StepReview(bool markViewed)
        {
            if (running || lastReport == null) return;
            try
            {
                ValidateReportView();
                if (markViewed)
                {
                    if (reviewPoint == null) return;
                    reviewedEvidenceIds.Add(reviewPoint.MissingIntent.Evidence.Id);
                }
                var queue = reviewRegions.SelectMany((region, i) => region.Rows.Select(row => new { Row = row, Region = i })).ToList();
                int start = reviewPoint == null
                    ? (reviewRegionIndex < 0 ? 0 : queue.FindIndex(x => x.Region == reviewRegionIndex))
                    : queue.FindIndex(x => ReferenceEquals(x.Row, reviewPoint)) + 1;
                var next = queue.Skip(start).Concat(queue.Take(start)).FirstOrDefault(x => !IsReviewed(x.Row) && IsPoint(x.Row.ActualCenter));
                if (next != null)
                {
                    if (next.Region != reviewRegionIndex) OpenReviewRegion(next.Region);
                    if (next.Region == reviewRegionIndex && TryFindReportRow(next.Row))
                        FocusReviewPoint(next.Row);
                }
                else if (markViewed) FocusReviewPoint(null);
                PublishReviewProgress();
            }
            catch (Exception ex) { PublishResultText("Chưa định vị được điểm Cần xem: " + ex.Message); }
        }

        internal Action<Action> RunResultAction { get; set; }

        private void ExecuteResultAction(Action action)
        {
            if (RunResultAction == null) action();
            else RunResultAction(action);
        }

        private string ExecuteResultAction(Func<string> action)
        {
            string result = "Hãy hoàn tất lệnh add-in đang chạy trước.";
            ExecuteResultAction(() => { result = action(); });
            return result;
        }

        private void EnsureResultsForm()
        {
            if (resultsForm != null && !resultsForm.IsDisposed) return;
            resultsForm = new CheckHoleResultsForm(
                (diagnostic, markers) => ExecuteResultAction(() =>
                {
                    EnableDiagnostics = diagnostic;
                    AutoCreateMarkers = markers;
                    Run();
                }),
                () => cancelRequested = true,
                row => ExecuteResultAction(() => FindReportRow(row)),
                rows => ExecuteResultAction(() => MarkReportRows(rows)));
            resultsForm.FormClosed += (s, e) =>
            {
                ClearHolePreview();
                UnbindReportEvents();
                resultsForm = null; lastReport = null; reportModel = null; reportState = null;
                nativeSketchReport = null;
                ResetReviewRegions();
                markerRows.Clear(); reportComponents.Clear();
                missingPatternBodies.Clear();
                skippedPatternHoles.Clear();
            };
            resultsForm.SetOptions(EnableDiagnostics, AutoCreateMarkers);
            resultsForm.SetPreviewVisibleSilently(ShowTransientMarkers);
            resultsForm.PreviewVisibilityAction = visible => ExecuteResultAction(() => SetProductionPreviewVisible(visible));
            resultsForm.PreviewSelectionAction = row => ExecuteResultAction(() => PreviewReportRow(row));
            resultsForm.RestoreViewAction = () => ExecuteResultAction(() => RestoreCheckHoleView());
            resultsForm.RemoveLegacyMarkersAction = () => ExecuteResultAction(() => RemoveSavedCheckHoleSketches());
            resultsForm.OpenReviewRegionAction = region => ExecuteResultAction(() => OpenReviewZone(region));
            resultsForm.ReviewStepAction = viewed => ExecuteResultAction(() => StepReview(viewed));
            resultsForm.PublishNotice = PublishResultText;
            resultsForm.TopLevel = false;
            resultsForm.FormBorderStyle = FormBorderStyle.None;
            resultsForm.MinimumSize = System.Drawing.Size.Empty;
            ResultsViewReady?.Invoke(resultsForm);
        }

        private bool CheckCanceled()
        {
            if (IsCanceled()) cancelRequested = true;
            long now = Stopwatch.GetTimestamp();
            if (running && now - lastMessagePump >= Stopwatch.Frequency / 10)
            {
                lastMessagePump = now;
                Application.DoEvents();
                if (IsCanceled()) cancelRequested = true;
            }
            return cancelRequested;
        }

        public void CloseResults()
        {
            closeRequested = true;
            cancelRequested = true;
            ClearHolePreview("Close");
            ResetCheckHoleView();
            UnbindReportEvents();
            if (!running && resultsForm != null && !resultsForm.IsDisposed) resultsForm.Close();
        }

        private void FinishResultsUi()
        {
            if (resultsForm == null || resultsForm.IsDisposed) return;
            resultsForm.SetBusy(false, null);
            if (closeRequested) resultsForm.Close();
        }

        private void ThrowIfCanceled()
        {
            if (CheckCanceled()) throw new OperationCanceledException("Đã hủy CHECK HOLE; kết quả chưa hoàn tất.");
        }

        private void BindReportEvents(ModelDoc2 model)
        {
            UnbindReportEvents();
            reportEvents = model as AssemblyDoc;
            if (reportEvents == null) return;
            reportUiContext = new WindowsFormsSynchronizationContext();
            try { reportEvents.ModifyNotify += InvalidateIntentOverlay; } catch { }
            try { reportEvents.RegenNotify += InvalidateIntentOverlay; } catch { }
            try { reportEvents.ComponentMoveNotify += InvalidateIntentOverlay; } catch { }
            try { reportEvents.ActiveConfigChangeNotify += InvalidateIntentOverlay; } catch { }
            try { reportEvents.FileSaveNotify += InvalidateSavedReport; } catch { }
            try { reportEvents.FileSaveAsNotify2 += InvalidateSavedReport; } catch { }
            try { reportEvents.DestroyNotify2 += ReleaseDestroyedReport; } catch { }
            reportApplicationEvents = swApp as DSldWorksEvents_Event;
            if (reportApplicationEvents == null) return;
            try { reportApplicationEvents.ActiveModelDocChangeNotify += InvalidateActiveReport; } catch { }
        }

        private void UnbindReportEvents()
        {
            AssemblyDoc old = reportEvents;
            reportEvents = null;
            if (old != null)
            {
                try { old.ModifyNotify -= InvalidateIntentOverlay; } catch { }
                try { old.RegenNotify -= InvalidateIntentOverlay; } catch { }
                try { old.ComponentMoveNotify -= InvalidateIntentOverlay; } catch { }
                try { old.ActiveConfigChangeNotify -= InvalidateIntentOverlay; } catch { }
                try { old.FileSaveNotify -= InvalidateSavedReport; } catch { }
                try { old.FileSaveAsNotify2 -= InvalidateSavedReport; } catch { }
                try { old.DestroyNotify2 -= ReleaseDestroyedReport; } catch { }
            }
            DSldWorksEvents_Event oldApp = reportApplicationEvents;
            reportApplicationEvents = null;
            if (oldApp != null)
            {
                try { oldApp.ActiveModelDocChangeNotify -= InvalidateActiveReport; } catch { }
            }
            // The marshaling control is shared by WinForms on this UI thread.
            reportUiContext = null;
        }

        // CAD callbacks only invalidate managed state. Do not redraw, call COM,
        // or update controls from a model change or destruction callback.
        private int InvalidateIntentOverlay()
        {
            if (!running) InvalidateActiveReport();
            return 0;
        }

        private int InvalidateSavedReport(string fileName) { return InvalidateActiveReport(); }

        private int InvalidateActiveReport()
        {
            cg25GlEnabled = false;
            if (reportInvalidated) return 0;
            reportInvalidated = true;
            // Post cleanup so COM subscriptions and WinForms are updated after
            // SOLIDWORKS returns from its document event.
            try { reportUiContext?.Post(_ => FlushReportInvalidation(), null); }
            catch (InvalidOperationException) { /* the UI thread is already closing */ }
            return 0;
        }

        private int ReleaseDestroyedReport(int type)
        {
            if (type == (int)swDestroyNotifyType_e.swDestroyNotifyDestroy)
            {
                reportDestroyed = true;
                reportEvents = null;
            }
            return InvalidateActiveReport();
        }

        private void FlushReportInvalidation()
        {
            if (running || !reportInvalidated) return;
            reportInvalidated = false;
            ClearHolePreview(reportDestroyed ? "ViewDestroy" : "DocChange");
            reportDestroyed = false;
            ResetCheckHoleView();
            UnbindReportEvents();
            lastReport = null; reportModel = null; reportState = null; previewFocus = null;
            nativeSketchReport = null;
            ResetReviewRegions();
            reportComponents.Clear(); markerRows.Clear();
            if (resultsForm != null && !resultsForm.IsDisposed)
            {
                resultsForm.SetReport(null);
                PublishResultText("Assembly đã đổi. Bấm Check Hole để cập nhật kết quả.");
            }
        }

        private string CaptureModelState(ModelDoc2 model)
        {
            Stopwatch watch = Stopwatch.StartNew();
            try { return ReadModelState(model); }
            finally { if (activeProfile != null) activeProfile.StateCaptureMs += watch.ElapsedMilliseconds; }
        }

        private string ReadModelState(ModelDoc2 model)
        {
            if (model == null) throw new InvalidOperationException("Assembly đã đóng.");
            AssemblyDoc assembly = model as AssemblyDoc;
            if (assembly == null) throw new InvalidOperationException("Cần mở đúng Assembly đã kiểm tra.");
            var state = new StringBuilder();
            state.Append(model.GetUpdateStamp()).Append('|').Append(SafeConfigurationName(model)).Append('|').Append(model.GetPathName());
            var components = ToObjectArray(assembly.GetComponents(false)).OfType<Component2>()
                .OrderBy(SafeComponentName, StringComparer.OrdinalIgnoreCase);
            var stamps = new Dictionary<ModelDoc2, int>();
            foreach (Component2 component in components)
            {
                state.Append('\n').Append(SafeComponentName(component)).Append('|')
                    .Append(component.IsSuppressed()).Append('|').Append(component.IsEnvelope()).Append('|')
                    .Append(SafeReferencedConfiguration(component));
                if (!IsUsableComponent(component)) continue;
                MathTransform transform = component.Transform2;
                if (transform == null) throw new InvalidOperationException("Không đọc được transform của component.");
                foreach (double value in ToDoubleArray(transform.ArrayData))
                    state.Append('|').Append(value.ToString("R", CultureInfo.InvariantCulture));
                ModelDoc2 part = component.GetModelDoc2() as ModelDoc2;
                if (part == null) { state.Append("|UNAVAILABLE"); continue; }
                int stamp;
                if (!stamps.TryGetValue(part, out stamp)) { stamp = part.GetUpdateStamp(); stamps.Add(part, stamp); }
                state.Append('|').Append(stamp);
            }
            return state.ToString();
        }

        private void ValidateReportState()
        {
            ValidateReportView();
            if (!string.Equals(reportState, CaptureModelState(reportModel), StringComparison.Ordinal))
                throw new InvalidOperationException("Model đã thay đổi. Hãy bấm Kiểm tra lại trước khi thao tác với kết quả.");
        }

        private void ValidateReportView()
        {
            if (reportInvalidated || lastReport == null || reportModel == null || reportState == null)
                throw new InvalidOperationException("Chưa có kết quả hoàn tất. Hãy chạy CHECK HOLE.");
            ModelDoc2 active = swApp.ActiveDoc as ModelDoc2;
            if (active == null || !active.Equals(reportModel))
                throw new InvalidOperationException("Hãy kích hoạt đúng Assembly đã kiểm tra.");
            if (!string.Equals(lastReport.AssemblyPath, reportModel.GetPathName(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(lastReport.Configuration, SafeConfigurationName(reportModel), StringComparison.Ordinal))
                throw new InvalidOperationException("Đường dẫn hoặc cấu hình Assembly đã thay đổi.");
            if (!running && swApp.CommandInProgress)
                throw new InvalidOperationException("Hãy hoàn tất lệnh SOLIDWORKS đang chạy trước khi thao tác với kết quả.");
            if (GetActiveSketch(reportModel) != null)
                throw new InvalidOperationException("Hãy thoát Sketch đang edit trước khi thao tác với kết quả.");
        }

        private CheckHoleReport BuildReport(string title, string configuration, List<HoleAxis> holes,
            List<HoleStackResult> results, List<PatternIssue> patterns, double engineSeconds, HashSet<HoleAxis> slotRowReviews)
        {
            markerRows.Clear();
            var report = new CheckHoleReport { AssemblyTitle = title, Configuration = configuration,
                LogicalHoles = holes.Count, StackCount = results.Count, NgStacks = results.Count(x => x.IsNg),
                PatternNg = patterns.Count(x => !x.IsMissingHole), EngineSeconds = engineSeconds };
            var grouped = new HashSet<HoleAxis>();
            foreach (HoleStackResult result in results)
            {
                bool deformed = result.Stack.Holes.Any(x => x.Source == HoleSource.RecoveredDeformed);
                foreach (HoleAxis hole in result.Stack.Holes)
                {
                    grouped.Add(hole);
                    if (ReferenceEquals(hole, result.Reference)) continue;
                    bool ng = result.Outliers.Contains(hole);
                    double offset = TransverseCenterDistance(result.Reference, hole);
                    double angle = AxisAngleDeg(result.Reference.Direction, hole.Direction);
                    string reason = ng ? (offset > PositionToleranceM ? "Lệch tâm vượt dung sai" : "Lệch góc vượt dung sai") : "Trong dung sai đã đánh giá";
                    bool recoveredSlotRow = result.Stack.OutsideSlotM.HasValue;
                    if (recoveredSlotRow)
                        reason = ng ? "Vượt biên slot " + FormatMm(result.Stack.OutsideSlotM.Value) + " mm · Ghép theo hàng"
                            : "Lỗ tròn nằm trong biên slot · Ghép theo hàng";
                    else if (deformed) reason += "; góc trong cụm có lỗ biến dạng chưa được kết luận";
                    var row = new CheckHoleReportRow { Id = report.Rows.Count, Status = ng ? "NG" : "OK",
                        Kind = recoveredSlotRow ? "Tròn–Slot" : hole.IsSlot ? "SLOT" : hole.Source == HoleSource.RecoveredDeformed ? "Biến dạng" : "Tròn",
                        ReferenceComponent = result.Reference.ComponentOccurrence, ActualComponent = hole.ComponentOccurrence,
                        OffsetMm = offset * 1000.0, AngleDeg = deformed ? (double?)null : angle, Reason = reason,
                        ReferenceCenter = ClonePoint(result.Reference.Center), ActualCenter = ClonePoint(hole.Center),
                        ViewAxis = ClonePoint(result.Reference.Direction), ViewRadiusM = Math.Max(hole.RadiusM, result.Reference.RadiusM), CanMark = ng };
                    report.Rows.Add(row);
                    if (ng) markerRows.Add(row.Id, new MarkerRow { Stack = result, Actual = hole });
                }
            }
            foreach (PatternIssue issue in patterns)
            {
                if (issue.IsMissingHole) continue;
                var row = new CheckHoleReportRow { Id = report.Rows.Count, Status = "NG", Kind = "Pattern",
                    ReferenceComponent = issue.FirstComponent, ActualComponent = issue.SecondComponent,
                    OffsetMm = issue.PositionErrorM * 1000.0,
                    Reason = issue.Kind + "; pitch=" + FormatMm(issue.PitchErrorM) + " mm; lệch hàng=" + FormatMm(issue.RowErrorM) + " mm",
                    ReferenceCenter = ClonePoint(issue.ExpectedCenter), ActualCenter = ClonePoint(issue.ActualCenter),
                    ViewAxis = issue.ExpectedHole == null ? null : ClonePoint(issue.ExpectedHole.Direction),
                    ViewRadiusM = issue.ExpectedHole == null ? 0 : issue.ExpectedHole.RadiusM, CanMark = true };
                report.Rows.Add(row); markerRows.Add(row.Id, new MarkerRow { Pattern = issue });
            }
            foreach (HoleAxis hole in holes.Where(x => !grouped.Contains(x)))
            {
                bool reviewSlotPair = slotRowReviews.Contains(hole);
                report.Rows.Add(new CheckHoleReportRow { Id = report.Rows.Count, Status = reviewSlotPair ? "Xem lại" : "Chưa ghép",
                    ReviewSlotPair = reviewSlotPair,
                    Kind = hole.IsSlot ? "SLOT" : hole.Source == HoleSource.RecoveredDeformed ? "Biến dạng" : "Tròn",
                    ActualComponent = hole.ComponentOccurrence, ActualCenter = ClonePoint(hole.Center), ViewAxis = ClonePoint(hole.Direction), ViewRadiusM = hole.RadiusM,
                    Reason = reviewSlotPair ? "Có nhiều slot đối ứng theo hàng. Cần xác minh cặp lắp."
                        : "Chưa tìm được đối ứng; cần xem xét chức năng của lỗ." });
            }
            report.GroupedHoles = grouped.Count;
            report.UnmatchedHoles = holes.Count - grouped.Count;
            return report;
        }

        private void FindReportRow(CheckHoleReportRow row)
        {
            if (!TryFindReportRow(row)) return;
            try
            {
                int index = reviewRegions.FindIndex(r => r.Rows.Contains(row));
                if (index >= 0) reviewRegionIndex = index;
                FocusReviewPoint(index >= 0 ? row : null);
                PublishReviewProgress();
            }
            catch (Exception ex) { PublishResultText("Chưa cập nhật dấu Cần xem: " + ex.Message); }
        }

        private bool TryFindReportRow(CheckHoleReportRow row)
        {
            if (running || row == null) return false;
            try
            {
                ValidateReportView();
                RestoreOccludedView();
                SaveCheckHoleView();
                reportModel.ClearSelection2(true);
                string target = row.ActualComponent ?? row.ReferenceComponent;
                if (!string.IsNullOrEmpty(target) && reportComponents.TryGetValue(target, out Component2 component))
                    component.Select4(false, null, false);
                double[] actual = row.ActualCenter;
                if (!IsPoint(actual)) throw new InvalidOperationException("Không có tọa độ hợp lệ cho dòng này.");
                double[] reference = IsPoint(row.ReferenceCenter) ? row.ReferenceCenter : actual;
                if (row.OrientFromReferenceSide) OrientViewAxis(row.ViewAxis, false);
                else OrientViewAlongHole(row.ViewAxis);
                double margin = Math.Max(0.012, row.ViewRadiusM * 4);
                ZoomToReportPoints(reference, actual, margin);
                reportModel.GraphicsRedraw2();
                previewFocus = row;
                RefreshProductionPreview("Selection", resolveSelectedVisibility: true);
                if (row.MarkNumber is int number && IsSelectedProductionMarkOccluded(number))
                {
                    var mark = productionMarks?.FirstOrDefault(m => m.Selected);
                    if (mark?.ExitNormal != null)
                    {
                        OrientViewAxis(mark.ExitNormal, false);
                        ZoomToReportPoints(mark.Exit, mark.Exit, margin);
                        reportModel.GraphicsRedraw2();
                        RefreshProductionPreview("SelectionOpposite", resolveSelectedVisibility: true);
                    }
                    if (IsSelectedProductionMarkOccluded(number))
                    {
                        ZoomToReportPoints(actual, actual, margin * 3);
                        ShowOccludedMark(number);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CH_MARK] locate result=FAIL " + ex.Message);
                PublishResultText("Không tìm được vị trí lỗ: " + ex.Message);
                return false;
            }
        }

        private void OrientViewAlongHole(double[] axis)
        {
            OrientViewAxis(axis, true);
        }

        private void ZoomToReportPoints(double[] reference, double[] actual, double margin)
        {
            ZoomToModelPoints(new[] { reference, actual }, margin);
        }

        private void ZoomToModelPoints(IEnumerable<double[]> points, double margin)
        {
            ModelView view = reportModel.ActiveView as ModelView;
            if (view == null || mathUtility == null) throw new InvalidOperationException("Không lấy được khung nhìn 3D.");
            // ViewZoomTo2 expects points rotated by Orientation3, not raw model coordinates.
            // Translation and Scale2 are deliberately excluded, as in the API's zoom-region example.
            MathTransform orientation = view.Orientation3;
            var projected = points.Select(point => TransformPoint(point, orientation)).ToArray();
            if (projected.Length == 0 || projected.Any(point => !IsPoint(point)))
                throw new InvalidOperationException("Không chuyển được vị trí lỗ sang khung nhìn.");
            reportModel.ViewZoomTo2(projected.Min(p => p[0]) - margin, projected.Min(p => p[1]) - margin,
                projected.Min(p => p[2]) - margin, projected.Max(p => p[0]) + margin,
                projected.Max(p => p[1]) + margin, projected.Max(p => p[2]) + margin);
        }

        private void OrientViewAxis(double[] axis, bool preserveCurrentSide)
        {
            if (!IsDirection(axis) || mathUtility == null) return;
            ModelView view = reportModel.ActiveView as ModelView;
            if (view == null) return;
            double[] normal = Normalize(axis);
            MathVector inView = mathUtility.CreateVector(normal) as MathVector;
            inView = inView == null ? null : inView.MultiplyTransform(view.Orientation3) as MathVector;
            double[] visible = ToDoubleArray(inView == null ? null : inView.ArrayData);
            if (preserveCurrentSide && visible.Length >= 3 && visible[2] < 0) normal = Scale(normal, -1);
            double[] right, up;
            BuildPerpendicularFrame(normal, out right, out up);
            MathTransform frame = mathUtility.ComposeTransform(
                mathUtility.CreateVector(right) as MathVector, mathUtility.CreateVector(up) as MathVector,
                mathUtility.CreateVector(normal) as MathVector, mathUtility.CreateVector(new double[3]) as MathVector, 1.0);
            if (frame == null) throw new InvalidOperationException("Không tạo được hướng nhìn theo trục lỗ.");
            MathTransform orientation = frame.Inverse() as MathTransform;
            if (orientation == null) throw new InvalidOperationException("Không xác định được hướng nhìn theo trục lỗ.");
            view.Orientation3 = orientation;
        }

        private void MarkReportRows(IList<int> ids)
        {
            if (running) return;
            bool oldCommand = false;
            bool hasOldCommand = false;
            Cursor oldCursor = Cursor.Current;
            try
            {
                ValidateReportState();
                running = true; cancelRequested = false;
                activeProfile = new RunProfile();
                oldCommand = swApp.CommandInProgress; hasOldCommand = true; swApp.CommandInProgress = true;
                Cursor.Current = Cursors.WaitCursor;
                resultsForm.SetBusy(true, "Đang tạo sketch đỏ và cam...");
                CreateReportMarkers(ids);
                ShowTransientMarkers = true;
                resultsForm.SetPreviewVisibleSilently(true);
                RefreshProductionPreview();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK HOLE ASSY] MARKER_ONLY ERROR: " + ex);
                if (lastReport != null && resultsForm != null) resultsForm.SetReport(lastReport);
                PublishResultText("Không vẽ được dấu sketch: " + ex.Message);
            }
            finally
            {
                if (hasOldCommand) { try { swApp.CommandInProgress = oldCommand; } catch { } }
                Cursor.Current = oldCursor; activeProfile = null; running = false;
                FinishResultsUi();
                FlushReportInvalidation();
            }
        }

        private void RemoveSavedCheckHoleSketches()
        {
            if (running) return;
            try
            {
                ValidateReportState();
                ValidateNativeSketchEditTarget();
                running = true;
                ClearHolePreview();
                DeleteOldMarkers(reportModel);
                reportState = CaptureModelState(reportModel);
                nativeSketchReport = null;
                reviewDrawnPointId = null;
                lastReport.MarkerStatus = "Đã dọn sketch của Check Hole. Kiểm tra lại để vẽ dấu mới.";
                RefreshProductionPreview();
                resultsForm?.SetPreviewStatus(lastReport.MarkerStatus);
            }
            catch (Exception ex) { PublishResultText("Chưa dọn được dấu sketch: " + ex.Message); }
            finally { running = false; FinishResultsUi(); FlushReportInvalidation(); }
        }

        private void CreateReportMarkers(IList<int> ids)
        {
            ValidateReportState();
            ValidateNativeSketchEditTarget();
            var selection = ids == null ? null : new HashSet<int>(ids);
            var selected = selection == null ? null : new HashSet<int>(lastReport.Rows
                .Where(row => selection.Contains(row.Id) && row.MarkNumber.HasValue).Select(row => row.MarkNumber.Value));
            var planned = BuildProductionMarks(out _, out _, nativeSketch: true);
            var redLocations = new HashSet<string>(planned.Where(mark => mark.Verdict == CheckHoleUiVerdict.Ng)
                .SelectMany(mark => new[] { mark.EntryLocation, mark.ConnectionStartLocation })
                .Where(location => location != null), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenConnections = new HashSet<string>(StringComparer.Ordinal);
            var legacyByNumber = lastReport.Rows.Where(row => row.MarkNumber.HasValue && markerRows.ContainsKey(row.Id))
                .ToDictionary(row => row.MarkNumber.Value, row => markerRows[row.Id]);
            var eligible = planned.Where(mark => mark.Verdict == CheckHoleUiVerdict.Ng
                && (selected == null || selected.Contains(mark.Number))).ToArray();
            // The previous sketch gave a Stack finding priority when Pattern also flagged the same hole.
            var stackHoles = new HashSet<HoleAxis>(eligible.Where(mark => mark.ConnectionStart != null
                && legacyByNumber.TryGetValue(mark.Number, out MarkerRow row) && row.Actual != null)
                .Select(mark => legacyByNumber[mark.Number].Actual));
            var redMarks = eligible.Where(mark =>
            {
                if (legacyByNumber.TryGetValue(mark.Number, out MarkerRow row)
                    && row.Pattern != null && stackHoles.Contains(row.Pattern.ActualHole)) return false;
                if (mark.ConnectionStart == null) return seen.Add(mark.EntryLocation);
                string first = QuantizePoint(mark.ConnectionStart, 0.0001);
                string second = QuantizePoint(mark.Entry, 0.0001);
                return seenConnections.Add(string.CompareOrdinal(first, second) <= 0
                    ? first + "|" + second : second + "|" + first);
            }).ToArray();
            seen.Clear();
            var orangeMarks = planned.Where(mark => mark.Verdict == CheckHoleUiVerdict.Review
                && (selected == null || selected.Contains(mark.Number))
                && !redLocations.Contains(mark.EntryLocation) && seen.Add(mark.EntryLocation)).ToArray();
            if (selection != null && redMarks.Length == 0 && orangeMarks.Length == 0)
                throw new InvalidOperationException("Hãy chọn dòng NG hoặc Cần xem có vị trí xác định.");
            ClearHolePreview();
            Stopwatch watch = Stopwatch.StartNew();
            HashSet<string> before = GetTopLevelFeatureNames(reportModel);
            Feature red = null, review = null;
            bool prepared = false;
            try
            {
                if (redMarks.Length > 0)
                    red = CreateHoleMarkerSketch(reportModel, redMarks, System.Drawing.Color.Red, MarkerFeaturePrefix);
                if (selection != null && orangeMarks.Length > 0)
                    review = CreateHoleMarkerSketch(reportModel, orangeMarks, System.Drawing.Color.DarkOrange, ReviewMarkerFeaturePrefix);
                var keep = new[] { red, review }.Where(feature => feature != null).Select(SafeFeatureName).ToArray();
                if (keep.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException("Không xác nhận được sketch mới.");
                prepared = true;
                DeleteOldMarkers(reportModel, keep);
                if (red != null) red.Name = MarkerFeaturePrefix + "-" + redMarks.Length.ToString("000", CultureInfo.InvariantCulture);
                if (review != null) review.Name = ReviewMarkerFeaturePrefix + "-001";
                nativeRedSketchName = red == null ? null : SafeFeatureName(red);
                nativeOverviewSketchName = review == null ? null : SafeFeatureName(review);
                nativeDetailSketchName = null;
                reviewDrawnPointId = null;
                nativeSketchReport = lastReport;
                if (keep.Length > 0) reportModel.GraphicsRedraw2();
                lastReport.MarkerStatus = "Sketch 3D: " + redMarks.Length + " dấu NG đỏ, "
                    + reviewZones.Length + " vùng Cần xem.";
                reportState = CaptureModelState(reportModel);
                resultsForm.SetReport(lastReport);
                PublishResultText(lastReport.Summary);
                Debug.WriteLine("[CH_SKETCH] ng=" + redMarks.Length + " review=" + reviewRegions.Sum(r => r.Rows.Count)
                    + " zones=" + reviewZones.Length + " pages=" + reviewRegions.Count
                    + " features=" + keep.Length + " totalMs=" + watch.ElapsedMilliseconds);
            }
            catch
            {
                // Keep the last successful set if either new sketch failed to build.
                if (!prepared)
                {
                    try { DeleteNewMarkerSketches(reportModel, before); }
                    catch (Exception cleanup) { Debug.WriteLine("[CH_SKETCH] marker rollback: " + cleanup.Message); }
                }
                reportState = null;
                throw;
            }
        }

        private bool HasNativeSketchReport => lastReport != null && ReferenceEquals(nativeSketchReport, lastReport);

        private const string StudMarkerFeaturePrefix = "CHECK-STUD-NG";

        internal int ReplaceStudSketch(ModelDoc2 model, IEnumerable<CheckStudInterference.Issue> issues)
        {
            if (model.IsOpenedReadOnly() || model.IsOpenedViewOnly())
                throw new InvalidOperationException("Assembly đang mở chỉ đọc hoặc chỉ xem.");
            if (!model.IsEditingSelf() || model.SketchManager.ActiveSketch != null)
                throw new InvalidOperationException("Thoát chế độ sửa Sketch hoặc Part rồi kiểm tra lại.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var marks = issues.Where(issue => issue.StudTip != null && issue.SlotCenter != null)
                .Where(issue => seen.Add(QuantizePoint(issue.StudTip, 0.00002) + "|" + QuantizePoint(issue.SlotCenter, 0.00002)))
                .Select(issue => new CheckHoleDirectMark { ConnectionStart = issue.StudTip, Entry = issue.SlotCenter }).ToArray();
            if (marks.Length == 0)
            {
                ClearStudSketch(model);
                return 0;
            }

            var before = GetTopLevelFeatureNames(model);
            try
            {
                var sketch = CreateHoleMarkerSketch(model, marks, System.Drawing.Color.Red, StudMarkerFeaturePrefix, before);
                var keepName = SafeFeatureName(sketch);
                DeleteMarkerFeatures(model, feature => IsStudSketch(feature) && !string.Equals(SafeFeatureName(feature), keepName, StringComparison.OrdinalIgnoreCase));
                sketch.Name = StudMarkerFeaturePrefix + "-" + marks.Length.ToString("000", CultureInfo.InvariantCulture);
            }
            catch
            {
                try { DeleteNewMarkerSketches(model, before); }
                catch (Exception ex) { Debug.WriteLine("[CHECK STUD] Sketch cleanup failed: " + ex.Message); }
                throw;
            }
            model.GraphicsRedraw2();
            return marks.Length;
        }

        internal void ClearStudSketch(ModelDoc2 model)
        {
            if (model.IsOpenedReadOnly() || model.IsOpenedViewOnly()) return;
            DeleteMarkerFeatures(model, IsStudSketch);
        }

        private static bool IsStudSketch(Feature feature) =>
            string.Equals(SafeFeatureType(feature), "3DProfileFeature", StringComparison.OrdinalIgnoreCase)
            && HasMarkerName(SafeFeatureName(feature), StudMarkerFeaturePrefix);

        private void ValidateNativeSketchEditTarget()
        {
            if (reportModel.IsOpenedReadOnly()) throw new InvalidOperationException("Assembly đang mở chỉ đọc.");
            if (!reportModel.IsEditingSelf()) throw new InvalidOperationException("Hãy thoát Edit Part hoặc Edit Subassembly để vẽ sketch trên Assembly chính.");
        }

        private void SetNativeSketchVisibility(bool visible)
        {
            ValidateReportView();
            var model = reportModel;
            bool wasRunning = running;
            running = true;
            try
            {
                model.ClearSelection2(true);
                bool selected = false;
                if (HasNativeSketchReport)
                {
                    Feature overview = GetActiveMarkerSketch(nativeOverviewSketchName);
                    if (visible && reviewDrawnPointId.HasValue && overview != null)
                    {
                        SelectMarker(overview, false);
                        model.BlankSketch();
                        model.ClearSelection2(true);
                        overview = null;
                    }
                    foreach (Feature feature in new[] { GetActiveMarkerSketch(nativeRedSketchName), overview, GetActiveMarkerSketch(nativeDetailSketchName) })
                    {
                        if (feature == null) continue;
                        SelectMarker(feature, selected);
                        selected = true;
                    }
                }
                else
                {
                    for (Feature feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                    {
                        if (!IsCheckHoleSketch(feature)) continue;
                        SelectMarker(feature, selected);
                        selected = true;
                    }
                }
                if (!selected)
                {
                    reportState = CaptureModelState(model);
                    return;
                }
                if (visible)
                {
                    model.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes, false);
                    model.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplaySketches, true);
                    model.UnblankSketch();
                }
                else model.BlankSketch();
                model.GraphicsRedraw2();
                reportState = CaptureModelState(model);
            }
            finally
            {
                try { model.ClearSelection2(true); } catch { }
                running = wasRunning;
            }
        }

        private static void SelectMarker(Feature feature, bool append)
        {
            if (!feature.Select2(append, 0)) throw new InvalidOperationException("Không chọn được sketch Check Hole.");
        }

        private static void EnsureNgMarkerVisible(ModelDoc2 model, Feature feature)
        {
            if (model == null || feature == null) throw new InvalidOperationException("Không tìm được sketch NG để hiển thị.");
            model.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes, false);
            model.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplaySketches, true);
            model.ClearSelection2(true);
            try
            {
                if (!feature.Select2(false, 0)) throw new InvalidOperationException("Không chọn được sketch NG để hiển thị.");
                model.UnblankSketch();
            }
            finally { model.ClearSelection2(true); }
            if (!model.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplaySketches)
                || model.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes))
                throw new InvalidOperationException("Sketch NG đang bị ẩn bởi chế độ hiển thị của model.");
        }
    }
}
