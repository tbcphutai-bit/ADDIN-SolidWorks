using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    public sealed class SamePartCheckResult
    {
        public int CheckedCount { get; set; }
        public int ProcessedCount { get; set; }
        public int SkippedCount { get; set; }
        public bool Canceled { get; set; }
        public string AssemblyPath { get; set; } = "";
        public string DebugLogPath { get; set; }
        public List<SamePartGroupResult> Groups { get; } = new List<SamePartGroupResult>();
        public List<SamePartItemResult> Errors { get; } = new List<SamePartItemResult>();
        public List<SamePartItemResult> ExcludedItems { get; } = new List<SamePartItemResult>();
        // Items successfully read but not assigned to a similarity group.
        public List<SamePartItemResult> UnmatchedItems { get; } = new List<SamePartItemResult>();
        public HashSet<int> HighlightRowIndexes { get; } = new HashSet<int>();
        public string ReportPath { get; set; }
        public string OutputDirectory { get; set; }
        public string Message { get; set; }
        internal SamePartReportV2Snapshot Snapshot { get; set; }

        internal SamePartReportV2Snapshot EnsureSnapshot()
        {
            if (Snapshot == null)
            {
                Snapshot = SamePartReportV2Snapshot.From(this);
            }
            return Snapshot;
        }
    }

    public sealed class SamePartGroupResult
    {
        public string RowId { get; set; }
        public int GroupNumber { get; set; }
        public string Status { get; set; }
        public string Note { get; set; }
        public double GeometryToleranceMm { get; set; }
        public List<SamePartItemResult> Items { get; } = new List<SamePartItemResult>();

        // Chuan hoa kiem chung hinh hoc (Phan 2)
        public string VerificationStatus { get; set; } = "INCONCLUSIVE";
        public string VerificationReason { get; set; } = "";
        public double? AppliedToleranceMm { get; set; }
        public double? ActualDeviationMm { get; set; }
        public string FlatCheckStatus { get; set; } = "N/A";
        public string FoldedCheckStatus { get; set; } = "N/A";

        // Thong bao de hieu 3 noi dung (Phan 3)
        public string MeaningExplanation { get; set; } = "";
        public string ComparisonExplanation { get; set; } = "";
        public string NextStepGuidance { get; set; } = "";
        public string TechnicalDetails { get; set; } = "";
    }

    public sealed class SamePartItemResult
    {
        public string RowId { get; set; }
        public string StatusCode { get; set; }
        public int BomRowIndex { get; set; }
        public string BuhinNo { get; set; }
        public string BomFileName { get; set; }
        public string ComponentName { get; set; }
        public string PartPath { get; set; }
        public List<string> AssemblyPaths { get; } = new List<string>();
        public string Configuration { get; set; }
        public string FlatConfiguration { get; set; }
        public string Material { get; set; }
        public string MaterialKey { get; set; }
        public string Thickness { get; set; }
        public string ThicknessKey { get; set; }
        public string FoldedSignature { get; set; }
        public string FlatSignature { get; set; }
        public string FoldedCandidateSignature { get; set; }
        public string FlatCandidateSignature { get; set; }
        public string FoldedBroadSignature { get; set; }
        public string FlatBroadSignature { get; set; }
        public string FoldedBroadSummary { get; set; }
        public string FlatBroadSummary { get; set; }
        public BroadGeometryMetrics FoldedBroadMetrics { get; set; }
        public BroadGeometryMetrics FlatBroadMetrics { get; set; }
        public FlatProfileMetrics FlatProfileMetrics { get; set; }
        public string FlatProfileSummary { get; set; }
        public string FoldedOrientationSignature { get; set; }
        public string FlatOrientationSignature { get; set; }
        public string FoldedChiralitySignature { get; set; }
        public string FlatChiralitySignature { get; set; }
        public string FeatureMirrorSignature { get; set; }
        public string FeatureOperationSignature { get; set; }
        public string FeatureTrace { get; set; }
        internal SamePartGeometrySnapshot FoldedGeometry { get; set; }
        internal SamePartGeometrySnapshot FlatGeometry { get; set; }
        public string Error { get; set; }
        public string UnverifiedReasonFriendly { get; set; } = "";
        public string TechnicalDetails { get; set; } = "";
    }

    public sealed class BroadGeometryMetrics
    {
        public int BodyCount { get; set; }
        public double AreaMm2 { get; set; }
        public double EdgeLengthMm { get; set; }
        public double VolumeMm3 { get; set; }
        public double CenterOfMassX { get; set; }
        public double CenterOfMassY { get; set; }
        public double CenterOfMassZ { get; set; }
        public List<double> PrincipalMoments { get; } = new List<double>();
    }

    public sealed class FlatProfileMetrics
    {
        public int InnerLoopCount { get; set; }
        public List<InternalLoopMetrics> InnerLoops { get; } = new List<InternalLoopMetrics>();
        public List<double> CenterDistancesMm { get; } = new List<double>();
    }

    public sealed class SamePartToleranceOptions
    {
        public double AreaAbsoluteMm2 { get; set; } = 5.0;
        public double AreaRelativePercent { get; set; } = 0.01;
        public double EdgeLengthMm { get; set; } = 0.20;
        public double VolumeAbsoluteMm3 { get; set; } = 5.0;
        public double VolumeRelativePercent { get; set; } = 0.01;
        public double PrincipalMomentRelativePercent { get; set; } = 0.05;
        public double HoleLinearMm { get; set; } = 0.20;
        public double HoleRadiusMm { get; set; } = 0.05;

        public SamePartToleranceOptions Clone()
        {
            return (SamePartToleranceOptions)MemberwiseClone();
        }
    }

    public sealed class InternalLoopMetrics
    {
        public string TopologyKey { get; set; }
        public double PerimeterMm { get; set; }
        public List<double> EdgeLengthsMm { get; } = new List<double>();
        public List<double> RadiiMm { get; } = new List<double>();
        public List<double> OuterDistancesMm { get; } = new List<double>();
        internal double[] CenterM { get; set; }
    }

    internal sealed class SamePartCheckTarget
    {
        public int BomRowIndex { get; set; }
        public string BuhinNo { get; set; }
        public string BomFileName { get; set; }
        public string ComponentName { get; set; }
        public string PartPath { get; set; }
        public string AssemblyPath { get; set; }
        public string Configuration { get; set; }
        public bool HasComponentReference { get; set; }
        public string Material { get; set; }
        public string Thickness { get; set; }
    }

    internal sealed class SamePartBomScope
    {
        private readonly string bomDocumentPath;
        internal string AssemblyPath { get; }
        internal string AssemblyDirectory { get; }

        private SamePartBomScope(string documentPath, string assemblyPath)
        {
            bomDocumentPath = documentPath;
            AssemblyPath = assemblyPath;
            AssemblyDirectory = Path.GetDirectoryName(assemblyPath);
        }

        internal static SamePartBomScope FromTable(ModelDoc2 document, ITableAnnotation table)
        {
            try
            {
                string documentPath = NormalizeFilePath(document?.GetPathName());
                var bom = table as IBomTableAnnotation;
                var feature = bom?.BomFeature as BomFeature;
                string assemblyPath = NormalizeFilePath(feature?.GetReferencedModelName());
                if (documentPath.Length == 0 ||
                    !string.Equals(Path.GetExtension(assemblyPath), ".SLDASM", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (document is AssemblyDoc &&
                    !string.Equals(documentPath, assemblyPath, StringComparison.OrdinalIgnoreCase))
                    return null;

                return new SamePartBomScope(documentPath, assemblyPath);
            }
            catch (COMException)
            {
                return null;
            }
        }

        internal bool MatchesDocument(ModelDoc2 document)
        {
            try
            {
                string path = NormalizeFilePath(document?.GetPathName());
                return string.Equals(path, bomDocumentPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, AssemblyPath, StringComparison.OrdinalIgnoreCase);
            }
            catch (COMException)
            {
                return false;
            }
        }

        internal string GetExclusionReason(SamePartCheckTarget target, string normalizedPartPath)
        {
            if (!target.HasComponentReference)
                return "BOM thiếu liên kết component đã xác minh.";
            if (normalizedPartPath.Length == 0)
                return "Component thiếu đường dẫn tuyệt đối.";
            if (!string.Equals(Path.GetExtension(normalizedPartPath), ".SLDPRT", StringComparison.OrdinalIgnoreCase))
                return "Phạm vi so sánh chỉ gồm tệp chi tiết SLDPRT.";
            if (!string.Equals(Path.GetDirectoryName(normalizedPartPath), AssemblyDirectory, StringComparison.OrdinalIgnoreCase))
                return "Tệp chi tiết nằm ngoài thư mục của assembly nguồn.";
            if (string.IsNullOrWhiteSpace(target.Configuration))
                return "BOM thiếu cấu hình tham chiếu của component.";
            return "";
        }

        internal static string NormalizeFilePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try
            {
                path = path.Trim();
                string root = Path.GetPathRoot(path);
                // A drive-relative path or a path rooted on the current drive is not fully qualified.
                return root != null && root.Length > 2 ? Path.GetFullPath(path) : "";
            }
            catch (ArgumentException) { return ""; }
            catch (NotSupportedException) { return ""; }
            catch (PathTooLongException) { return ""; }
        }
    }

    public sealed class CheckSamePartRunner
    {
        private readonly ISldWorks swApp;
        private readonly DataGridView gridBom;
        private readonly SamePartToleranceOptions toleranceOptions;
        private readonly List<string> debugLines = new List<string>();
        private string topLevelAssemblyPath = "";
        internal SamePartBomScope BomScope { get; set; }

        public CheckSamePartRunner(
            ISldWorks app,
            DataGridView grid,
            SamePartToleranceOptions options = null)
        {
            swApp = app;
            gridBom = grid;
            toleranceOptions = options == null ? new SamePartToleranceOptions() : options.Clone();
        }

        public SamePartCheckResult Run(
            Action<int> progressStarted,
            Action<int, int> progressChanged,
            Func<bool> isCancellationRequested)
        {
            SamePartCheckResult result = new SamePartCheckResult();
            debugLines.Clear();
            if (swApp == null || gridBom == null)
                return result;

            ModelDoc2 originalDocument = swApp.ActiveDoc as ModelDoc2;
            SamePartBomScope scope = BomScope;
            if (scope == null || !scope.MatchesDocument(originalDocument))
            {
                result.Message = "CHECK SAME PART cần BOM chi tiết của assembly đang kiểm tra. "
                    + "Mở bản vẽ có BOM của assembly rồi bấm Cập nhật BOM.";
                return result;
            }

            result.AssemblyPath = scope.AssemblyPath;
            topLevelAssemblyPath = scope.AssemblyPath;
            bool oldCommandInProgress = false;
            Dictionary<string, SamePartItemResult> processedTargets =
                new Dictionary<string, SamePartItemResult>(StringComparer.OrdinalIgnoreCase);
            var excludedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<SamePartItemResult> items = new List<SamePartItemResult>();

            try
            {
                oldCommandInProgress = swApp.CommandInProgress;
                swApp.CommandInProgress = true;
                result.CheckedCount = CountCheckedRows();
                progressStarted?.Invoke(result.CheckedCount);
                Log("===== RUN START ===== rows=" + result.CheckedCount + ", assembly=" + scope.AssemblyPath);

                foreach (DataGridViewRow row in gridBom.Rows)
                {
                    if (IsCancellationRequested(isCancellationRequested))
                    {
                        result.Canceled = true;
                        break;
                    }
                    if (row.IsNewRow || !Convert.ToBoolean(row.Cells[0].Value ?? false))
                        continue;

                    List<SamePartCheckTarget> targets = GetTargets(row);
                    if (targets.Count == 0)
                    {
                        SamePartItemResult missing = CreateErrorFromRow(row, "Khong tim thay duong dan part trong BOM.");
                        result.Errors.Add(missing);
                        result.HighlightRowIndexes.Add(row.Index);
                        result.SkippedCount++;
                    }

                    foreach (SamePartCheckTarget target in targets)
                    {
                        if (IsCancellationRequested(isCancellationRequested))
                        {
                            result.Canceled = true;
                            break;
                        }

                        string partPath = SamePartBomScope.NormalizeFilePath(target.PartPath);
                        string exclusion = scope.GetExclusionReason(target, partPath);
                        if (exclusion.Length != 0)
                        {
                            string excludedKey = row.Index + "|" + (partPath.Length == 0 ? target.PartPath : partPath)
                                + "|" + target.Configuration + "|" + exclusion;
                            if (excludedKeys.Add(excludedKey))
                            {
                                var skipped = CreateItemResult(target);
                                skipped.Error = exclusion;
                                result.ExcludedItems.Add(skipped);
                                result.SkippedCount++;
                                Log($"SKIP OUT_OF_SCOPE | BOM={target.BuhinNo} | {target.PartPath} | {exclusion}");
                            }
                            continue;
                        }

                        target.PartPath = partPath;
                        string key = partPath + "|" + target.Configuration.Trim();
                        SamePartItemResult existingItem;
                        if (processedTargets.TryGetValue(key, out existingItem))
                        {
                            AddAssemblyPath(existingItem, target.AssemblyPath);
                            continue;
                        }

                        SamePartItemResult item = CheckTarget(target, isCancellationRequested);
                        processedTargets[key] = item;
                        if (!string.IsNullOrWhiteSpace(item.Error))
                        {
                            result.Errors.Add(item);
                            result.HighlightRowIndexes.Add(item.BomRowIndex);
                            result.SkippedCount++;
                        }
                        else
                        {
                            items.Add(item);
                        }
                    }

                    result.ProcessedCount++;
                    progressChanged?.Invoke(result.ProcessedCount, result.CheckedCount);
                    Application.DoEvents();
                }

                if (!result.Canceled)
                    BuildGroups(items, result, isCancellationRequested);
            }
            catch (OperationCanceledException)
            {
                result.Canceled = true;
            }
            finally
            {
                foreach (SamePartItemResult item in processedTargets.Values)
                    ReleaseNativeBodies(item);
                try { swApp.CommandInProgress = oldCommandInProgress; } catch { }
                RestoreDocument(originalDocument);
                Log("===== RUN END ===== processed=" + result.ProcessedCount
                    + ", groups=" + result.Groups.Count + ", errors=" + result.Errors.Count
                    + ", canceled=" + result.Canceled + ", excluded=" + result.ExcludedItems.Count);
                result.DebugLogPath = SaveDebugLog();
            }

            return result;
        }

        private static SamePartItemResult CreateItemResult(SamePartCheckTarget target)
        {
            SamePartItemResult item = new SamePartItemResult
            {
                BomRowIndex = target.BomRowIndex,
                BuhinNo = target.BuhinNo ?? "",
                BomFileName = target.BomFileName ?? "",
                ComponentName = target.ComponentName ?? "",
                PartPath = target.PartPath ?? "",
                Configuration = target.Configuration ?? "",
                Material = target.Material ?? "",
                MaterialKey = NormalizeMaterial(target.Material),
                Thickness = target.Thickness ?? "",
                ThicknessKey = NormalizeThickness(target.Thickness)
            };
            AddAssemblyPath(item, target.AssemblyPath);
            return item;
        }

        private SamePartItemResult CheckTarget(
            SamePartCheckTarget target,
            Func<bool> isCancellationRequested)
        {
            SamePartItemResult item = CreateItemResult(target);
            string partPath = (target.PartPath ?? "").Trim();
            if (partPath.Length == 0 || !File.Exists(partPath) ||
                !string.Equals(Path.GetExtension(partPath), ".SLDPRT", StringComparison.OrdinalIgnoreCase))
            {
                item.Error = "Khong tim thay file SLDPRT hop le.";
                return item;
            }

            string temporaryPartPath = "";
            ModelDoc2 part = null;
            bool visibilityChanged = false;
            int errors = 0;
            int warnings = 0;

            try
            {
                ThrowIfCanceled(isCancellationRequested);
                temporaryPartPath = CreateTemporaryPartCopy(partPath);
                if (temporaryPartPath.Length == 0)
                {
                    item.Error = "Khong tao duoc ban sao tam de kiem tra an toan.";
                    return item;
                }

                try
                {
                    swApp.DocumentVisible(false, (int)swDocumentTypes_e.swDocPART);
                    visibilityChanged = true;
                }
                catch { }

                part = swApp.OpenDoc6(
                    temporaryPartPath,
                    (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    "",
                    ref errors,
                    ref warnings) as ModelDoc2;

                if (part == null)
                {
                    item.Error = "Khong mo duoc ban sao tam. Error=" + errors + ", Warning=" + warnings;
                    return item;
                }

                string sourceConfiguration = FindSourceConfiguration(part, target.Configuration);
                if (sourceConfiguration.Length == 0 || !TryShowConfiguration(part, sourceConfiguration))
                {
                    item.Error = "Khong tim thay configuration gap de so sanh.";
                    return item;
                }

                item.Configuration = sourceConfiguration;
                if (!part.ForceRebuild3(false))
                {
                    item.Error = "Không dựng lại được mô hình 3D sau chấn.";
                    return item;
                }
                ThrowIfCanceled(isCancellationRequested);
                item.FoldedBroadSignature = GeometrySignatureBuilder.CreateBroad(
                    part,
                    isCancellationRequested,
                    out string foldedBroadSummary,
                    out BroadGeometryMetrics foldedBroadMetrics);
                item.FoldedBroadSummary = foldedBroadSummary;
                item.FoldedBroadMetrics = foldedBroadMetrics;
                item.FoldedGeometry = SamePartGeometryVerifier.Capture(part);

                string flatConfiguration = FindFlatConfiguration(part, sourceConfiguration);
                if (flatConfiguration.Length == 0 || !TryShowConfiguration(part, flatConfiguration))
                {
                    item.Error = "Khong tim thay configuration SM-FLAT-PATTERN.";
                    return item;
                }

                item.FlatConfiguration = flatConfiguration;
                if (!part.ForceRebuild3(false))
                {
                    item.Error = "Không dựng lại được cấu hình phôi trải.";
                    return item;
                }
                ThrowIfCanceled(isCancellationRequested);
                item.FlatBroadSignature = GeometrySignatureBuilder.CreateBroad(
                    part,
                    isCancellationRequested,
                    out string flatBroadSummary,
                    out BroadGeometryMetrics flatBroadMetrics);
                item.FlatBroadSummary = flatBroadSummary;
                item.FlatBroadMetrics = flatBroadMetrics;
                item.FlatGeometry = SamePartGeometryVerifier.Capture(part);
                item.FlatProfileMetrics = GeometrySignatureBuilder.CreateFlatProfileMetrics(
                    part,
                    isCancellationRequested,
                    out _,
                    out _,
                    out string flatProfileSummary);
                item.FlatProfileSummary = flatProfileSummary;

                if (item.FoldedGeometry.InvalidReason.Length > 0 || item.FlatGeometry.InvalidReason.Length > 0)
                {
                    item.TechnicalDetails = "KHONG DU DU LIEU HINH HOC: Folded="
                        + item.FoldedGeometry.InvalidReason + "; Flat=" + item.FlatGeometry.InvalidReason;
                    item.UnverifiedReasonFriendly = SamePartReportV2Snapshot.GetFriendlyUnverifiedReason(item.TechnicalDetails);
                    if (!item.FoldedGeometry.CanCompare || !item.FlatGeometry.CanCompare)
                        item.Error = item.TechnicalDetails;
                }
                LogItem(item);
                return item;
            }
            catch (OperationCanceledException)
            {
                ReleaseNativeBodies(item);
                throw;
            }
            catch (Exception ex)
            {
                item.Error = ex.GetType().Name + ": " + ex.Message;
                Log("Target ERROR: " + ex);
                return item;
            }
            finally
            {
                if (part != null)
                {
                    try { swApp.CloseDoc(part.GetTitle()); } catch { }
                }
                if (visibilityChanged)
                {
                    try { swApp.DocumentVisible(true, (int)swDocumentTypes_e.swDocPART); } catch { }
                }
                DeleteTemporaryPartCopy(temporaryPartPath);
            }
        }

        private static void ReleaseNativeBodies(SamePartItemResult item)
        {
            item.FoldedGeometry?.ReleaseNativeBody();
            item.FlatGeometry?.ReleaseNativeBody();
        }

        private void BuildGroups(List<SamePartItemResult> items, SamePartCheckResult result,
            Func<bool> isCancellationRequested)
        {
            var ordered = items.OrderBy(item => SortBuhinNo(item.BuhinNo))
                .ThenBy(item => item.BuhinNo, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.PartPath, StringComparer.OrdinalIgnoreCase).ToList();
            var matches = new List<SamePartGroupResult>();
            MathUtility math = swApp.GetMathUtility() as MathUtility;
            for (int first = 0; first < ordered.Count - 1; first++)
            {
                Application.DoEvents();
                for (int second = first + 1; second < ordered.Count; second++)
                {
                    ThrowIfCanceled(isCancellationRequested);
                    SamePartGroupResult match = ComparePair(ordered[first], ordered[second], math);
                    if (match != null) matches.Add(match);
                }
            }

            var groups = GroupMatchingPairs(ordered, matches, isCancellationRequested);
            var matchedItems = new HashSet<SamePartItemResult>();
            foreach (SamePartGroupResult match in groups)
            {
                match.GroupNumber = result.Groups.Count + 1;
                result.Groups.Add(match);
                Log("GROUP " + match.GroupNumber + " | " + match.Status
                    + " | Buhin=" + string.Join(",", match.Items.Select(item => item.BuhinNo))
                    + " | " + match.VerificationReason);
                foreach (SamePartItemResult item in match.Items)
                {
                    matchedItems.Add(item);
                    result.HighlightRowIndexes.Add(item.BomRowIndex);
                }
            }

            foreach (SamePartItemResult item in ordered.Where(item => !matchedItems.Contains(item)))
            {
                if (!string.IsNullOrEmpty(item.UnverifiedReasonFriendly))
                {
                    item.Error = item.TechnicalDetails;
                    result.Errors.Add(item);
                    result.HighlightRowIndexes.Add(item.BomRowIndex);
                    result.SkippedCount++;
                }
                else
                {
                    result.UnmatchedItems.Add(item);
                }
            }
        }

        private static List<SamePartGroupResult> GroupMatchingPairs(
            IList<SamePartItemResult> ordered,
            IList<SamePartGroupResult> matches,
            Func<bool> isCancellationRequested)
        {
            var positions = ordered.Select((item, index) => new { item, index })
                .ToDictionary(entry => entry.item, entry => entry.index);
            var verified = ordered.ToDictionary(item => item,
                _ => new Dictionary<SamePartItemResult, SamePartGroupResult>());
            foreach (SamePartGroupResult match in matches.Where(CanGroup))
            {
                SamePartItemResult first = match.Items[0];
                SamePartItemResult second = match.Items[1];
                verified[first].Add(second, match);
                verified[second].Add(first, match);
            }

            var groups = new List<SamePartGroupResult>();
            var covered = new HashSet<SamePartGroupResult>();
            foreach (SamePartGroupResult match in matches)
            {
                ThrowIfCanceled(isCancellationRequested);
                if (covered.Contains(match)) continue;
                if (!CanGroup(match))
                {
                    groups.Add(match);
                    continue;
                }

                bool withinTolerance = match.Status == "SAME TOLERANCE";
                var members = new List<SamePartItemResult>(match.Items);
                var neighbors = verified[match.Items[0]].Keys.OrderBy(item => positions[item]);
                foreach (SamePartItemResult candidate in neighbors)
                {
                    if (members.Contains(candidate)) continue;
                    // Each additional member must match every member already in the group.
                    // An exact match can also serve as evidence for a tolerance group.
                    if (members.All(member => verified[member].TryGetValue(candidate, out var pair) &&
                        (withinTolerance || pair.Status == match.Status)))
                        members.Add(candidate);
                }

                if (members.Count == 2)
                {
                    groups.Add(match);
                    continue;
                }

                int comparisonCount = 0;
                double? maxDeviation = match.ActualDeviationMm;
                for (int first = 0; first < members.Count - 1; first++)
                {
                    for (int second = first + 1; second < members.Count; second++)
                    {
                        SamePartGroupResult pair = verified[members[first]][members[second]];
                        comparisonCount++;
                        if (pair.ActualDeviationMm.HasValue &&
                            (!maxDeviation.HasValue || pair.ActualDeviationMm.Value > maxDeviation.Value))
                            maxDeviation = pair.ActualDeviationMm;
                        if (pair.Status == match.Status) covered.Add(pair);
                    }
                }

                string evidence = $"Đã đối chiếu {comparisonCount} cặp giữa {members.Count} chi tiết.";
                var group = new SamePartGroupResult
                {
                    Status = match.Status,
                    Note = match.Note,
                    GeometryToleranceMm = match.GeometryToleranceMm,
                    AppliedToleranceMm = match.AppliedToleranceMm,
                    ActualDeviationMm = maxDeviation,
                    VerificationStatus = match.VerificationStatus,
                    VerificationReason = evidence,
                    FlatCheckStatus = match.FlatCheckStatus,
                    FoldedCheckStatus = match.FoldedCheckStatus,
                    MeaningExplanation = match.MeaningExplanation,
                    ComparisonExplanation = evidence,
                    NextStepGuidance = match.NextStepGuidance,
                    TechnicalDetails = evidence
                };
                group.Items.AddRange(members.OrderBy(item => positions[item]));
                groups.Add(group);
            }

            return groups.OrderBy(group => positions[group.Items[0]])
                .ThenBy(group => positions[group.Items[1]]).ToList();
        }

        private static bool CanGroup(SamePartGroupResult match)
        {
            return match.VerificationStatus == "VERIFIED_SAME" &&
                (match.Status == "SAME FULL" || match.Status == "SAME TOLERANCE");
        }

        private SamePartGroupResult ComparePair(SamePartItemResult a, SamePartItemResult b, MathUtility math)
        {
            double tolerance = Math.Max(0, Math.Min(toleranceOptions.EdgeLengthMm, toleranceOptions.HoleLinearMm));
            SamePartShapeMatch flat = CompareShape(a, b, true, math, tolerance, out double flatDeviation, out bool flatExact);
            if (flat == SamePartShapeMatch.None) return null;

            SamePartShapeMatch folded = CompareShape(a, b, false, math, tolerance, out double foldedDeviation, out bool foldedExact);
            bool sameStock = string.Equals(a.MaterialKey, b.MaterialKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ThicknessKey, b.ThicknessKey, StringComparison.OrdinalIgnoreCase);
            string status;
            string note;
            if (folded == SamePartShapeMatch.Reflected)
            {
                status = "CHECK MIRROR";
                note = "Khối 3D khớp khi phản chiếu gương. "
                    + (flat == SamePartShapeMatch.Direct ? "Phôi trải khớp trực tiếp." : "Phôi trải cũng khớp khi phản chiếu.");
            }
            else if (folded == SamePartShapeMatch.None || flat == SamePartShapeMatch.Reflected)
            {
                status = "SAME FLAT";
                note = folded == SamePartShapeMatch.None
                    ? "Đã xác minh phôi trải. Chưa xác nhận quan hệ giữa hai khối 3D sau chấn."
                    : "Khối 3D khớp trực tiếp. Phôi trải khớp khi phản chiếu.";
            }
            else if (!sameStock)
            {
                status = "SAME GEOMETRY";
                note = "Hình học khớp. Vật liệu hoặc bề dày khai báo khác nhau.";
            }
            else if (flatExact && foldedExact)
            {
                status = "SAME FULL";
                note = "Phôi trải và khối 3D khớp trực tiếp. Vật liệu và bề dày giống nhau.";
            }
            else if (Math.Max(flatDeviation, foldedDeviation) <= 1e-7)
            {
                status = "UNVERIFIED";
                note = "Các cạnh khớp trong phép đo. Chưa xác minh hai khối 3D trùng nhau.";
            }
            else
            {
                status = "SAME TOLERANCE";
                note = "Phôi trải và khối 3D khớp trong giới hạn dung sai đã chọn.";
            }

            if (!sameStock && status == "CHECK MIRROR")
                note += " Vật liệu hoặc bề dày khai báo khác nhau.";
            string evidence = $"Phôi trải {DescribeMatch(flat, flatExact)}, 3D {DescribeMatch(folded, foldedExact)}.";
            var result = new SamePartGroupResult
            {
                Status = status,
                Note = note,
                GeometryToleranceMm = tolerance,
                AppliedToleranceMm = flatExact && foldedExact ? (double?)null : tolerance,
                ActualDeviationMm = folded == SamePartShapeMatch.None || flatExact && foldedExact
                    ? (double?)null : Math.Max(flatDeviation, foldedDeviation),
                VerificationStatus = status == "SAME FLAT" || status == "UNVERIFIED" ? "INCONCLUSIVE" : "VERIFIED_SAME",
                VerificationReason = evidence,
                FlatCheckStatus = MatchStatus(flat),
                FoldedCheckStatus = MatchStatus(folded),
                MeaningExplanation = note,
                ComparisonExplanation = evidence,
                TechnicalDetails = evidence
            };
            result.Items.Add(a);
            result.Items.Add(b);
            return result;
        }

        private SamePartShapeMatch CompareShape(SamePartItemResult a, SamePartItemResult b,
            bool flat, MathUtility math, double tolerance, out double deviation, out bool exact)
        {
            var first = flat ? a.FlatGeometry : a.FoldedGeometry;
            var second = flat ? b.FlatGeometry : b.FoldedGeometry;
            SamePartShapeMatch native = SamePartGeometryVerifier.MatchNative(first, second, math);
            deviation = 0;
            exact = native != SamePartShapeMatch.None;
            if (exact) return native;

            if (tolerance <= 0 ||
                !AreMetricsWithinTolerance(flat ? a.FlatBroadMetrics : a.FoldedBroadMetrics,
                    flat ? b.FlatBroadMetrics : b.FoldedBroadMetrics) ||
                (flat && !AreFlatProfilesWithinTolerance(a.FlatProfileMetrics, b.FlatProfileMetrics)))
                return SamePartShapeMatch.None;

            if (SamePartGeometryVerifier.TryMatch(first, second, tolerance, out deviation, out _))
                return SamePartShapeMatch.Direct;
            if (SamePartGeometryVerifier.TryMatchMirror(first, second, tolerance, out deviation, out _))
                return SamePartShapeMatch.Reflected;
            return SamePartShapeMatch.None;
        }

        private static string MatchStatus(SamePartShapeMatch match)
        {
            switch (match)
            {
                case SamePartShapeMatch.Direct: return "VERIFIED_SAME";
                case SamePartShapeMatch.Reflected: return "VERIFIED_REFLECTED";
                default: return "INCONCLUSIVE";
            }
        }

        private static string DescribeMatch(SamePartShapeMatch match, bool exact)
        {
            if (match == SamePartShapeMatch.None) return "chưa xác minh";
            string relation = match == SamePartShapeMatch.Direct ? "khớp trực tiếp" : "khớp khi phản chiếu";
            return relation + (exact ? " (đã đối chiếu hai khối bằng SOLIDWORKS)" : " (đạt dung sai cạnh và biên dạng)");
        }

        private bool AreMetricsWithinTolerance(
            BroadGeometryMetrics first,
            BroadGeometryMetrics second)
        {
            if (first == null || second == null || first.BodyCount != second.BodyCount)
                return false;
            if (!WithinAbsoluteOrRelative(first.AreaMm2, second.AreaMm2,
                toleranceOptions.AreaAbsoluteMm2,
                toleranceOptions.AreaRelativePercent / 100.0))
                return false;
            if (Math.Abs(first.EdgeLengthMm - second.EdgeLengthMm) > toleranceOptions.EdgeLengthMm)
                return false;
            if (!WithinAbsoluteOrRelative(first.VolumeMm3, second.VolumeMm3,
                toleranceOptions.VolumeAbsoluteMm3,
                toleranceOptions.VolumeRelativePercent / 100.0))
                return false;
            // Translation & rotation invariant metric filter:
            // Absolute CenterOfMass coordinates depend on origin placement and MUST NOT be used as a hard filter.
            // Instead, principal moments of inertia about the center of mass are coordinate-independent scalars:
            if (first.PrincipalMoments.Count != second.PrincipalMoments.Count)
                return false;
            for (int i = 0; i < first.PrincipalMoments.Count; i++)
            {
                if (!WithinAbsoluteOrRelative(
                    first.PrincipalMoments[i], second.PrincipalMoments[i], 1e-12,
                    toleranceOptions.PrincipalMomentRelativePercent / 100.0))
                    return false;
            }
            return true;
        }

        private static bool WithinAbsoluteOrRelative(
            double first,
            double second,
            double absoluteTolerance,
            double relativeTolerance)
        {
            double difference = Math.Abs(first - second);
            double relativeLimit = Math.Max(Math.Abs(first), Math.Abs(second)) * relativeTolerance;
            return difference <= Math.Max(absoluteTolerance, relativeLimit);
        }

        private bool AreFlatProfilesWithinTolerance(
            FlatProfileMetrics first,
            FlatProfileMetrics second)
        {
            if (first == null || second == null)
                return false;
            if (first.InnerLoopCount != second.InnerLoopCount)
                return false;
            if (!AreSortedValuesWithin(first.CenterDistancesMm, second.CenterDistancesMm,
                toleranceOptions.HoleLinearMm))
                return false;

            bool[] used = new bool[second.InnerLoops.Count];
            foreach (InternalLoopMetrics source in first.InnerLoops)
            {
                int matchIndex = -1;
                for (int i = 0; i < second.InnerLoops.Count; i++)
                {
                    if (!used[i] && AreInternalLoopsWithinTolerance(source, second.InnerLoops[i]))
                    {
                        matchIndex = i;
                        break;
                    }
                }
                if (matchIndex < 0)
                    return false;
                used[matchIndex] = true;
            }
            return true;
        }

        private bool AreInternalLoopsWithinTolerance(
            InternalLoopMetrics first,
            InternalLoopMetrics second)
        {
            if (first == null || second == null)
                return false;
            if (!string.Equals(first.TopologyKey ?? "", second.TopologyKey ?? "",
                StringComparison.Ordinal))
                return false;
            if (Math.Abs(first.PerimeterMm - second.PerimeterMm) > toleranceOptions.HoleLinearMm)
                return false;
            if (!AreSortedValuesWithin(first.EdgeLengthsMm, second.EdgeLengthsMm,
                toleranceOptions.HoleLinearMm))
                return false;
            if (!AreSortedValuesWithin(first.RadiiMm, second.RadiiMm,
                toleranceOptions.HoleRadiusMm))
                return false;
            return AreSortedValuesWithin(first.OuterDistancesMm, second.OuterDistancesMm,
                toleranceOptions.HoleLinearMm);
        }

        private static bool AreSortedValuesWithin(
            IList<double> first,
            IList<double> second,
            double tolerance)
        {
            if (first == null || second == null || first.Count != second.Count)
                return false;
            for (int i = 0; i < first.Count; i++)
            {
                if (Math.Abs(first[i] - second[i]) > tolerance)
                    return false;
            }
            return true;
        }

        private List<SamePartCheckTarget> GetTargets(DataGridViewRow row)
        {
            List<SamePartCheckTarget> targets = new List<SamePartCheckTarget>();
            AddTargets(targets, row.Tag, row);
            return targets;
        }

        private void AddTargets(List<SamePartCheckTarget> targets, object source, DataGridViewRow row)
        {
            if (source == null)
                return;
            IEnumerable enumerable = source as IEnumerable;
            if (enumerable != null && !(source is string) && !(source is Component2))
            {
                foreach (object value in enumerable)
                    AddTargets(targets, value, row);
                return;
            }

            Component2 component = source as Component2;
            if (component != null)
            {
                string path = "";
                string configuration = "";
                string name = "";
                string assemblyPath = "";
                try { path = component.GetPathName() ?? ""; } catch { }
                try { configuration = component.ReferencedConfiguration ?? ""; } catch { }
                try { name = component.Name2 ?? ""; } catch { }
                assemblyPath = GetContainingAssemblyPath(component);
                var target = CreateTarget(row, path, configuration, name, assemblyPath);
                target.HasComponentReference = true;
                targets.Add(target);
                return;
            }

            string pathText = source as string;
            if (!string.IsNullOrWhiteSpace(pathText))
                targets.Add(CreateTarget(row, pathText, "", GetCellText(row, 5), ""));
        }

        private SamePartCheckTarget CreateTarget(
            DataGridViewRow row,
            string path,
            string configuration,
            string componentName,
            string assemblyPath)
        {
            return new SamePartCheckTarget
            {
                BomRowIndex = row.Index,
                BuhinNo = GetCellText(row, 1),
                Material = GetCellText(row, 2),
                Thickness = GetCellText(row, 3),
                BomFileName = GetCellText(row, 5),
                ComponentName = componentName ?? "",
                PartPath = path ?? "",
                AssemblyPath = assemblyPath ?? "",
                Configuration = configuration ?? ""
            };
        }

        private string GetContainingAssemblyPath(Component2 component)
        {
            if (component == null)
                return topLevelAssemblyPath ?? "";

            try
            {
                Component2 parent = component.GetParent() as Component2;
                while (parent != null)
                {
                    string parentPath = "";
                    try { parentPath = parent.GetPathName() ?? ""; } catch { }
                    if (string.Equals(Path.GetExtension(parentPath), ".SLDASM",
                        StringComparison.OrdinalIgnoreCase))
                        return parentPath;

                    try { parent = parent.GetParent() as Component2; }
                    catch { parent = null; }
                }
            }
            catch
            {
            }

            return topLevelAssemblyPath ?? "";
        }

        private static void AddAssemblyPath(SamePartItemResult item, string assemblyPath)
        {
            if (item == null || string.IsNullOrWhiteSpace(assemblyPath))
                return;

            string path = assemblyPath.Trim();
            if (!item.AssemblyPaths.Any(existing =>
                string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)))
                item.AssemblyPaths.Add(path);
        }

        private SamePartItemResult CreateErrorFromRow(DataGridViewRow row, string error)
        {
            return new SamePartItemResult
            {
                BomRowIndex = row.Index,
                BuhinNo = GetCellText(row, 1),
                Material = GetCellText(row, 2),
                Thickness = GetCellText(row, 3),
                BomFileName = GetCellText(row, 5),
                Error = error
            };
        }

        // Select precisely the BOM-requested folded configuration. If the BOM has
        // no configuration, accept active folded configuration or the sole folded
        // configuration only. Never silently select an unrelated configuration.
        private string FindSourceConfiguration(ModelDoc2 model, string requested)
        {
            if (model == null) return "";
            string requestedName = (requested ?? "").Trim();
            string[] names = ToObjectArray(model.GetConfigurationNames())
                .Select(v => Convert.ToString(v ?? "").Trim())
                .Where(v => v.Length > 0 &&
                    v.IndexOf("FLAT-PATTERN", StringComparison.OrdinalIgnoreCase) < 0)
                .ToArray();
            if (requestedName.Length > 0)
                return names.FirstOrDefault(v => string.Equals(v, requestedName,
                    StringComparison.OrdinalIgnoreCase)) ?? "";

            try
            {
                Configuration active = model.ConfigurationManager == null
                    ? null : model.ConfigurationManager.ActiveConfiguration;
                string activeName = active == null ? "" : (active.Name ?? "");
                string exact = names.FirstOrDefault(v => string.Equals(v, activeName,
                    StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(exact)) return exact;
            }
            catch { }
            return names.Length == 1 ? names[0] : "";
        }

        private string FindFlatConfiguration(ModelDoc2 model, string sourceConfiguration)
        {
            if (model == null || string.IsNullOrWhiteSpace(sourceConfiguration))
                return "";
            string source = sourceConfiguration.Trim();
            // Only exact derived configurations; no fallback across unrelated Part configurations.
            string[] expected = {
                source + "SM-FLAT-PATTERN",
                source + "-SM-FLAT-PATTERN",
                source + "_SM-FLAT-PATTERN"
            };
            var matches = ToObjectArray(model.GetConfigurationNames())
                .Select(v => Convert.ToString(v ?? "").Trim())
                .Where(name => expected.Any(e => string.Equals(name, e,
                    StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return matches.Count == 1 ? matches[0] : "";
        }

        private bool TryShowConfiguration(ModelDoc2 model, string configurationName)
        {
            if (model == null || string.IsNullOrWhiteSpace(configurationName))
                return false;
            try
            {
                // SOLIDWORKS may report success while another configuration remains
                // active. Check ActiveConfiguration unconditionally.
                model.ShowConfiguration2(configurationName);
                Configuration active = model.ConfigurationManager == null
                    ? null : model.ConfigurationManager.ActiveConfiguration;
                return active != null && string.Equals(active.Name,
                    configurationName, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private string CreateTemporaryPartCopy(string partPath)
        {
            try
            {
                string directory = Path.Combine(Path.GetTempPath(), "ADDIN_CHECK_SAME_PART", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                // SolidWorks khong cho mo hai document co cung title, ke ca khi
                // chung nam o hai thu muc khac nhau. Dat title rieng cho ban sao
                // tam de tranh swFileWithSameTitleAlreadyOpen (Error=65536).
                string uniqueFileName = "CHK_" +
                    Guid.NewGuid().ToString("N").Substring(0, 12) + "_" +
                    Path.GetFileName(partPath);
                string destination = Path.Combine(directory, uniqueFileName);
                File.Copy(partPath, destination, true);
                Log("Create temp: source=" + partPath + "; copy=" + destination);
                return destination;
            }
            catch (Exception ex)
            {
                Log("Create temp ERROR: " + ex.Message);
                return "";
            }
        }

        private void DeleteTemporaryPartCopy(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (File.Exists(path))
                    File.Delete(path);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
            catch (Exception ex)
            {
                Log("Delete temp ERROR: " + ex.Message);
            }
        }

        private void RestoreDocument(ModelDoc2 originalDocument)
        {
            if (swApp == null || originalDocument == null)
                return;
            try
            {
                int errors = 0;
                swApp.ActivateDoc3(originalDocument.GetTitle(), false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            }
            catch { }
        }

        private int CountCheckedRows()
        {
            int count = 0;
            foreach (DataGridViewRow row in gridBom.Rows)
            {
                if (!row.IsNewRow && Convert.ToBoolean(row.Cells[0].Value ?? false))
                    count++;
            }
            return count;
        }

        private static void ThrowIfCanceled(Func<bool> callback)
        {
            if (callback != null && callback())
                throw new OperationCanceledException();
        }

        private static bool IsCancellationRequested(Func<bool> callback)
        {
            return callback != null && callback();
        }

        private static string GetCellText(DataGridViewRow row, int columnIndex)
        {
            if (row == null || columnIndex < 0 || columnIndex >= row.Cells.Count)
                return "";
            return Convert.ToString(row.Cells[columnIndex].Value ?? "").Trim();
        }

        private static string NormalizeMaterial(string value)
        {
            string text = (value ?? "").Trim().ToUpperInvariant();
            if (text.Contains("SUS") || text.Contains("STAINLESS") || text.Contains("ステンレス"))
                return "SUS";
            if (text.Contains("AL") || text.Contains("A1100") || text.Contains("A3003") ||
                text.Contains("A5052") || text.Contains("アルミ"))
                return "AL";
            if (text.Contains("CU") || text.Contains("COPPER") || text.Contains("銅"))
                return "CU";
            if (text.Contains("ST") || text.Contains("STEEL") || text.Contains("スチール"))
                return "ST";
            return Regex.Replace(text, @"\s+", "");
        }

        private static string NormalizeThickness(string value)
        {
            Match match = Regex.Match(value ?? "", @"[-+]?\d+(?:[\.,]\d+)?");
            if (!match.Success)
                return (value ?? "").Trim().ToUpperInvariant();
            double number;
            if (!double.TryParse(match.Value.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out number))
            {
                return (value ?? "").Trim().ToUpperInvariant();
            }
            return number.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static decimal SortBuhinNo(string value)
        {
            decimal number;
            return decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out number)
                ? number
                : decimal.MaxValue;
        }

        private static object[] ToObjectArray(object value)
        {
            if (value == null)
                return new object[0];
            object[] objects = value as object[];
            if (objects != null)
                return objects;
            Array array = value as Array;
            if (array == null)
                return new object[0];
            object[] result = new object[array.Length];
            for (int i = 0; i < array.Length; i++)
                result[i] = array.GetValue(i);
            return result;
        }

        private void LogItem(SamePartItemResult item)
        {
            if (item == null)
                return;
            Log("PART: " + item.BuhinNo + " | " + item.PartPath);
            Log("  Assembly: " + string.Join(" | ", item.AssemblyPaths));
            Log("  Config gap: " + item.Configuration);
            Log("  Config flat: " + item.FlatConfiguration);
            Log("  Material/Thickness: " + item.MaterialKey + " / " + item.ThicknessKey);
            Log("  Folded broad: " + item.FoldedBroadSummary + " | " + ShortHash(item.FoldedBroadSignature));
            Log("  Flat broad: " + item.FlatBroadSummary + " | " + ShortHash(item.FlatBroadSignature));
            Log("  Flat profile: " + item.FlatProfileSummary);
            if (!string.IsNullOrEmpty(item.TechnicalDetails))
                Log("  Edge verification: " + item.TechnicalDetails);
            if (!string.IsNullOrWhiteSpace(item.Error))
                Log("  ERROR: " + item.Error);
        }

        private void Log(string text)
        {
            string line = "[CHECK SAME PART] " + (text ?? "");
            debugLines.Add(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line);
            Debug.WriteLine(line);
        }

        private string SaveDebugLog()
        {
            try
            {
                string desktop = System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory);
                string path = Path.Combine(desktop,
                    "CHECK_SAME_PART_DEBUG_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                File.WriteAllLines(path, debugLines, new UTF8Encoding(false));
                return path;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK SAME PART] Save debug ERROR: " + ex.Message);
                return "";
            }
        }

        private static string ShortHash(string value)
        {
            string text = value ?? "";
            return text.Length <= 20 ? text : text.Substring(0, 20);
        }
    }

    internal static class GeometrySignatureBuilder
    {
        private const double LengthScale = 1000000.0;
        private const double AreaScale = 100000000.0;
        // Dung sai nhom ung vien: 0.01 mm cho chieu dai va 0.1 mm2 cho dien tich.
        // Chu ky chinh xac van duoc giu lai de debug va xac nhan cap trung tuyet doi.
        private const double CandidateLengthScale = 100000.0;
        private const double CandidateAreaScale = 10000000.0;

        public static string Create(ModelDoc2 model, Func<bool> isCancellationRequested)
        {
            PartDoc part = model as PartDoc;
            if (part == null)
                return "";

            object[] bodies = ToObjectArray(part.GetBodies2((int)swBodyType_e.swSolidBody, true));
            if (bodies.Length == 0)
                return "";

            List<string> bodyTokens = new List<string>();
            foreach (object bodyObject in bodies)
            {
                ThrowIfCanceled(isCancellationRequested);
                Body2 body = bodyObject as Body2;
                if (body == null)
                    continue;
                bodyTokens.Add(CreateBodyToken(body, isCancellationRequested));
            }
            bodyTokens.Sort(StringComparer.Ordinal);
            return Hash(string.Join("||", bodyTokens));
        }

        public static string CreateCandidate(ModelDoc2 model, Func<bool> isCancellationRequested)
        {
            PartDoc part = model as PartDoc;
            if (part == null)
                return "";

            List<string> bodyTokens = new List<string>();
            foreach (object bodyObject in ToObjectArray(
                part.GetBodies2((int)swBodyType_e.swSolidBody, true)))
            {
                ThrowIfCanceled(isCancellationRequested);
                Body2 body = bodyObject as Body2;
                if (body != null)
                    bodyTokens.Add(CreateCandidateBodyToken(body, isCancellationRequested));
            }
            bodyTokens.Sort(StringComparer.Ordinal);
            return Hash(string.Join("||", bodyTokens));
        }

        public static string CreateBroad(
            ModelDoc2 model,
            Func<bool> isCancellationRequested,
            out string summary,
            out BroadGeometryMetrics metrics)
        {
            summary = "";
            metrics = new BroadGeometryMetrics();
            PartDoc part = model as PartDoc;
            if (part == null)
                return "";

            List<string> bodyTokens = new List<string>();
            foreach (object bodyObject in ToObjectArray(
                part.GetBodies2((int)swBodyType_e.swSolidBody, true)))
            {
                ThrowIfCanceled(isCancellationRequested);
                Body2 body = bodyObject as Body2;
                if (body == null)
                    continue;
                metrics.BodyCount++;

                double area = 0;
                foreach (object faceObject in ToObjectArray(body.GetFaces()))
                {
                    Face2 face = faceObject as Face2;
                    if (face == null) continue;
                    try { area += face.GetArea(); } catch { }
                }

                double edgeLength = 0;
                foreach (object edgeObject in ToObjectArray(body.GetEdges()))
                {
                    Edge edge = edgeObject as Edge;
                    if (edge == null) continue;
                    try
                    {
                        Curve curve = edge.GetCurve() as Curve;
                        CurveParamData parameters = edge.GetCurveParams3();
                        if (curve != null && parameters != null)
                            edgeLength += curve.GetLength3(parameters.UMinValue, parameters.UMaxValue);
                    }
                    catch { }
                }

                List<long> massTokens = new List<long>();
                try
                {
                    object value = body.GetMassProperties(1.0);
                    Array array = value as Array;
                    if (array != null)
                    {
                        if (array.Length > 3)
                        {
                            metrics.CenterOfMassX = Convert.ToDouble(array.GetValue(0), CultureInfo.InvariantCulture) * 1000.0;
                            metrics.CenterOfMassY = Convert.ToDouble(array.GetValue(1), CultureInfo.InvariantCulture) * 1000.0;
                            metrics.CenterOfMassZ = Convert.ToDouble(array.GetValue(2), CultureInfo.InvariantCulture) * 1000.0;
                            metrics.VolumeMm3 += Math.Abs(Convert.ToDouble(
                                array.GetValue(3), CultureInfo.InvariantCulture)) * 1000000000.0;
                        }
                        if (array.Length >= 12)
                        {
                            double ixx = Convert.ToDouble(array.GetValue(6), CultureInfo.InvariantCulture);
                            double iyy = Convert.ToDouble(array.GetValue(7), CultureInfo.InvariantCulture);
                            double izz = Convert.ToDouble(array.GetValue(8), CultureInfo.InvariantCulture);
                            double ixy = Convert.ToDouble(array.GetValue(9), CultureInfo.InvariantCulture);
                            double iyz = Convert.ToDouble(array.GetValue(10), CultureInfo.InvariantCulture);
                            double izx = Convert.ToDouble(array.GetValue(11), CultureInfo.InvariantCulture);
                            metrics.PrincipalMoments.AddRange(EigenvaluesSymmetric3x3(
                                ixx, iyy, izz, ixy, iyz, izx));
                        }
                        // Bo toa do tam khoi (0..2), chi giu volume/mass va cac
                        // moment bat bien. Sap xep 3 moment cuoi de bo huong truc.
                        List<double> raw = new List<double>();
                        for (int i = 3; i < array.Length; i++)
                            raw.Add(Convert.ToDouble(array.GetValue(i), CultureInfo.InvariantCulture));
                        if (raw.Count >= 3)
                        {
                            List<long> tail = raw.Skip(Math.Max(0, raw.Count - 3))
                                .Select(number => Quantize(Math.Abs(number), 1000000000.0))
                                .OrderBy(number => number)
                                .ToList();
                            foreach (double number in raw.Take(Math.Max(0, raw.Count - 3)))
                                massTokens.Add(Quantize(Math.Abs(number), 1000000000.0));
                            massTokens.AddRange(tail);
                        }
                        else
                        {
                            massTokens.AddRange(raw.Select(number =>
                                Quantize(Math.Abs(number), 1000000000.0)));
                        }
                    }
                }
                catch { }

                metrics.AreaMm2 += area * 1000000.0;
                metrics.EdgeLengthMm += edgeLength * 1000.0;

                string token = "A" + Quantize(area, 1000000.0)
                    + "|L" + Quantize(edgeLength, 10000.0)
                    + "|M" + string.Join(",", massTokens);
                bodyTokens.Add(token);
            }
            metrics.PrincipalMoments.Sort();
            bodyTokens.Sort(StringComparer.Ordinal);
            summary = string.Join("||", bodyTokens);
            return summary.Length == 0 ? "" : Hash(summary);
        }

        public static FlatProfileMetrics CreateFlatProfileMetrics(
            ModelDoc2 model,
            Func<bool> isCancellationRequested,
            out string exactSignature,
            out string candidateSignature,
            out string summary)
        {
            FlatProfileMetrics result = new FlatProfileMetrics();
            exactSignature = "";
            candidateSignature = "";
            summary = "";
            PartDoc part = model as PartDoc;
            if (part == null)
                return result;

            foreach (object bodyObject in ToObjectArray(
                part.GetBodies2((int)swBodyType_e.swSolidBody, true)))
            {
                ThrowIfCanceled(isCancellationRequested);
                Body2 body = bodyObject as Body2;
                Face2 mainFace = FindLargestPlanarFace(body);
                if (mainFace == null)
                    continue;

                List<double[]> outerReferencePoints = new List<double[]>();
                List<InternalLoopMetrics> bodyInnerLoops = new List<InternalLoopMetrics>();
                foreach (object loopObject in ToObjectArray(mainFace.GetLoops()))
                {
                    ThrowIfCanceled(isCancellationRequested);
                    Loop2 loop = loopObject as Loop2;
                    if (loop == null)
                        continue;

                    bool isOuter = false;
                    try { isOuter = loop.IsOuter(); } catch { }
                    List<double[]> loopReferencePoints;
                    InternalLoopMetrics metric = ReadLoopMetrics(
                        loop,
                        isCancellationRequested,
                        out loopReferencePoints);
                    if (isOuter)
                    {
                        outerReferencePoints.AddRange(loopReferencePoints);
                        continue;
                    }
                    if (metric != null)
                        bodyInnerLoops.Add(metric);
                }

                outerReferencePoints = DistinctPoints(outerReferencePoints, 1e-9);
                foreach (InternalLoopMetrics metric in bodyInnerLoops)
                {
                    foreach (double[] point in outerReferencePoints)
                        metric.OuterDistancesMm.Add(Distance(metric.CenterM, point) * 1000.0);
                    metric.OuterDistancesMm.Sort();
                    result.InnerLoops.Add(metric);
                }
            }

            result.InnerLoopCount = result.InnerLoops.Count;
            for (int i = 0; i < result.InnerLoops.Count; i++)
            {
                for (int j = i + 1; j < result.InnerLoops.Count; j++)
                {
                    result.CenterDistancesMm.Add(Distance(
                        result.InnerLoops[i].CenterM,
                        result.InnerLoops[j].CenterM) * 1000.0);
                }
            }
            result.CenterDistancesMm.Sort();
            exactSignature = BuildFlatProfileToken(result, 1000.0);
            candidateSignature = BuildFlatProfileToken(result, 100.0);
            summary = "loops=" + result.InnerLoopCount
                + ", centerDistances=" + result.CenterDistancesMm.Count;
            return result;
        }

        private static Face2 FindLargestPlanarFace(Body2 body)
        {
            if (body == null)
                return null;
            Face2 largest = null;
            double largestArea = 0;
            foreach (object faceObject in ToObjectArray(body.GetFaces()))
            {
                Face2 face = faceObject as Face2;
                if (face == null)
                    continue;
                try
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface == null || !surface.IsPlane())
                        continue;
                    double area = face.GetArea();
                    if (area > largestArea)
                    {
                        largestArea = area;
                        largest = face;
                    }
                }
                catch { }
            }
            return largest;
        }

        private static InternalLoopMetrics ReadLoopMetrics(
            Loop2 loop,
            Func<bool> isCancellationRequested,
            out List<double[]> referencePoints)
        {
            referencePoints = new List<double[]>();
            if (loop == null)
                return null;

            InternalLoopMetrics metric = new InternalLoopMetrics();
            int lineCount = 0;
            int circleCount = 0;
            int otherCount = 0;
            object[] edges = ToObjectArray(loop.GetEdges());
            foreach (object edgeObject in edges)
            {
                ThrowIfCanceled(isCancellationRequested);
                Edge edge = edgeObject as Edge;
                if (edge == null)
                {
                    otherCount++;
                    continue;
                }

                Curve curve = null;
                try { curve = edge.GetCurve() as Curve; } catch { }
                double lengthMm = 0;
                if (curve != null)
                {
                    try
                    {
                        CurveParamData parameters = edge.GetCurveParams3();
                        if (parameters != null)
                            lengthMm = curve.GetLength3(
                                parameters.UMinValue,
                                parameters.UMaxValue) * 1000.0;
                    }
                    catch { }

                    try
                    {
                        if (curve.IsLine())
                        {
                            lineCount++;
                        }
                        else if (curve.IsCircle())
                        {
                            circleCount++;
                            double[] circle = curve.CircleParams as double[];
                            if (circle != null && circle.Length > 6)
                            {
                                metric.RadiiMm.Add(Math.Abs(circle[6]) * 1000.0);
                                referencePoints.Add(new[] { circle[0], circle[1], circle[2] });
                            }
                        }
                        else
                        {
                            otherCount++;
                        }
                    }
                    catch { otherCount++; }
                }
                else
                {
                    otherCount++;
                }

                metric.PerimeterMm += lengthMm;
                metric.EdgeLengthsMm.Add(lengthMm);
                AddEdgeVertexPoint(edge, true, referencePoints);
                AddEdgeVertexPoint(edge, false, referencePoints);
            }

            referencePoints = DistinctPoints(referencePoints, 1e-9);
            if (referencePoints.Count == 0)
                return null;
            metric.CenterM = new[]
            {
                (referencePoints.Min(point => point[0]) + referencePoints.Max(point => point[0])) * 0.5,
                (referencePoints.Min(point => point[1]) + referencePoints.Max(point => point[1])) * 0.5,
                (referencePoints.Min(point => point[2]) + referencePoints.Max(point => point[2])) * 0.5
            };
            metric.EdgeLengthsMm.Sort();
            metric.RadiiMm.Sort();
            metric.TopologyKey = "E" + edges.Length
                + "|L" + lineCount
                + "|C" + circleCount
                + "|U" + otherCount;
            return metric;
        }

        private static void AddEdgeVertexPoint(
            Edge edge,
            bool start,
            List<double[]> points)
        {
            if (edge == null || points == null)
                return;
            try
            {
                Vertex vertex = start
                    ? edge.GetStartVertex() as Vertex
                    : edge.GetEndVertex() as Vertex;
                double[] point = vertex == null ? null : vertex.GetPoint() as double[];
                if (point != null && point.Length >= 3)
                    points.Add(new[] { point[0], point[1], point[2] });
            }
            catch { }
        }

        private static List<double[]> DistinctPoints(
            IEnumerable<double[]> points,
            double tolerance)
        {
            List<double[]> result = new List<double[]>();
            foreach (double[] point in points ?? Enumerable.Empty<double[]>())
            {
                if (point == null || point.Length < 3)
                    continue;
                if (!result.Any(existing => Distance(existing, point) <= tolerance))
                    result.Add(point);
            }
            return result;
        }

        private static string BuildFlatProfileToken(
            FlatProfileMetrics metrics,
            double scalePerMm)
        {
            if (metrics == null)
                return "";
            List<string> loops = metrics.InnerLoops.Select(loop =>
                loop.TopologyKey
                + "|P" + Quantize(loop.PerimeterMm, scalePerMm)
                + "|E" + string.Join(",", loop.EdgeLengthsMm.Select(
                    value => Quantize(value, scalePerMm)))
                + "|R" + string.Join(",", loop.RadiiMm.Select(
                    value => Quantize(value, scalePerMm)))
                + "|O" + string.Join(",", loop.OuterDistancesMm.Select(
                    value => Quantize(value, scalePerMm))))
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();
            return Hash("H" + metrics.InnerLoopCount
                + "|L=" + string.Join(";", loops)
                + "|D=" + string.Join(",", metrics.CenterDistancesMm.Select(
                    value => Quantize(value, scalePerMm))));
        }

        private static IEnumerable<double> EigenvaluesSymmetric3x3(
            double ixx,
            double iyy,
            double izz,
            double ixy,
            double iyz,
            double izx)
        {
            double[,] matrix =
            {
                { ixx, ixy, izx },
                { ixy, iyy, iyz },
                { izx, iyz, izz }
            };
            for (int iteration = 0; iteration < 32; iteration++)
            {
                int p = 0;
                int q = 1;
                double largest = Math.Abs(matrix[0, 1]);
                if (Math.Abs(matrix[0, 2]) > largest)
                {
                    p = 0; q = 2; largest = Math.Abs(matrix[0, 2]);
                }
                if (Math.Abs(matrix[1, 2]) > largest)
                {
                    p = 1; q = 2; largest = Math.Abs(matrix[1, 2]);
                }
                if (largest < 1e-20)
                    break;

                double angle = 0.5 * Math.Atan2(
                    2.0 * matrix[p, q], matrix[q, q] - matrix[p, p]);
                double cosine = Math.Cos(angle);
                double sine = Math.Sin(angle);
                double app = matrix[p, p];
                double aqq = matrix[q, q];
                double apq = matrix[p, q];
                matrix[p, p] = cosine * cosine * app
                    - 2.0 * sine * cosine * apq + sine * sine * aqq;
                matrix[q, q] = sine * sine * app
                    + 2.0 * sine * cosine * apq + cosine * cosine * aqq;
                matrix[p, q] = matrix[q, p] = 0.0;
                for (int r = 0; r < 3; r++)
                {
                    if (r == p || r == q)
                        continue;
                    double arp = matrix[r, p];
                    double arq = matrix[r, q];
                    matrix[r, p] = matrix[p, r] = cosine * arp - sine * arq;
                    matrix[r, q] = matrix[q, r] = sine * arp + cosine * arq;
                }
            }
            return new[]
            {
                Math.Abs(matrix[0, 0]),
                Math.Abs(matrix[1, 1]),
                Math.Abs(matrix[2, 2])
            }.OrderBy(value => value);
        }

        // Chu ky thuan/nghich doc lap voi vi tri va phep xoay. No thay doi dau
        // khi hinh hoc bi mirror, nhung khong thay doi khi chi tiet chi bi xoay.
        public static string CreateChirality(ModelDoc2 model, Func<bool> isCancellationRequested)
        {
            PartDoc part = model as PartDoc;
            if (part == null)
                return "";

            List<string> tokens = new List<string>();
            foreach (object bodyObject in ToObjectArray(
                part.GetBodies2((int)swBodyType_e.swSolidBody, true)))
            {
                ThrowIfCanceled(isCancellationRequested);
                Body2 body = bodyObject as Body2;
                if (body == null)
                    continue;
                List<double[]> points = ReadVertices(body);
                string token = CreateBodyChirality(points, isCancellationRequested);
                if (token.Length > 0)
                    tokens.Add(token);
            }
            if (tokens.Count == 0)
                return "AMBIG";
            if (tokens.All(value => value == "PLANAR"))
                return "PLANAR";
            tokens.Sort(StringComparer.Ordinal);
            return string.Join("|", tokens);
        }

        public static void CreateFeatureDiagnostics(
            ModelDoc2 model,
            out string mirrorSignature,
            out string operationSignature,
            out string trace)
        {
            List<string> mirrorTokens = new List<string>();
            List<string> operationTokens = new List<string>();
            List<string> traceTokens = new List<string>();
            int count = 0;
            try
            {
                for (Feature feature = model == null ? null : model.FirstFeature() as Feature;
                    feature != null && count < 250;
                    feature = feature.GetNextFeature() as Feature)
                {
                    count++;
                    string name = "";
                    string type = "";
                    try { name = feature.Name ?? ""; } catch { }
                    try { type = feature.GetTypeName2() ?? ""; } catch { }
                    string compact = count.ToString(CultureInfo.InvariantCulture)
                        + ":" + type + ":" + name;
                    traceTokens.Add(compact);

                    if (IsOperationFeatureType(type))
                        operationTokens.Add(type.ToUpperInvariant());

                    string search = (type + " " + name).ToUpperInvariant();
                    if (search.Contains("MIRROR") ||
                        search.Contains("DERIVED") ||
                        search.Contains("STOCK") ||
                        search.Contains("MIRRORED") ||
                        search.Contains("ミラー") ||
                        search.Contains("鏡像"))
                    {
                        // Khong dua ten feature vao chu ky de viec doi ten khong lam sai ket qua.
                        mirrorTokens.Add(type.ToUpperInvariant());
                    }
                }
            }
            catch (Exception ex)
            {
                traceTokens.Add("TREE_ERROR:" + ex.GetType().Name + ":" + ex.Message);
            }

            mirrorTokens.Sort(StringComparer.Ordinal);
            operationTokens.Sort(StringComparer.Ordinal);
            mirrorSignature = mirrorTokens.Count == 0
                ? "NONE"
                : Hash(string.Join("|", mirrorTokens));
            operationSignature = operationTokens.Count == 0
                ? "NONE"
                : Hash(string.Join("|", operationTokens));
            trace = string.Join("; ", traceTokens);
        }

        private static bool IsOperationFeatureType(string type)
        {
            string value = (type ?? "").ToUpperInvariant();
            if (value.Length == 0)
                return false;
            string[] ignored =
            {
                "FOLDER", "REFPLANE", "ORIGIN", "PROFILEFEATURE",
                "CUTLIST", "FLATPATTERN", "MATERIAL", "HISTORY",
                "COMMENT", "SENSOR", "ENVFOLDER", "DETAILCABINET"
            };
            if (ignored.Any(token => value.Contains(token)))
                return false;
            return value.Contains("CUT")
                || value.Contains("EXTRU")
                || value == "ICE"
                || value.Contains("FLANGE")
                || value.Contains("BEND")
                || value.Contains("SHEETMETAL")
                || value.Contains("PATTERN")
                || value.Contains("MIRROR")
                || value.Contains("DERIVED")
                || value.Contains("STOCK")
                || value.Contains("HOLE");
        }

        // Chu ky nay co tinh den huong truc cua hinh hoc. No duoc tach khoi
        // chu ky invariant de mirror khong bi xep nham vao SAME.
        public static string CreateOrientation(ModelDoc2 model, Func<bool> isCancellationRequested)
        {
            PartDoc part = model as PartDoc;
            if (part == null)
                return "";

            List<string> bodyTokens = new List<string>();
            foreach (object bodyObject in ToObjectArray(
                part.GetBodies2((int)swBodyType_e.swSolidBody, true)))
            {
                ThrowIfCanceled(isCancellationRequested);
                Body2 body = bodyObject as Body2;
                if (body == null)
                    continue;

                List<double[]> points = new List<double[]>();
                foreach (object vertexObject in ToObjectArray(body.GetVertices()))
                {
                    Vertex vertex = vertexObject as Vertex;
                    if (vertex == null)
                        continue;
                    double[] point = null;
                    try { point = vertex.GetPoint() as double[]; } catch { }
                    if (point != null && point.Length >= 3)
                        points.Add(new[] { point[0], point[1], point[2] });
                }

                if (points.Count == 0)
                    continue;
                double cx = points.Average(point => point[0]);
                double cy = points.Average(point => point[1]);
                double cz = points.Average(point => point[2]);
                List<string> pointTokens = points.Select(point =>
                    Quantize(point[0] - cx, LengthScale) + "," +
                    Quantize(point[1] - cy, LengthScale) + "," +
                    Quantize(point[2] - cz, LengthScale))
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToList();
                bodyTokens.Add(string.Join(";", pointTokens));
            }

            bodyTokens.Sort(StringComparer.Ordinal);
            return Hash(string.Join("||", bodyTokens));
        }

        private static string CreateBodyToken(Body2 body, Func<bool> isCancellationRequested)
        {
            List<string> faces = new List<string>();
            List<string> edges = new List<string>();
            List<double[]> vertices = new List<double[]>();
            List<CircularEdgePlacement> circularEdges = new List<CircularEdgePlacement>();

            foreach (object faceObject in ToObjectArray(body.GetFaces()))
            {
                ThrowIfCanceled(isCancellationRequested);
                Face2 face = faceObject as Face2;
                if (face == null)
                    continue;
                double area = 0;
                try { area = face.GetArea(); } catch { }
                string type = "U";
                try
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface != null)
                    {
                        if (surface.IsPlane()) type = "P";
                        else if (surface.IsCylinder()) type = "C";
                        else if (surface.IsCone()) type = "N";
                        else if (surface.IsSphere()) type = "S";
                        else if (surface.IsTorus()) type = "T";
                    }
                }
                catch { }
                faces.Add(type + Quantize(area, AreaScale));
            }

            foreach (object edgeObject in ToObjectArray(body.GetEdges()))
            {
                ThrowIfCanceled(isCancellationRequested);
                Edge edge = edgeObject as Edge;
                if (edge == null)
                    continue;
                double length = 0;
                string type = "U";
                double radius = 0;
                CurveParamData edgeParameters = null;
                try
                {
                    Curve curve = edge.GetCurve() as Curve;
                    if (curve != null)
                    {
                        try
                        {
                            edgeParameters = edge.GetCurveParams3();
                            if (edgeParameters != null)
                                length = curve.GetLength3(edgeParameters.UMinValue, edgeParameters.UMaxValue);
                        }
                        catch { }
                        if (curve.IsLine()) type = "L";
                        else if (curve.IsCircle())
                        {
                            type = "C";
                            double[] circle = curve.CircleParams as double[];
                            if (circle != null && circle.Length > 6)
                            {
                                radius = circle[6];
                                circularEdges.Add(ReadCircularEdgePlacement(curve, circle, length, edgeParameters));
                            }
                        }
                        else
                        {
                            dynamic dynamicCurve = curve;
                            try { if (dynamicCurve.IsEllipse()) type = "E"; } catch { }
                            try { if (dynamicCurve.IsSpline()) type = "S"; } catch { }
                        }
                    }
                }
                catch { }
                edges.Add(type + Quantize(length, LengthScale) + ":" + Quantize(radius, LengthScale));
            }

            foreach (object vertexObject in ToObjectArray(body.GetVertices()))
            {
                Vertex vertex = vertexObject as Vertex;
                if (vertex == null)
                    continue;
                double[] point = null;
                try { point = vertex.GetPoint() as double[]; } catch { }
                if (point != null && point.Length >= 3)
                    vertices.Add(new[] { point[0], point[1], point[2] });
            }

            faces.Sort(StringComparer.Ordinal);
            edges.Sort(StringComparer.Ordinal);
            List<long> distances = BuildInvariantDistances(vertices, isCancellationRequested);
            string box = BuildBoxToken(body);
            return "B:" + box
                + "|F:" + faces.Count + ":" + string.Join(",", faces)
                + "|E:" + edges.Count + ":" + string.Join(",", edges)
                + "|V:" + vertices.Count + ":" + string.Join(",", distances)
                + "|CP:" + BuildCircularPlacementToken(vertices, circularEdges, LengthScale, isCancellationRequested);
        }

        private static string CreateCandidateBodyToken(
            Body2 body,
            Func<bool> isCancellationRequested)
        {
            List<long> faceAreas = new List<long>();
            List<string> edges = new List<string>();
            List<double[]> vertices = ReadVertices(body);
            List<CircularEdgePlacement> circularEdges = new List<CircularEdgePlacement>();

            foreach (object faceObject in ToObjectArray(body.GetFaces()))
            {
                ThrowIfCanceled(isCancellationRequested);
                Face2 face = faceObject as Face2;
                if (face == null)
                    continue;
                try { faceAreas.Add(Quantize(face.GetArea(), CandidateAreaScale)); }
                catch { faceAreas.Add(0); }
            }

            foreach (object edgeObject in ToObjectArray(body.GetEdges()))
            {
                ThrowIfCanceled(isCancellationRequested);
                Edge edge = edgeObject as Edge;
                if (edge == null)
                    continue;
                double length = 0;
                double radius = 0;
                string type = "U";
                CurveParamData edgeParameters = null;
                try
                {
                    Curve curve = edge.GetCurve() as Curve;
                    if (curve != null)
                    {
                        try
                        {
                            edgeParameters = edge.GetCurveParams3();
                            if (edgeParameters != null)
                                length = curve.GetLength3(edgeParameters.UMinValue, edgeParameters.UMaxValue);
                        }
                        catch { }
                        if (curve.IsLine()) type = "L";
                        else if (curve.IsCircle())
                        {
                            type = "C";
                            double[] circle = curve.CircleParams as double[];
                            if (circle != null && circle.Length > 6)
                            {
                                radius = circle[6];
                                circularEdges.Add(ReadCircularEdgePlacement(curve, circle, length, edgeParameters));
                            }
                        }
                    }
                }
                catch { }
                edges.Add(type
                    + Quantize(length, CandidateLengthScale)
                    + ":" + Quantize(radius, CandidateLengthScale));
            }

            faceAreas.Sort();
            edges.Sort(StringComparer.Ordinal);
            List<long> distances = BuildInvariantDistances(
                vertices,
                isCancellationRequested,
                CandidateLengthScale);
            // Khong dua axis-aligned body box vao token ung vien. Body box thay doi
            // khi cung mot body duoc xay theo truc/huong khac, du hinh hoc trung nhau.
            return "F:" + faceAreas.Count + ":" + string.Join(",", faceAreas)
                + "|E:" + edges.Count + ":" + string.Join(",", edges)
                + "|V:" + vertices.Count + ":" + string.Join(",", distances)
                + "|CP:" + BuildCircularPlacementToken(vertices, circularEdges, CandidateLengthScale, isCancellationRequested);
        }

        internal sealed class CircularEdgePlacement
        {
            internal double[] Center;
            internal double[] Axis;
            internal double Radius;
            internal double Length;
            internal double[] ArcMidpoint;
        }

        private static CircularEdgePlacement ReadCircularEdgePlacement(
            Curve curve, double[] circle, double length, CurveParamData parameters)
        {
            CircularEdgePlacement placement = new CircularEdgePlacement
            {
                Center = new[] { circle[0], circle[1], circle[2] },
                Axis = new[] { circle[3], circle[4], circle[5] },
                Radius = circle[6],
                Length = length
            };
            // A full circle has an arbitrary seam. Use its center and plane;
            // only a trimmed arc has a geometrically meaningful midpoint.
            if (parameters != null && length > 0
                && Math.Abs(length - 2.0 * Math.PI * placement.Radius) > 1e-8)
            {
                double[] point = curve.Evaluate2(
                    (parameters.UMinValue + parameters.UMaxValue) * 0.5, 0) as double[];
                if (point != null && point.Length >= 3)
                    placement.ArcMidpoint = new[] { point[0], point[1], point[2] };
            }
            return placement;
        }

        internal static string BuildCircularPlacementToken(
            List<double[]> vertices, List<CircularEdgePlacement> circularEdges,
            double scale, Func<bool> isCancellationRequested)
        {
            if (circularEdges.Count == 0)
                return "NONE";
            // Closed circular edges can have no vertices. Radius/length and
            // outer-vertex distances alone lose the positions of those holes.
            List<double[]> points = DistinctPoints(vertices
                .Concat(circularEdges.Select(edge => edge.Center))
                .Concat(circularEdges.Where(edge => edge.ArcMidpoint != null)
                    .Select(edge => edge.ArcMidpoint)), 1e-9);
            List<string> tokens = new List<string>();
            foreach (CircularEdgePlacement edge in circularEdges)
            {
                ThrowIfCanceled(isCancellationRequested);
                double axisLength = Math.Sqrt(edge.Axis.Sum(value => value * value));
                if (axisLength <= 1e-12)
                    throw new InvalidOperationException("Khong doc duoc truc canh tron de so sanh.");
                List<string> positions = points.Select(point =>
                {
                    double planeDistance = Math.Abs(
                        (point[0] - edge.Center[0]) * edge.Axis[0]
                        + (point[1] - edge.Center[1]) * edge.Axis[1]
                        + (point[2] - edge.Center[2]) * edge.Axis[2]) / axisLength;
                    return Quantize(Distance(point, edge.Center), scale)
                        + ":" + Quantize(planeDistance, scale);
                }).OrderBy(value => value, StringComparer.Ordinal).ToList();
                tokens.Add("R" + Quantize(edge.Radius, scale)
                    + "|L" + Quantize(edge.Length, scale)
                    + "|D" + string.Join(",", positions));
            }
            tokens.Sort(StringComparer.Ordinal);
            return Hash(string.Join(";", tokens));
        }

        private static List<double[]> ReadVertices(Body2 body)
        {
            List<double[]> points = new List<double[]>();
            if (body == null)
                return points;
            foreach (object vertexObject in ToObjectArray(body.GetVertices()))
            {
                Vertex vertex = vertexObject as Vertex;
                if (vertex == null)
                    continue;
                double[] point = null;
                try { point = vertex.GetPoint() as double[]; } catch { }
                if (point != null && point.Length >= 3)
                    points.Add(new[] { point[0], point[1], point[2] });
            }
            return points;
        }

        private static string CreateBodyChirality(
            List<double[]> points,
            Func<bool> isCancellationRequested)
        {
            if (points == null || points.Count < 4)
                return "PLANAR";

            List<Tuple<string, double[]>> labeled = new List<Tuple<string, double[]>>();
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (double[] point in points)
            {
                ThrowIfCanceled(isCancellationRequested);
                List<long> distances = points
                    .Where(other => !ReferenceEquals(other, point))
                    .Select(other => Quantize(Distance(point, other), 100000.0))
                    .OrderBy(value => value)
                    .ToList();
                string label = string.Join(",", distances);
                labeled.Add(Tuple.Create(label, point));
                counts[label] = counts.TryGetValue(label, out int current) ? current + 1 : 1;
            }

            List<Tuple<string, double[]>> unique = labeled
                .Where(item => counts[item.Item1] == 1)
                .OrderBy(item => item.Item1, StringComparer.Ordinal)
                .Take(24)
                .ToList();
            if (unique.Count < 4)
                return "AMBIG";

            for (int a = 0; a < unique.Count - 3; a++)
                for (int b = a + 1; b < unique.Count - 2; b++)
                    for (int c = b + 1; c < unique.Count - 1; c++)
                        for (int d = c + 1; d < unique.Count; d++)
                        {
                            ThrowIfCanceled(isCancellationRequested);
                            double volume6 = SignedVolume6(
                                unique[a].Item2,
                                unique[b].Item2,
                                unique[c].Item2,
                                unique[d].Item2);
                            if (Math.Abs(volume6) > 1e-15)
                                return volume6 > 0 ? "POS" : "NEG";
                        }
            return "PLANAR";
        }

        private static double SignedVolume6(double[] a, double[] b, double[] c, double[] d)
        {
            double abx = b[0] - a[0];
            double aby = b[1] - a[1];
            double abz = b[2] - a[2];
            double acx = c[0] - a[0];
            double acy = c[1] - a[1];
            double acz = c[2] - a[2];
            double adx = d[0] - a[0];
            double ady = d[1] - a[1];
            double adz = d[2] - a[2];
            return abx * (acy * adz - acz * ady)
                - aby * (acx * adz - acz * adx)
                + abz * (acx * ady - acy * adx);
        }

        private static List<long> BuildInvariantDistances(
            List<double[]> vertices,
            Func<bool> isCancellationRequested)
        {
            return BuildInvariantDistances(vertices, isCancellationRequested, LengthScale);
        }

        private static List<long> BuildInvariantDistances(
            List<double[]> vertices,
            Func<bool> isCancellationRequested,
            double scale)
        {
            List<long> values = new List<long>();
            if (vertices.Count <= 350)
            {
                for (int i = 0; i < vertices.Count; i++)
                {
                    ThrowIfCanceled(isCancellationRequested);
                    for (int j = i + 1; j < vertices.Count; j++)
                        values.Add(Quantize(Distance(vertices[i], vertices[j]), scale));
                }
            }
            else
            {
                double[] center = new double[3];
                foreach (double[] point in vertices)
                {
                    center[0] += point[0];
                    center[1] += point[1];
                    center[2] += point[2];
                }
                center[0] /= vertices.Count;
                center[1] /= vertices.Count;
                center[2] /= vertices.Count;
                foreach (double[] point in vertices)
                    values.Add(Quantize(Distance(point, center), scale));
            }
            values.Sort();
            return values;
        }

        private static string BuildBoxToken(Body2 body)
        {
            return BuildBoxToken(body, LengthScale);
        }

        private static string BuildBoxToken(Body2 body, double scale)
        {
            try
            {
                dynamic dynamicBody = body;
                object value = dynamicBody.GetBodyBox();
                double[] box = value as double[];
                if (box == null && value is Array)
                {
                    Array array = (Array)value;
                    box = new double[array.Length];
                    for (int i = 0; i < array.Length; i++)
                        box[i] = Convert.ToDouble(array.GetValue(i), CultureInfo.InvariantCulture);
                }
                if (box == null || box.Length < 6)
                    return "";
                long[] dimensions =
                {
                    Quantize(Math.Abs(box[3] - box[0]), scale),
                    Quantize(Math.Abs(box[4] - box[1]), scale),
                    Quantize(Math.Abs(box[5] - box[2]), scale)
                };
                Array.Sort(dimensions);
                return string.Join(",", dimensions);
            }
            catch
            {
                return "";
            }
        }

        private static long Quantize(double value, double scale)
        {
            return (long)Math.Round(value * scale, MidpointRounding.AwayFromZero);
        }

        private static double Distance(double[] a, double[] b)
        {
            double dx = a[0] - b[0];
            double dy = a[1] - b[1];
            double dz = a[2] - b[2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static string Hash(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                StringBuilder builder = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash)
                    builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        private static void ThrowIfCanceled(Func<bool> callback)
        {
            if (callback != null && callback())
                throw new OperationCanceledException();
        }

        private static object[] ToObjectArray(object value)
        {
            if (value == null)
                return new object[0];
            object[] objects = value as object[];
            if (objects != null)
                return objects;
            Array array = value as Array;
            if (array == null)
                return new object[0];
            object[] result = new object[array.Length];
            for (int i = 0; i < array.Length; i++)
                result[i] = array.GetValue(i);
            return result;
        }
    }

    // Exact single-solid matching uses the SOLIDWORKS kernel. Edge registration
    // verifies toleranced differences on the supported analytical surfaces.
    internal enum SamePartShapeMatch { None, Direct, Reflected }

    internal sealed class SamePartGeometrySnapshot
    {
        internal readonly List<SamePartGeometryEdge> Edges = new List<SamePartGeometryEdge>();
        internal readonly List<SamePartGeometryFace> Faces = new List<SamePartGeometryFace>();
        internal readonly List<double[]> Anchors = new List<double[]>();
        internal int BodyCount;
        internal string InvalidReason = "";
        internal Body2 NativeBody;
        internal double NativeVolumeMm3;
        internal bool CanCompare => NativeBody != null || (BodyCount > 0 && InvalidReason.Length == 0);

        internal void ReleaseNativeBody()
        {
            SamePartGeometryVerifier.ReleaseTemporary(NativeBody);
            NativeBody = null;
        }
    }

    internal sealed class SamePartGeometryFace
    {
        internal string Type;
        internal double AreaMm2;
    }

    internal sealed class SamePartGeometryEdge
    {
        internal string Kind;
        internal double LengthMm;
        internal bool FullCircle;
        internal double RadiusMm;
        internal double[] Center;
        internal double[] Axis;
        internal readonly List<double[]> Samples = new List<double[]>();
    }

    internal static class SamePartGeometryVerifier
    {
        private const double MmPerMeter = 1000.0;
        private const int MaxEdges = 5000;
        private const int MaxAnchors = 350;
        private const int MaxRegistrations = 3000;
        private const double Tiny = 1e-9;

        internal static SamePartGeometrySnapshot Capture(ModelDoc2 model)
        {
            SamePartGeometrySnapshot snapshot = new SamePartGeometrySnapshot();
            PartDoc part = model as PartDoc;
            if (part == null)
            {
                snapshot.InvalidReason = "Not a part document";
                return snapshot;
            }

            return CaptureBodies(AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false)));
        }

        internal static SamePartGeometrySnapshot CaptureBodies(object[] bodies)
        {
            var snapshot = new SamePartGeometrySnapshot();
            snapshot.BodyCount = bodies.Length;
            if (bodies.Length == 0)
            {
                snapshot.InvalidReason = "No solid body in active configuration";
                return snapshot;
            }

            if (bodies.Length == 1 && bodies[0] is Body2 solid)
                CaptureNativeBody(snapshot, solid);

            try
            {
                foreach (object bodyValue in bodies)
                {
                    Body2 body = bodyValue as Body2;
                    if (body == null)
                        throw new InvalidOperationException("Non-Body2 solid");

                    foreach (object value in AsArray(body.GetFaces()))
                    {
                        Face2 face = value as Face2;
                        if (face == null)
                            throw new InvalidOperationException("Cannot read B-Rep face");
                        Surface surface = face.GetSurface() as Surface;
                        if (surface == null)
                            throw new InvalidOperationException("Cannot read B-Rep surface");
                        string type = surface.IsPlane() ? "P" :
                            surface.IsCylinder() ? "C" :
                            surface.IsCone() ? "N" :
                            surface.IsSphere() ? "S" :
                            surface.IsTorus() ? "T" : "U";
                        if (type == "U")
                            throw new InvalidOperationException("Unsupported curved B-Rep face; manual review");
                        snapshot.Faces.Add(new SamePartGeometryFace
                        {
                            Type = type,
                            AreaMm2 = face.GetArea() * 1000000.0
                        });
                    }

                    foreach (object value in AsArray(body.GetEdges()))
                    {
                        Edge edge = value as Edge;
                        if (edge == null)
                            throw new InvalidOperationException("Cannot read B-Rep edge");
                        Curve curve = edge.GetCurve() as Curve;
                        CurveParamData range = edge.GetCurveParams3();
                        if (curve == null || range == null)
                            throw new InvalidOperationException("Missing edge curve/parameter range");

                        double lengthMm = curve.GetLength3(range.UMinValue, range.UMaxValue) * MmPerMeter;
                        if (double.IsNaN(lengthMm) || double.IsInfinity(lengthMm) || lengthMm < 0)
                            throw new InvalidOperationException("Invalid edge length");
                        if (!curve.IsLine() && !curve.IsCircle())
                            throw new InvalidOperationException("Unsupported spline/elliptic B-Rep edge; manual review");
                        SamePartGeometryEdge e = new SamePartGeometryEdge
                        {
                            Kind = curve.IsLine() ? "LINE" : (curve.IsCircle() ? "CIRCLE" : "OTHER"),
                            LengthMm = lengthMm
                        };
                        if (e.Kind == "CIRCLE")
                        {
                            double[] circle = curve.CircleParams as double[];
                            if (circle == null || circle.Length < 7)
                                throw new InvalidOperationException("Missing circular-edge parameters");
                            e.Center = ToMm(new[] { circle[0], circle[1], circle[2] });
                            e.Axis = Unit(new[] { circle[3], circle[4], circle[5] });
                            e.RadiusMm = Math.Abs(circle[6]) * MmPerMeter;
                            if (e.RadiusMm <= Tiny || e.Axis == null)
                                throw new InvalidOperationException("Invalid circle radius/axis");
                            e.FullCircle = Math.Abs(lengthMm - 2.0 * Math.PI * e.RadiusMm) <= 0.02;
                            AddUnique(snapshot.Anchors, e.Center);
                        }

                        int sampleCount = e.Kind == "LINE" ? 2 :
                            Math.Min(65, Math.Max(9, (int)Math.Ceiling(lengthMm / 2.0) + 1));
                        // A full circle has an arbitrary seam: its geometric verification
                        // uses center, radius and normal rather than comparing seam samples.
                        if (e.FullCircle)
                            sampleCount = 4;
                        for (int i = 0; i < sampleCount; i++)
                        {
                            double t = (double)i / (sampleCount - 1);
                            double parameter = range.UMinValue + (range.UMaxValue - range.UMinValue) * t;
                            double[] evaluated = curve.Evaluate2(parameter, 0) as double[];
                            if (evaluated == null || evaluated.Length < 3)
                                throw new InvalidOperationException("Cannot evaluate B-Rep edge");
                            double[] point = ToMm(evaluated);
                            e.Samples.Add(point);
                        }
                        if (!e.FullCircle)
                        {
                            AddUnique(snapshot.Anchors, e.Samples[0]);
                            AddUnique(snapshot.Anchors, e.Samples[e.Samples.Count - 1]);
                            if (e.Kind != "LINE")
                                AddUnique(snapshot.Anchors, e.Samples[e.Samples.Count / 2]);
                        }
                        snapshot.Edges.Add(e);
                        if (snapshot.Edges.Count > MaxEdges)
                            throw new InvalidOperationException("B-Rep too complex: edges > " + MaxEdges);
                    }
                }

                if (snapshot.Edges.Count == 0 || snapshot.Faces.Count == 0)
                    throw new InvalidOperationException("Empty B-Rep");
                if (snapshot.Anchors.Count < 3)
                {
                    // Single circular solids may have few distinct seam-independent anchors.
                    // Conservatively do not classify them as SAME without extra proof.
                    throw new InvalidOperationException("Insufficient rotation-independent anchors");
                }
                if (snapshot.Anchors.Count > MaxAnchors)
                    throw new InvalidOperationException("B-Rep too complex: anchors > " + MaxAnchors);
            }
            catch (Exception ex)
            {
                snapshot.InvalidReason = ex.GetType().Name + ": " + ex.Message;
            }
            return snapshot;
        }

        private static void CaptureNativeBody(SamePartGeometrySnapshot snapshot, Body2 solid)
        {
            try
            {
                var mass = solid.GetMassProperties(1.0) as double[];
                if (mass == null || mass.Length < 4) return;
                double volume = Math.Abs(mass[3]) * 1e9;
                if (double.IsNaN(volume) || double.IsInfinity(volume) || volume <= 0) return;
                snapshot.NativeBody = solid.Copy() as Body2;
                snapshot.NativeVolumeMm3 = volume;
            }
            catch (COMException) { }
        }

        internal static SamePartShapeMatch MatchNative(SamePartGeometrySnapshot a, SamePartGeometrySnapshot b, MathUtility math)
        {
            if (a?.NativeBody == null || b?.NativeBody == null) return SamePartShapeMatch.None;
            // Volume only rejects candidates. The two body cuts verify a match.
            double volumeLimit = Math.Max(0.05, Math.Max(a.NativeVolumeMm3, b.NativeVolumeMm3) * 1e-5);
            if (Math.Abs(a.NativeVolumeMm3 - b.NativeVolumeMm3) > volumeLimit)
                return SamePartShapeMatch.None;

            SamePartShapeMatch match = VerifyCoincidence(a.NativeBody, b.NativeBody);
            if (match != SamePartShapeMatch.None || math == null) return match;

            Body2 reflected = null;
            MathTransform reflection = null;
            try
            {
                reflection = math.CreateTransform(new double[] { -1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }) as MathTransform;
                if (RigidOrientation(reflection) != SamePartShapeMatch.Reflected) return SamePartShapeMatch.None;
                reflected = b.NativeBody.Copy() as Body2;
                if (reflected == null || !reflected.ApplyTransform(reflection)) return SamePartShapeMatch.None;
                match = VerifyCoincidence(a.NativeBody, reflected);
                if (match == SamePartShapeMatch.Direct) return SamePartShapeMatch.Reflected;
                if (match == SamePartShapeMatch.Reflected) return SamePartShapeMatch.Direct;
                return SamePartShapeMatch.None;
            }
            catch (COMException) { return SamePartShapeMatch.None; }
            finally
            {
                ReleaseTemporary(reflected);
                ReleaseTemporary(reflection);
            }
        }

        private static SamePartShapeMatch VerifyCoincidence(Body2 target, Body2 source)
        {
            MathTransform transform = null;
            Body2 aligned = null;
            try
            {
                if (!target.GetCoincidenceTransform2(source, out transform)) return SamePartShapeMatch.None;
                SamePartShapeMatch orientation = RigidOrientation(transform);
                if (orientation == SamePartShapeMatch.None) return orientation;
                aligned = source.Copy() as Body2;
                return aligned != null && aligned.ApplyTransform(transform) &&
                    CutIsEmpty(target, aligned) && CutIsEmpty(aligned, target)
                    ? orientation : SamePartShapeMatch.None;
            }
            catch (COMException) { return SamePartShapeMatch.None; }
            finally
            {
                ReleaseTemporary(aligned);
                ReleaseTemporary(transform);
            }
        }

        private static SamePartShapeMatch RigidOrientation(MathTransform transform)
        {
            double[] m = transform?.ArrayData as double[];
            if (m == null || m.Length < 13 || m.Take(13).Any(x => double.IsNaN(x) || double.IsInfinity(x)))
                return SamePartShapeMatch.None;
            double scaleSquared = m[12] * m[12];
            for (int i = 0; i < 3; i++)
            {
                for (int j = i; j < 3; j++)
                {
                    int a = i * 3;
                    int b = j * 3;
                    double dot = (m[a] * m[b] + m[a + 1] * m[b + 1] + m[a + 2] * m[b + 2]) * scaleSquared;
                    if (Math.Abs(dot - (i == j ? 1 : 0)) > 1e-7) return SamePartShapeMatch.None;
                }
            }
            double determinant = (m[0] * (m[4] * m[8] - m[5] * m[7])
                - m[1] * (m[3] * m[8] - m[5] * m[6])
                + m[2] * (m[3] * m[7] - m[4] * m[6])) * m[12] * scaleSquared;
            if (Math.Abs(Math.Abs(determinant) - 1) > 1e-7) return SamePartShapeMatch.None;
            return determinant > 0 ? SamePartShapeMatch.Direct : SamePartShapeMatch.Reflected;
        }

        private static bool CutIsEmpty(Body2 target, Body2 tool)
        {
            Body2 a = null;
            Body2 b = null;
            object residual = null;
            try
            {
                a = target.Copy() as Body2;
                b = tool.Copy() as Body2;
                if (a == null || b == null) return false;
                residual = a.Operations2((int)swBodyOperationType_e.SWBODYCUT, b, out int error);
                return (error == 0 || error == (int)swBodyOperationError_e.swBodyOperationEmptyBody) &&
                    (residual == null || residual is Array array && array.Length == 0);
            }
            finally
            {
                if (residual is Array bodies)
                {
                    foreach (object body in bodies) ReleaseTemporary(body);
                }
                else
                {
                    ReleaseTemporary(residual);
                }
                ReleaseTemporary(a);
                ReleaseTemporary(b);
            }
        }

        internal static void ReleaseTemporary(object value)
        {
            if (value == null || !Marshal.IsComObject(value)) return;
            try { Marshal.ReleaseComObject(value); }
            catch (InvalidComObjectException) { }
        }

        internal static SamePartGeometrySnapshot CreateReflectedSnapshot(SamePartGeometrySnapshot source)
        {
            if (source == null || !string.IsNullOrEmpty(source.InvalidReason))
                return source;

            SamePartGeometrySnapshot reflected = new SamePartGeometrySnapshot
            {
                BodyCount = source.BodyCount,
                InvalidReason = source.InvalidReason
            };

            foreach (var face in source.Faces)
            {
                reflected.Faces.Add(new SamePartGeometryFace
                {
                    Type = face.Type,
                    AreaMm2 = face.AreaMm2
                });
            }

            foreach (var edge in source.Edges)
            {
                SamePartGeometryEdge re = new SamePartGeometryEdge
                {
                    Kind = edge.Kind,
                    LengthMm = edge.LengthMm,
                    RadiusMm = edge.RadiusMm,
                    FullCircle = edge.FullCircle
                };
                if (edge.Center != null)
                    re.Center = new double[] { -edge.Center[0], edge.Center[1], edge.Center[2] };
                if (edge.Axis != null)
                    re.Axis = new double[] { -edge.Axis[0], edge.Axis[1], edge.Axis[2] };

                foreach (var sample in edge.Samples)
                {
                    re.Samples.Add(new double[] { -sample[0], sample[1], sample[2] });
                }
                reflected.Edges.Add(re);
            }

            foreach (var anchor in source.Anchors)
            {
                reflected.Anchors.Add(new double[] { -anchor[0], anchor[1], anchor[2] });
            }

            return reflected;
        }

        internal static bool TryMatchMirror(
            SamePartGeometrySnapshot a, SamePartGeometrySnapshot b,
            double distanceToleranceMm, out double maxDeviationMm, out string reason)
        {
            maxDeviationMm = 0;
            reason = "";
            if (a == null || b == null || a.InvalidReason.Length != 0 || b.InvalidReason.Length != 0)
            {
                reason = "Geometry extraction failed: " + (a == null ? "null A" : a.InvalidReason)
                    + " / " + (b == null ? "null B" : b.InvalidReason);
                return false;
            }
            SamePartGeometrySnapshot reflectedA = CreateReflectedSnapshot(a);
            return TryMatch(reflectedA, b, distanceToleranceMm, out maxDeviationMm, out reason);
        }

        // Only proper 3-D rotations and translations are permitted, NOT reflections.
        // Each B-Rep edge must match a unique target edge after alignment.
        // Fail closed if geometry, topology or API extraction cannot be verified.
        internal static bool TryMatch(
            SamePartGeometrySnapshot a, SamePartGeometrySnapshot b,
            double distanceToleranceMm, out double maxDeviationMm, out string reason)
        {
            maxDeviationMm = 0;
            reason = "";
            if (a == null || b == null || a.InvalidReason.Length != 0 || b.InvalidReason.Length != 0)
            {
                reason = "Geometry extraction failed: " + (a == null ? "null A" : a.InvalidReason)
                    + " / " + (b == null ? "null B" : b.InvalidReason);
                return false;
            }
            if (a.BodyCount != b.BodyCount)
            {
                reason = "Verified distinct solid-body count";
                return false;
            }
            if (a.Edges.Count != b.Edges.Count || a.Faces.Count != b.Faces.Count ||
                a.Anchors.Count != b.Anchors.Count)
            {
                reason = "B-Rep partition counts differ; shape not disproven";
                return false;
            }
            double tol = Math.Max(0, distanceToleranceMm);
            if (!SameFaceSpectrum(a.Faces, b.Faces, tol))
            {
                reason = "B-Rep face type/area spectrum differs";
                return false;
            }
            if (!SameEdgeSpectrum(a.Edges, b.Edges, tol))
            {
                reason = "B-Rep edge type/length spectrum differs";
                return false;
            }

            List<double[]> pa = a.Anchors;
            List<double[]> pb = b.Anchors;
            double[] centroidA = Centroid(pa);
            double[] centroidB = Centroid(pb);
            int i0 = FarthestFrom(pa, centroidA);
            int i1 = FarthestFrom(pa, pa[i0]);
            int i2 = FarthestFromLine(pa, pa[i0], pa[i1]);
            if (i0 == i1 || i2 == i0 || i2 == i1 ||
                Length(Cross(Sub(pa[i1], pa[i0]), Sub(pa[i2], pa[i0]))) < 1e-5)
            {
                reason = "Degenerate geometry registration anchors";
                return false;
            }
            double d01 = Distance(pa[i0], pa[i1]);
            double d02 = Distance(pa[i0], pa[i2]);
            double d12 = Distance(pa[i1], pa[i2]);
            double r0 = Distance(pa[i0], centroidA);
            double loose = Math.Max(0.02, tol * 3.0);
            int registrations = 0;

            for (int j0 = 0; j0 < pb.Count; j0++)
            {
                if (Math.Abs(Distance(pb[j0], centroidB) - r0) > loose)
                    continue;
                for (int j1 = 0; j1 < pb.Count; j1++)
                {
                    if (j0 == j1 || Math.Abs(Distance(pb[j0], pb[j1]) - d01) > loose)
                        continue;
                    for (int j2 = 0; j2 < pb.Count; j2++)
                    {
                        if (j2 == j0 || j2 == j1 ||
                            Math.Abs(Distance(pb[j0], pb[j2]) - d02) > loose ||
                            Math.Abs(Distance(pb[j1], pb[j2]) - d12) > loose)
                            continue;
                        registrations++;
                        if (registrations > MaxRegistrations)
                        {
                            reason = "Too many ambiguous rigid registrations; manual review";
                            return false;
                        }
                        RigidFrame af = new RigidFrame(pa[i0], pa[i1], pa[i2]);
                        RigidFrame bf = new RigidFrame(pb[j0], pb[j1], pb[j2]);
                        if (!af.Valid || !bf.Valid)
                            continue;
                        double anchorError;
                        if (!MatchAnchors(pa, pb, af, bf, tol, out anchorError))
                            continue;
                        double edgeError;
                        if (!MatchEdges(a.Edges, b.Edges, af, bf, tol, out edgeError))
                            continue;
                        maxDeviationMm = Math.Max(anchorError, edgeError);
                        reason = "Verified rigid B-Rep edge registration";
                        return true;
                    }
                }
            }
            reason = "No rigid transform makes every B-Rep edge/face match within "
                + tol.ToString("F3", CultureInfo.InvariantCulture) + " mm";
            return false;
        }

        private static bool SameFaceSpectrum(List<SamePartGeometryFace> x,
            List<SamePartGeometryFace> y, double tol)
        {
            var a = x.OrderBy(v => v.Type, StringComparer.Ordinal).ThenBy(v => v.AreaMm2).ToList();
            var b = y.OrderBy(v => v.Type, StringComparer.Ordinal).ThenBy(v => v.AreaMm2).ToList();
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Type != b[i].Type ||
                    Math.Abs(a[i].AreaMm2 - b[i].AreaMm2) > Math.Max(0.05, tol * 10))
                    return false;
            }
            return true;
        }

        private static bool SameEdgeSpectrum(List<SamePartGeometryEdge> x,
            List<SamePartGeometryEdge> y, double tol)
        {
            var a = x.OrderBy(v => v.Kind, StringComparer.Ordinal).ThenBy(v => v.LengthMm).ToList();
            var b = y.OrderBy(v => v.Kind, StringComparer.Ordinal).ThenBy(v => v.LengthMm).ToList();
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Kind != b[i].Kind || a[i].FullCircle != b[i].FullCircle ||
                    Math.Abs(a[i].LengthMm - b[i].LengthMm) > tol)
                    return false;
            }
            return true;
        }

        private static bool MatchAnchors(List<double[]> a, List<double[]> b,
            RigidFrame from, RigidFrame to, double tol, out double error)
        {
            error = 0;
            foreach (double[] p in a)
            {
                double d = b.Min(q => Distance(to.MapFrom(from, p), q));
                if (d > tol) return false;
                error = Math.Max(error, d);
            }
            foreach (double[] q in b)
            {
                double d = a.Min(p => Distance(to.MapFrom(from, p), q));
                if (d > tol) return false;
                error = Math.Max(error, d);
            }
            return true;
        }

        private static bool MatchEdges(List<SamePartGeometryEdge> a,
            List<SamePartGeometryEdge> b, RigidFrame from, RigidFrame to,
            double tol, out double error)
        {
            error = 0;
            bool[] used = new bool[b.Count];
            foreach (SamePartGeometryEdge source in a)
            {
                int best = -1;
                double bestError = double.PositiveInfinity;
                for (int i = 0; i < b.Count; i++)
                {
                    if (used[i]) continue;
                    double candidateError;
                    if (MatchEdge(source, b[i], from, to, tol, out candidateError)
                        && candidateError < bestError)
                    {
                        best = i;
                        bestError = candidateError;
                    }
                }
                if (best < 0) return false;
                used[best] = true;
                error = Math.Max(error, bestError);
            }
            return true;
        }

        private static bool MatchEdge(SamePartGeometryEdge a,
            SamePartGeometryEdge b, RigidFrame from, RigidFrame to,
            double tol, out double error)
        {
            error = Math.Abs(a.LengthMm - b.LengthMm);
            if (a.Kind != b.Kind || a.FullCircle != b.FullCircle || error > tol)
                return false;
            if (a.Kind == "CIRCLE")
            {
                double radiusError = Math.Abs(a.RadiusMm - b.RadiusMm);
                if (radiusError > tol)
                    return false;
                double centerError = Distance(to.MapFrom(from, a.Center), b.Center);
                if (centerError > tol) return false;
                // The normal can be reversed depending on B-Rep face traversal.
                double[] mappedNormal = to.MapVectorFrom(from, a.Axis);
                double normalAlignment = Math.Abs(Dot(mappedNormal, b.Axis));
                if (normalAlignment < 0.999999) return false;
                error = Math.Max(error, Math.Max(centerError, radiusError));
                if (a.FullCircle) return true;
            }
            if (a.Samples.Count != b.Samples.Count)
                return false;
            double forwardError = 0, backwardError = 0;
            int count = a.Samples.Count;
            for (int i = 0; i < count; i++)
            {
                double[] p = to.MapFrom(from, a.Samples[i]);
                forwardError = Math.Max(forwardError, Distance(p, b.Samples[i]));
                backwardError = Math.Max(backwardError, Distance(p, b.Samples[count - 1 - i]));
                if (forwardError > tol && backwardError > tol)
                    return false;
            }
            double curveError = Math.Min(forwardError, backwardError);
            if (curveError > tol) return false;
            error = Math.Max(error, curveError);
            return true;
        }

        private sealed class RigidFrame
        {
            private readonly double[] origin, u, v, w;
            internal readonly bool Valid;
            internal RigidFrame(double[] p0, double[] p1, double[] p2)
            {
                origin = p0;
                u = Unit(Sub(p1, p0));
                if (u == null) return;
                double[] normal = Cross(u, Sub(p2, p0));
                w = Unit(normal);
                if (w == null) return;
                v = Unit(Cross(w, u));
                Valid = v != null;
            }
            private double[] Local(double[] p)
            {
                double[] d = Sub(p, origin);
                return new[] { Dot(d, u), Dot(d, v), Dot(d, w) };
            }
            internal double[] MapFrom(RigidFrame source, double[] p)
            {
                double[] s = source.Local(p);
                return new[] {
                    origin[0] + s[0]*u[0] + s[1]*v[0] + s[2]*w[0],
                    origin[1] + s[0]*u[1] + s[1]*v[1] + s[2]*w[1],
                    origin[2] + s[0]*u[2] + s[1]*v[2] + s[2]*w[2]};
            }
            internal double[] MapVectorFrom(RigidFrame source, double[] vector)
            {
                double x = Dot(vector, source.u), y = Dot(vector, source.v), z = Dot(vector, source.w);
                return new[] { x*u[0]+y*v[0]+z*w[0], x*u[1]+y*v[1]+z*w[1],
                    x*u[2]+y*v[2]+z*w[2] };
            }
        }

        private static object[] AsArray(object o)
        {
            if (o == null) return new object[0];
            object[] values = o as object[];
            if (values != null) return values;
            Array a = o as Array;
            if (a == null) return new[] { o };
            return a.Cast<object>().ToArray();
        }
        private static double[] ToMm(double[] p) => new[] { p[0]*MmPerMeter, p[1]*MmPerMeter, p[2]*MmPerMeter };
        private static void AddUnique(List<double[]> points, double[] p)
        {
            if (!points.Any(q => Distance(p, q) < 0.00001)) points.Add(p);
        }
        private static double[] Sub(double[] a, double[] b) => new[] { a[0]-b[0], a[1]-b[1], a[2]-b[2] };
        private static double Dot(double[] a, double[] b) => a[0]*b[0]+a[1]*b[1]+a[2]*b[2];
        private static double[] Cross(double[] a, double[] b) => new[] {
            a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]};
        private static double Length(double[] a) => Math.Sqrt(Dot(a,a));
        private static double[] Unit(double[] a)
        {
            double len=Length(a);
            return len < Tiny ? null : new[] {a[0]/len,a[1]/len,a[2]/len};
        }
        private static double Distance(double[] a,double[] b) => Length(Sub(a,b));
        private static double[] Centroid(List<double[]> ps) => new[] {
            ps.Average(p=>p[0]),ps.Average(p=>p[1]),ps.Average(p=>p[2])};
        private static int FarthestFrom(List<double[]> ps, double[] p)
        {
            int best=0; double value=-1;
            for(int i=0;i<ps.Count;i++) {double d=Distance(ps[i],p);if(d>value){best=i;value=d;}}
            return best;
        }
        private static int FarthestFromLine(List<double[]> ps,double[] p,double[] q)
        {
            double[] axis=Unit(Sub(q,p));
            if(axis==null) return 0;
            int best=0;double value=-1;
            for(int i=0;i<ps.Count;i++)
            {
                double d=Length(Cross(Sub(ps[i],p),axis));
                if(d>value){value=d;best=i;}
            }
            return best;
        }
    }

    internal sealed class SamePartToleranceDialog : Form
    {
        private static SamePartToleranceOptions lastOptions = new SamePartToleranceOptions();

        private readonly NumericUpDown numAreaAbsolute;
        private readonly NumericUpDown numAreaRelative;
        private readonly NumericUpDown numEdgeLength;
        private readonly NumericUpDown numVolumeAbsolute;
        private readonly NumericUpDown numVolumeRelative;
        private readonly NumericUpDown numPrincipalMoment;
        private readonly NumericUpDown numHoleLinear;
        private readonly NumericUpDown numHoleRadius;

        private SamePartToleranceDialog(SamePartToleranceOptions options)
        {
            Font = new Font("Meiryo UI", 9F, FontStyle.Regular, GraphicsUnit.Point, 128);
            Text = "CHECK SAME PART - DUNG SAI";
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(540, 500);

            Panel header = new Panel
            {
                Dock = DockStyle.Top,
                Height = 72,
                BackColor = Color.FromArgb(42, 96, 145)
            };
            Label title = new Label
            {
                AutoSize = false,
                Location = new Point(22, 13),
                Size = new Size(495, 25),
                Font = new Font("Meiryo UI", 12F, FontStyle.Bold, GraphicsUnit.Point, 128),
                ForeColor = Color.White,
                Text = "CHECK SAME PART - NH\u1eACP DUNG SAI"
            };
            Label subtitle = new Label
            {
                AutoSize = false,
                Location = new Point(23, 40),
                Size = new Size(490, 22),
                ForeColor = Color.FromArgb(225, 238, 249),
                Text = "C\u00e1c gi\u00e1 tr\u1ecb n\u00e0y ch\u1ec9 \u00e1p d\u1ee5ng cho l\u1ea7n ki\u1ec3m tra hi\u1ec7n t\u1ea1i."
            };
            header.Controls.Add(title);
            header.Controls.Add(subtitle);
            Controls.Add(header);

            GroupBox group = new GroupBox
            {
                Text = "Dung sai so s\u00e1nh h\u00ecnh h\u1ecdc",
                Font = new Font("Meiryo UI", 9F, FontStyle.Bold, GraphicsUnit.Point, 128),
                Location = new Point(18, 87),
                Size = new Size(504, 342),
                ForeColor = Color.FromArgb(35, 55, 75)
            };
            Controls.Add(group);

            TableLayoutPanel table = new TableLayoutPanel
            {
                Location = new Point(15, 27),
                Size = new Size(474, 300),
                ColumnCount = 3,
                RowCount = 8,
                BackColor = Color.White
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62F));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105F));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64F));
            for (int row = 0; row < 8; row++)
                table.RowStyles.Add(new RowStyle(SizeType.Absolute, 37F));
            group.Controls.Add(table);

            numAreaAbsolute = AddToleranceRow(table, 0,
                "Di\u1ec7n t\u00edch - sai l\u1ec7ch tuy\u1ec7t \u0111\u1ed1i", "mm\u00b2", options.AreaAbsoluteMm2, 3, 1000000M);
            numAreaRelative = AddToleranceRow(table, 1,
                "Di\u1ec7n t\u00edch - sai l\u1ec7ch t\u01b0\u01a1ng \u0111\u1ed1i", "%", options.AreaRelativePercent, 4, 100M);
            numEdgeLength = AddToleranceRow(table, 2,
                "T\u1ed5ng chi\u1ec1u d\u00e0i c\u1ea1nh", "mm", options.EdgeLengthMm, 3, 1000M);
            numVolumeAbsolute = AddToleranceRow(table, 3,
                "Th\u1ec3 t\u00edch - sai l\u1ec7ch tuy\u1ec7t \u0111\u1ed1i", "mm\u00b3", options.VolumeAbsoluteMm3, 3, 100000000M);
            numVolumeRelative = AddToleranceRow(table, 4,
                "Th\u1ec3 t\u00edch - sai l\u1ec7ch t\u01b0\u01a1ng \u0111\u1ed1i", "%", options.VolumeRelativePercent, 4, 100M);
            numPrincipalMoment = AddToleranceRow(table, 5,
                "M\u00f4men ch\u00ednh - sai l\u1ec7ch t\u01b0\u01a1ng \u0111\u1ed1i", "%", options.PrincipalMomentRelativePercent, 4, 100M);
            numHoleLinear = AddToleranceRow(table, 6,
                "V\u1ecb tr\u00ed / chu vi / c\u1ea1nh l\u1ed7", "mm", options.HoleLinearMm, 3, 1000M);
            numHoleRadius = AddToleranceRow(table, 7,
                "B\u00e1n k\u00ednh l\u1ed7", "mm", options.HoleRadiusMm, 3, 1000M);

            Button runButton = new Button
            {
                Text = "CH\u1ea0Y KI\u1ec2M TRA",
                Font = new Font("Meiryo UI", 9F, FontStyle.Bold, GraphicsUnit.Point, 128),
                BackColor = Color.FromArgb(221, 238, 252),
                ForeColor = Color.FromArgb(28, 76, 118),
                FlatStyle = FlatStyle.Flat,
                Location = new Point(288, 447),
                Size = new Size(130, 36),
                DialogResult = DialogResult.None
            };
            runButton.FlatAppearance.BorderColor = Color.FromArgb(72, 126, 176);
            Button cancelButton = new Button
            {
                Text = "H\u1ee6Y",
                Font = new Font("Meiryo UI", 9F, FontStyle.Bold, GraphicsUnit.Point, 128),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(70, 70, 70),
                FlatStyle = FlatStyle.Flat,
                Location = new Point(429, 447),
                Size = new Size(93, 36),
                DialogResult = DialogResult.None
            };
            cancelButton.FlatAppearance.BorderColor = Color.FromArgb(155, 165, 175);
            Controls.Add(runButton);
            Controls.Add(cancelButton);
            AcceptButton = runButton;
            CancelButton = cancelButton;
            runButton.Click += delegate
            {
                Debug.WriteLine("[CHECK SAME PART][TOLERANCE] Run clicked.");
                DialogResult = DialogResult.OK;
                Close();
            };
            cancelButton.Click += delegate
            {
                Debug.WriteLine("[CHECK SAME PART][TOLERANCE] Cancel clicked.");
                DialogResult = DialogResult.Cancel;
                Close();
            };
            Shown += delegate
            {
                Activate();
                numAreaAbsolute.Focus();
                numAreaAbsolute.Select(0, numAreaAbsolute.Text.Length);
            };
        }

        public static bool TryGetOptions(IWin32Window owner, out SamePartToleranceOptions options)
        {
            using (SamePartToleranceDialog dialog = new SamePartToleranceDialog(lastOptions.Clone()))
            {
                Debug.WriteLine("[CHECK SAME PART][TOLERANCE] Dialog opening.");
                DialogResult dialogResult = dialog.ShowDialog();
                Debug.WriteLine("[CHECK SAME PART][TOLERANCE] Dialog closed. Result=" + dialogResult);
                if (dialogResult != DialogResult.OK)
                {
                    options = null;
                    return false;
                }

                options = dialog.ReadOptions();
                lastOptions = options.Clone();
                return true;
            }
        }

        private SamePartToleranceOptions ReadOptions()
        {
            return new SamePartToleranceOptions
            {
                AreaAbsoluteMm2 = (double)numAreaAbsolute.Value,
                AreaRelativePercent = (double)numAreaRelative.Value,
                EdgeLengthMm = (double)numEdgeLength.Value,
                VolumeAbsoluteMm3 = (double)numVolumeAbsolute.Value,
                VolumeRelativePercent = (double)numVolumeRelative.Value,
                PrincipalMomentRelativePercent = (double)numPrincipalMoment.Value,
                HoleLinearMm = (double)numHoleLinear.Value,
                HoleRadiusMm = (double)numHoleRadius.Value
            };
        }

        private static NumericUpDown AddToleranceRow(
            TableLayoutPanel table,
            int row,
            string labelText,
            string unit,
            double value,
            int decimals,
            decimal maximum)
        {
            Label label = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Meiryo UI", 9F, FontStyle.Regular, GraphicsUnit.Point, 128),
                ForeColor = Color.FromArgb(35, 45, 55),
                Text = labelText
            };
            NumericUpDown editor = new NumericUpDown
            {
                Dock = DockStyle.Fill,
                DecimalPlaces = decimals,
                Minimum = 0M,
                Maximum = maximum,
                Increment = decimals >= 4 ? 0.001M : 0.01M,
                ThousandsSeparator = true,
                TextAlign = HorizontalAlignment.Right,
                Font = new Font("Meiryo UI", 9F, FontStyle.Regular, GraphicsUnit.Point, 128),
                Margin = new Padding(3, 6, 3, 5),
                Value = Math.Min(maximum, Math.Max(0M, Convert.ToDecimal(value, CultureInfo.InvariantCulture)))
            };
            Label unitLabel = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Meiryo UI", 9F, FontStyle.Regular, GraphicsUnit.Point, 128),
                ForeColor = Color.FromArgb(90, 100, 110),
                Text = unit
            };
            table.Controls.Add(label, 0, row);
            table.Controls.Add(editor, 1, row);
            table.Controls.Add(unitLabel, 2, row);
            return editor;
        }
    }

    public static class ExcelSamePartExporter
    {
        public static int Export(
            SamePartCheckResult result,
            string outputDirectory,
            out string exportedPath)
        {
            exportedPath = "";
            if (result == null || (result.Groups.Count == 0 && result.Errors.Count == 0))
                return 0;

            dynamic excel = null;
            dynamic workbook = null;
            dynamic sheet = null;
            try
            {
                Type excelType = Type.GetTypeFromProgID("Excel.Application");
                if (excelType == null)
                    return 0;
                excel = Activator.CreateInstance(excelType);
                workbook = excel.Workbooks.Add();
                sheet = workbook.Worksheets[1];
                sheet.Name = "CHECK SAME PART";

                string[] headers =
                {
                    "\u90e8\u54c1\u756a\u53f7", "Nh\u00f3m", "S\u1ed1 chi ti\u1ebft", "V\u1eadt li\u1ec7u", "B\u1ec1 d\u00e0y",
                    "C\u1ea5u h\u00ecnh", "C\u1ea5u h\u00ecnh tr\u1ea3i", "Gi\u00e1 tr\u1ecb kh\u00e1c nhau",
                    "Ghi ch\u00fa", "K\u1ebft qu\u1ea3", "\u0110\u01b0\u1eddng d\u1eabn", "Assembly ch\u1ee9a Part"
                };
                for (int column = 0; column < headers.Length; column++)
                    sheet.Cells[1, column + 1] = headers[column];

                int row = 2;
                foreach (SamePartGroupResult group in result.Groups)
                {
                    sheet.Cells[row, 1] = JoinDistinct(group.Items.Select(item => item.BuhinNo));
                    sheet.Cells[row, 2] = group.GroupNumber;
                    sheet.Cells[row, 3] = group.Items.Count;
                    sheet.Cells[row, 4] = JoinDistinct(group.Items.Select(item => item.Material));
                    sheet.Cells[row, 5] = JoinDistinct(group.Items.Select(item => item.Thickness));
                    sheet.Cells[row, 6] = JoinDistinct(group.Items.Select(item => item.Configuration));
                    sheet.Cells[row, 7] = JoinDistinct(group.Items.Select(item => item.FlatConfiguration));
                    sheet.Cells[row, 8] = FormatDifferenceValues(group);
                    sheet.Cells[row, 9] = FormatNoteForExcel(group);
                    sheet.Cells[row, 10] = FormatStatusForExcel(group.Status);
                    sheet.Cells[row, 11] = string.Join(System.Environment.NewLine,
                        group.Items.Select(item => item.PartPath).Distinct(StringComparer.OrdinalIgnoreCase));
                    sheet.Cells[row, 12] = FormatAssemblyLocations(group.Items);
                    ApplyRowColor(sheet, row, group.Status);
                    row++;
                }

                foreach (SamePartItemResult error in result.Errors)
                {
                    sheet.Cells[row, 1] = error.BuhinNo;
                    sheet.Cells[row, 2] = "-";
                    sheet.Cells[row, 3] = 1;
                    sheet.Cells[row, 4] = error.Material;
                    sheet.Cells[row, 5] = error.Thickness;
                    sheet.Cells[row, 6] = error.Configuration;
                    sheet.Cells[row, 7] = error.FlatConfiguration;
                    sheet.Cells[row, 8] = "";
                    sheet.Cells[row, 9] = FormatErrorForExcel(error.Error);
                    sheet.Cells[row, 10] = "KI\u1ec2M TRA";
                    sheet.Cells[row, 11] = error.PartPath;
                    sheet.Cells[row, 12] = FormatAssemblyLocations(new[] { error });
                    ApplyRowColor(sheet, row, "CHECK");
                    row++;
                }

                dynamic usedRange = sheet.Range[sheet.Cells[1, 1], sheet.Cells[row - 1, headers.Length]];
                usedRange.Font.Name = "Meiryo UI";
                usedRange.Font.Size = 10;
                usedRange.VerticalAlignment = -4160;
                usedRange.Borders.LineStyle = 1;
                sheet.Rows[1].Font.Bold = true;
                sheet.Rows[1].Interior.Color = ColorToExcel(221, 235, 247);
                usedRange.Columns.AutoFit();
                usedRange.Rows.AutoFit();
                sheet.Columns[8].ColumnWidth = Math.Min(65, Math.Max(30, sheet.Columns[8].ColumnWidth));
                sheet.Columns[9].ColumnWidth = Math.Min(48, Math.Max(24, sheet.Columns[9].ColumnWidth));
                sheet.Columns[11].ColumnWidth = Math.Min(60, Math.Max(28, sheet.Columns[11].ColumnWidth));
                sheet.Columns[12].ColumnWidth = Math.Min(60, Math.Max(28, sheet.Columns[12].ColumnWidth));
                sheet.Columns[8].WrapText = true;
                sheet.Columns[9].WrapText = true;
                sheet.Columns[11].WrapText = true;
                sheet.Columns[12].WrapText = true;
                sheet.Application.ActiveWindow.SplitRow = 1;
                sheet.Application.ActiveWindow.FreezePanes = true;

                string targetDirectory = ResolveOutputDirectory(outputDirectory);
                string path = Path.Combine(targetDirectory,
                    "CHECK_SAME_PART_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx");
                workbook.SaveAs(path);
                exportedPath = path;
                Debug.WriteLine("[CHECK SAME PART] Excel saved: " + path);
                excel.Visible = true;
                return row - 2;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CHECK SAME PART] Excel ERROR: " + ex);
                try { if (workbook != null) workbook.Close(false); } catch { }
                try { if (excel != null) excel.Quit(); } catch { }
                MessageBox.Show("Khong xuat duoc Excel CHECK SAME PART:\n" + ex.Message,
                    "CHECK SAME PART", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 0;
            }
            finally
            {
                ReleaseCom(sheet);
                ReleaseCom(workbook);
                ReleaseCom(excel);
            }
        }

        private static string FormatAssemblyLocations(IEnumerable<SamePartItemResult> items)
        {
            if (items == null)
                return "";

            List<string> lines = new List<string>();
            foreach (SamePartItemResult item in items)
            {
                if (item == null || item.AssemblyPaths == null || item.AssemblyPaths.Count == 0)
                    continue;

                string partLabel = (item.BuhinNo ?? "").Trim();
                if (partLabel.Length == 0)
                {
                    try { partLabel = Path.GetFileName(item.PartPath ?? ""); }
                    catch { partLabel = item.PartPath ?? ""; }
                }

                string assemblies = string.Join(" | ", item.AssemblyPaths
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
                if (assemblies.Length > 0)
                    lines.Add((partLabel.Length > 0 ? partLabel + ": " : "") + assemblies);
            }

            return string.Join(System.Environment.NewLine,
                lines.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        private static string ResolveOutputDirectory(string outputDirectory)
        {
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                try
                {
                    string fullPath = Path.GetFullPath(outputDirectory);
                    if (Directory.Exists(fullPath))
                        return fullPath;
                }
                catch
                {
                }
            }

            return System.Environment.GetFolderPath(
                System.Environment.SpecialFolder.DesktopDirectory);
        }

        internal static string FormatNoteForExcel(SamePartGroupResult group)
        {
            string status = group == null ? "" : (group.Status ?? "");
            switch (status)
            {
                case "SAME FULL":
                    return "C\u00e1c chi ti\u1ebft gi\u1ed1ng nhau ho\u00e0n to\u00e0n.";
                case "SAME TOLERANCE":
                    return "C\u00e1c chi ti\u1ebft gi\u1ed1ng nhau trong ph\u1ea1m vi dung sai.";
                case "CHECK MIRROR":
                    return "Bi\u00ean d\u1ea1ng t\u01b0\u01a1ng \u0111\u01b0\u01a1ng nh\u01b0ng c\u00f3 kh\u1ea3 n\u0103ng l\u00e0 chi ti\u1ebft \u0111\u1ed1i x\u1ee9ng.";
                case "SAME GEOMETRY":
                    return "Bi\u00ean d\u1ea1ng gi\u1ed1ng nhau nh\u01b0ng v\u1eadt li\u1ec7u ho\u1eb7c b\u1ec1 d\u00e0y kh\u00e1c nhau.";
                case "SAME FLAT":
                    return "Bi\u00ean d\u1ea1ng tr\u1ea3i gi\u1ed1ng nhau nh\u01b0ng tr\u1ea1ng th\u00e1i g\u1ea5p kh\u00e1c nhau.";
                default:
                    return group == null ? "" : (group.Note ?? "");
            }
        }

        internal static string FormatDifferenceValues(SamePartGroupResult group)
        {
            if (group == null || group.Items == null || group.Items.Count < 2)
                return "";

            string status = group.Status ?? "";
            if (status == "SAME FULL")
                return "";
            if (status == "SAME TOLERANCE")
            {
                SamePartItemResult origin = group.Items[0];
                List<string> verified = new List<string>();
                foreach (SamePartItemResult target in group.Items.Skip(1))
                {
                    double flatError, foldedError;
                    string flatReason, foldedReason;
                    bool f = SamePartGeometryVerifier.TryMatch(origin.FlatGeometry,
                        target.FlatGeometry, group.GeometryToleranceMm,
                        out flatError, out flatReason);
                    bool b = SamePartGeometryVerifier.TryMatch(origin.FoldedGeometry,
                        target.FoldedGeometry, group.GeometryToleranceMm,
                        out foldedError, out foldedReason);
                    verified.Add(origin.BuhinNo + " <> " + target.BuhinNo
                        + ": Flat max=" + flatError.ToString("F4", CultureInfo.InvariantCulture)
                        + " mm; Folded max=" + foldedError.ToString("F4", CultureInfo.InvariantCulture)
                        + " mm; limit=" + group.GeometryToleranceMm.ToString("F3", CultureInfo.InvariantCulture)
                        + " mm; verified=" + (f && b ? "YES" : "NO"));
                }
                return string.Join(System.Environment.NewLine, verified);
            }

            SamePartItemResult reference = group.Items[0];
            List<string> comparisons = new List<string>();
            for (int index = 1; index < group.Items.Count; index++)
            {
                SamePartItemResult candidate = group.Items[index];
                List<string> differences = BuildPairDifferences(reference, candidate, status);
                if (differences.Count == 0)
                    differences.Add(GetFallbackDifference(status));

                comparisons.Add((reference.BuhinNo ?? "?") + " <> "
                    + (candidate.BuhinNo ?? "?") + ": "
                    + string.Join("; ", differences));
            }
            return string.Join(System.Environment.NewLine, comparisons);
        }

        private static List<string> BuildPairDifferences(
            SamePartItemResult first,
            SamePartItemResult second,
            string status)
        {
            List<string> values = new List<string>();
            if (first == null || second == null)
                return values;

            if (!string.Equals(first.MaterialKey ?? "", second.MaterialKey ?? "",
                StringComparison.OrdinalIgnoreCase))
            {
                values.Add("V\u1eadt li\u1ec7u: " + DisplayValue(first.Material)
                    + " <> " + DisplayValue(second.Material));
            }
            if (!string.Equals(first.ThicknessKey ?? "", second.ThicknessKey ?? "",
                StringComparison.OrdinalIgnoreCase))
            {
                values.Add("B\u1ec1 d\u00e0y: " + DisplayValue(first.Thickness)
                    + " <> " + DisplayValue(second.Thickness));
            }

            if (status == "SAME FLAT")
                AddMetricDifferences(values, "Tr\u1ea1ng th\u00e1i g\u1ea5p",
                    first.FoldedBroadMetrics, second.FoldedBroadMetrics);

            if (status == "CHECK MIRROR")
            {
                AddReadableSignatureDifference(values, "D\u1ea5u h\u00ecnh h\u1ecdc",
                    first.FoldedChiralitySignature, second.FoldedChiralitySignature);
                AddReadableSignatureDifference(values, "Feature mirror/derived",
                    first.FeatureMirrorSignature, second.FeatureMirrorSignature);

                if (!string.Equals(first.FoldedOrientationSignature ?? "",
                    second.FoldedOrientationSignature ?? "", StringComparison.Ordinal))
                    values.Add("H\u01b0\u1edbng t\u1ecda \u0111\u1ed9 h\u00ecnh h\u1ecdc kh\u00e1c nhau");
                if (!string.Equals(first.FeatureOperationSignature ?? "",
                    second.FeatureOperationSignature ?? "", StringComparison.Ordinal))
                    values.Add("Chu\u1ed7i feature t\u1ea1o/c\u1eaft kh\u00e1c nhau");
            }

            if (status != "SAME GEOMETRY")
                AddFlatProfileDifferences(values, first.FlatProfileMetrics, second.FlatProfileMetrics);

            return values.Distinct(StringComparer.Ordinal).ToList();
        }

        private static void AddMetricDifferences(
            List<string> values,
            string label,
            BroadGeometryMetrics first,
            BroadGeometryMetrics second)
        {
            if (first == null || second == null)
            {
                values.Add(label + ": thi\u1ebfu d\u1eef li\u1ec7u h\u00ecnh h\u1ecdc");
                return;
            }
            if (first.BodyCount != second.BodyCount)
                values.Add(label + " - s\u1ed1 body: " + first.BodyCount + " <> " + second.BodyCount);
            AddNumberDifference(values, label + " - di\u1ec7n t\u00edch",
                first.AreaMm2, second.AreaMm2, "mm\u00b2");
            AddNumberDifference(values, label + " - t\u1ed5ng chi\u1ec1u d\u00e0i c\u1ea1nh",
                first.EdgeLengthMm, second.EdgeLengthMm, "mm");
            AddNumberDifference(values, label + " - th\u1ec3 t\u00edch",
                first.VolumeMm3, second.VolumeMm3, "mm\u00b3");

            if (first.PrincipalMoments.Count != second.PrincipalMoments.Count)
            {
                values.Add(label + " - s\u1ed1 m\u00f4men ch\u00ednh: "
                    + first.PrincipalMoments.Count + " <> " + second.PrincipalMoments.Count);
            }
            else
            {
                for (int index = 0; index < first.PrincipalMoments.Count; index++)
                {
                    AddNumberDifference(values, label + " - m\u00f4men ch\u00ednh " + (index + 1),
                        first.PrincipalMoments[index], second.PrincipalMoments[index], "");
                }
            }
        }

        private static void AddFlatProfileDifferences(
            List<string> values,
            FlatProfileMetrics first,
            FlatProfileMetrics second)
        {
            if (first == null || second == null)
                return;
            if (first.InnerLoopCount != second.InnerLoopCount)
                values.Add("S\u1ed1 l\u1ed7/bi\u00ean d\u1ea1ng trong: "
                    + first.InnerLoopCount + " <> " + second.InnerLoopCount);
            if (!NumericListsEqual(first.CenterDistancesMm, second.CenterDistancesMm))
                values.Add("Kho\u1ea3ng c\u00e1ch t\u00e2m l\u1ed7: "
                    + FormatNumberList(first.CenterDistancesMm, "mm") + " <> "
                    + FormatNumberList(second.CenterDistancesMm, "mm"));

            List<double> firstPerimeters = first.InnerLoops.Select(loop => loop.PerimeterMm).OrderBy(v => v).ToList();
            List<double> secondPerimeters = second.InnerLoops.Select(loop => loop.PerimeterMm).OrderBy(v => v).ToList();
            if (!NumericListsEqual(firstPerimeters, secondPerimeters))
                values.Add("Chu vi l\u1ed7/bi\u00ean d\u1ea1ng trong: "
                    + FormatNumberList(firstPerimeters, "mm") + " <> "
                    + FormatNumberList(secondPerimeters, "mm"));

            List<double> firstRadii = first.InnerLoops.SelectMany(loop => loop.RadiiMm).OrderBy(v => v).ToList();
            List<double> secondRadii = second.InnerLoops.SelectMany(loop => loop.RadiiMm).OrderBy(v => v).ToList();
            if (!NumericListsEqual(firstRadii, secondRadii))
                values.Add("B\u00e1n k\u00ednh l\u1ed7/bi\u00ean d\u1ea1ng trong: "
                    + FormatNumberList(firstRadii, "mm") + " <> "
                    + FormatNumberList(secondRadii, "mm"));
        }

        private static void AddReadableSignatureDifference(
            List<string> values,
            string label,
            string first,
            string second)
        {
            string a = first ?? "";
            string b = second ?? "";
            if (!string.Equals(a, b, StringComparison.Ordinal))
                values.Add(label + ": " + DisplayValue(a) + " <> " + DisplayValue(b));
        }

        private static void AddNumberDifference(
            List<string> values,
            string label,
            double first,
            double second,
            string unit)
        {
            if (Math.Abs(first - second) <= 1e-9)
                return;
            string suffix = string.IsNullOrEmpty(unit) ? "" : " " + unit;
            values.Add(label + ": " + FormatNumber(first) + suffix
                + " <> " + FormatNumber(second) + suffix);
        }

        private static bool NumericListsEqual(IList<double> first, IList<double> second)
        {
            if (first == null || second == null || first.Count != second.Count)
                return false;
            for (int index = 0; index < first.Count; index++)
            {
                if (Math.Abs(first[index] - second[index]) > 1e-9)
                    return false;
            }
            return true;
        }

        private static string FormatNumberList(IEnumerable<double> values, string unit)
        {
            List<string> numbers = (values ?? Enumerable.Empty<double>())
                .Select(FormatNumber)
                .ToList();
            string suffix = string.IsNullOrEmpty(unit) ? "" : " " + unit;
            return numbers.Count == 0 ? "-" : string.Join(", ", numbers) + suffix;
        }

        private static string FormatNumber(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string DisplayValue(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();
        }

        private static string GetFallbackDifference(string status)
        {
            switch (status ?? "")
            {
                case "CHECK MIRROR":
                    return "Kh\u00e1c d\u1ea5u ho\u1eb7c h\u01b0\u1edbng h\u00ecnh h\u1ecdc; c\u1ea7n ki\u1ec3m tra \u0111\u1ed1i x\u1ee9ng";
                case "SAME FLAT":
                    return "Tr\u1ea1ng th\u00e1i g\u1ea5p kh\u00e1c nhau";
                case "SAME GEOMETRY":
                    return "V\u1eadt li\u1ec7u ho\u1eb7c b\u1ec1 d\u00e0y kh\u00e1c nhau";
                default:
                    return "Ph\u00e1t hi\u1ec7n kh\u00e1c bi\u1ec7t nh\u01b0ng kh\u00f4ng c\u00f3 gi\u00e1 tr\u1ecb s\u1ed1 ph\u00f9 h\u1ee3p";
            }
        }

        private static string FormatStatusForExcel(string status)
        {
            switch (status ?? "")
            {
                case "SAME FULL": return "GI\u1ed0NG NHAU";
                case "SAME TOLERANCE": return "GI\u1ed0NG NHAU (TRONG DUNG SAI)";
                case "CHECK MIRROR": return "KI\u1ec2M TRA \u0110\u1ed0I X\u1ee8NG";
                case "SAME GEOMETRY": return "GI\u1ed0NG BI\u00caN D\u1ea0NG";
                case "SAME FLAT": return "GI\u1ed0NG KHI TR\u1ea2I";
                default: return status ?? "";
            }
        }

        private static string FormatErrorForExcel(string error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return "Kh\u00f4ng th\u1ec3 ki\u1ec3m tra chi ti\u1ebft.";

            string value = error.Trim();
            if (value.IndexOf("SM-FLAT-PATTERN", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Kh\u00f4ng t\u00ecm th\u1ea5y c\u1ea5u h\u00ecnh SM-FLAT-PATTERN.";
            return value;
        }

        private static string JoinDistinct(IEnumerable<string> values)
        {
            return string.Join(", ", values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase));
        }

        private static void ApplyRowColor(dynamic sheet, int row, string status)
        {
            dynamic range = sheet.Range[sheet.Cells[row, 1], sheet.Cells[row, 10]];
            if (status == "SAME FULL")
                range.Interior.Color = ColorToExcel(226, 239, 218);
            else if (status == "CHECK SAME")
                range.Interior.Color = ColorToExcel(255, 235, 156);
            else if ((status ?? "").StartsWith("CHECK", StringComparison.OrdinalIgnoreCase))
                range.Interior.Color = ColorToExcel(255, 199, 206);
            else
                range.Interior.Color = ColorToExcel(255, 235, 156);
            ReleaseCom(range);
        }

        private static int ColorToExcel(int red, int green, int blue)
        {
            return red | (green << 8) | (blue << 16);
        }

        private static void ReleaseCom(object value)
        {
            if (value == null || !Marshal.IsComObject(value))
                return;
            try { Marshal.FinalReleaseComObject(value); } catch { }
        }
    }
    // CHECK SAME PART V2 - report-first.  Insert inside namespace ADDIN.Commands.
    // The report is a snapshot, shared by the on-screen viewer and the optional Excel export.
    internal sealed class SamePartReportV2Row
    {
        public string RowId { get; set; }
        public string Kind { get; set; }
        public string StatusCode { get; set; }
        public string StatusLabel { get; set; }
        public string GroupLabel { get; set; }
        public string PartNumbers { get; set; }
        public int ItemCount { get; set; }
        public string Materials { get; set; }
        public string Thicknesses { get; set; }
        public string Configurations { get; set; }
        public string FlatConfigurations { get; set; }
        public string Details { get; set; }
        public string Paths { get; set; }
        public string AssemblyPaths { get; set; }
        public List<SamePartItemResult> Items { get; set; } = new List<SamePartItemResult>();
        public SamePartGroupResult GroupRef { get; set; }

        public string VerificationStatus { get; set; } = "INCONCLUSIVE";
        public string AppliedToleranceText { get; set; } = "N/A";
        public string ActualDeviationText { get; set; } = "N/A";
        public string FlatCheckStatus { get; set; } = "N/A";
        public string FoldedCheckStatus { get; set; } = "N/A";
        public string MeaningExplanation { get; set; } = "";
        public string ComparisonExplanation { get; set; } = "";
        public string NextStepGuidance { get; set; } = "";
        public string TechnicalDetails { get; set; } = "";
    }

    internal sealed class SamePartReportV2Snapshot
    {
        internal const string ExcludedStatus = "OUT_OF_SCOPE";

        public static string GetFriendlyUnverifiedReason(string error)
        {
            string x = (error ?? "").ToUpperInvariant();
            if (x.Contains("INSUFFICIENT ROTATION-INDEPENDENT ANCHORS") || x.Contains("INSUFFICIENT ANCHORS"))
                return "Bộ so cạnh thiếu điểm hình học ổn định để kiểm tra dung sai cho chi tiết này.";
            if (x.Contains("UNSUPPORTED CURVED B-REP") || x.Contains("SPLINE") || x.Contains("CURVED"))
                return "Bộ so cạnh chưa kiểm được bề mặt cong của chi tiết này.";
            if (x.Contains("KHONG DU DU LIEU HINH HOC"))
                return "Chưa đủ dữ liệu hình học độc lập để hệ thống tự động xác minh kết luận.";
            return "Chưa thể tự động kiểm chứng; cần kiểm tra trực tiếp trên mô hình 3D.";
        }

        public readonly string ReportId = Guid.NewGuid().ToString("N");
        public readonly DateTime CreatedAt = DateTime.Now;
        public readonly List<SamePartReportV2Row> Rows = new List<SamePartReportV2Row>();
        public int CheckedRows { get; private set; }
        public int ProcessedRows { get; private set; }
        public string AssemblyPath { get; private set; }
        public int GroupCount { get { return Rows.Count(x => x.Kind == "GROUP"); } }
        public int GroupMembers { get { return Rows.Where(x => x.Kind == "GROUP").SelectMany(x => x.Items).Distinct().Count(); } }
        public int SameFullCount { get { return Rows.Count(x => x.StatusCode == "SAME FULL"); } }
        public int SameToleranceCount { get { return Rows.Count(x => x.StatusCode == "SAME TOLERANCE"); } }
        public int SameGeometryCount { get { return Rows.Count(x => x.StatusCode == "SAME GEOMETRY"); } }
        public int SameFlatCount { get { return Rows.Count(x => x.StatusCode == "SAME FLAT"); } }
        public int CheckMirrorCount { get { return Rows.Count(x => x.StatusCode == "CHECK MIRROR"); } }
        public int NotVerifiedCount { get { return Rows.Where(x => x.StatusCode == "UNVERIFIED").Sum(x => x.ItemCount); } }
        public int ErrorCount { get { return Rows.Count(x => x.StatusCode == "ERROR"); } }
        public int NoMatchCount { get { return Rows.Count(x => x.StatusCode == "NO_MATCH"); } }
        public int ExcludedCount { get { return Rows.Count(x => x.StatusCode == ExcludedStatus); } }

        public static SamePartReportV2Snapshot From(SamePartCheckResult source)
        {
            if (source == null) throw new ArgumentNullException("source");
            SamePartReportV2Snapshot snapshot = new SamePartReportV2Snapshot();
            snapshot.CheckedRows = source.CheckedCount;
            snapshot.ProcessedRows = source.ProcessedCount;
            snapshot.AssemblyPath = source.AssemblyPath;
            foreach (SamePartGroupResult group in source.Groups)
            {
                if (group == null) continue;
                List<SamePartItemResult> members = group.Items.Where(x => x != null).ToList();
                string code = group.Status ?? "UNVERIFIED";
                SamePartReportV2Row row = CreateRow("GROUP", "G" + group.GroupNumber,
                    code, members, group.Note ?? "", group.GroupNumber, group);
                row.GroupRef = group;
                group.RowId = row.RowId;
                foreach (var item in members)
                {
                    if (!string.IsNullOrEmpty(item.RowId)) continue;
                    item.RowId = row.RowId;
                    item.StatusCode = code;
                }
                snapshot.Rows.Add(row);
            }
            int errorOrdinal = 0;
            foreach (SamePartItemResult issue in source.Errors)
            {
                if (issue == null) continue;
                ++errorOrdinal;
                string code = ClassifyFailure(issue.Error);
                SamePartReportV2Row row = CreateRow("ISSUE", "-", code,
                    new[] { issue }, issue.Error ?? "", errorOrdinal);
                issue.RowId = row.RowId;
                issue.StatusCode = code;
                snapshot.Rows.Add(row);
            }
            int unmatchedOrdinal = 0;
            foreach (SamePartItemResult unmatched in source.UnmatchedItems)
            {
                if (unmatched == null) continue;
                ++unmatchedOrdinal;
                SamePartReportV2Row row = CreateRow("UNMATCHED", "-", "NO_MATCH",
                    new[] { unmatched }, "Chưa tìm thấy nhóm trùng trong lần quét này; chưa chứng minh khác nhau từng cặp.", unmatchedOrdinal);
                unmatched.RowId = row.RowId;
                unmatched.StatusCode = "NO_MATCH";
                snapshot.Rows.Add(row);
            }
            int excludedOrdinal = 0;
            foreach (SamePartItemResult excluded in source.ExcludedItems)
            {
                if (excluded == null) continue;
                SamePartReportV2Row row = CreateRow("EXCLUDED", "-", ExcludedStatus,
                    new[] { excluded }, excluded.Error ?? "", ++excludedOrdinal);
                excluded.RowId = row.RowId;
                excluded.StatusCode = ExcludedStatus;
                snapshot.Rows.Add(row);
            }
            return snapshot;
        }

        public static string ClassifyFailure(string message)
        {
            string x = (message ?? "").ToUpperInvariant();
            // Geometry verification unavailable != file/API failure.
            if (x.Contains("KHONG DU DU LIEU HINH HOC") ||
                x.Contains("INSUFFICIENT ROTATION-INDEPENDENT ANCHORS") ||
                x.Contains("UNSUPPORTED CURVED B-REP") ||
                x.Contains("MANUAL REVIEW") ||
                x.Contains("NO VALID ALIGNMENT") ||
                x.Contains("NOT VERIFIED") ||
                x.Contains("INCONCLUSIVE"))
                return "UNVERIFIED";
            // Unknown exceptions are not silently labelled as geometric differences.
            return "ERROR";
        }

        public static string DisplayStatus(string code)
        {
            switch (code ?? "")
            {
                case "SAME FULL": return "TRÙNG NHAU";
                case "SAME TOLERANCE": return "LỆCH TRONG DUNG SAI";
                case "SAME GEOMETRY": return "TRÙNG HÌNH HỌC 3D";
                case "SAME FLAT": return "TRÙNG PHÔI (FLAT)";
                case "CHECK MIRROR": return "ĐỐI XỨNG GƯƠNG";
                case "UNVERIFIED": return "CHƯA XÁC MINH";
                case "ERROR": return "LỖI ĐỌC / XỬ LÝ";
                case "NO_MATCH": return "CHƯA TÌM THẤY NHÓM TRÙNG";
                case ExcludedStatus: return "BỎ QUA NGOÀI PHẠM VI";
                default: return "CHƯA XÁC MINH";
            }
        }

        private static SamePartReportV2Row CreateRow(string kind, string groupLabel, string status,
            IEnumerable<SamePartItemResult> members, string details, int ordinal, SamePartGroupResult groupRef = null)
        {
            List<SamePartItemResult> list = members.ToList();
            List<string> paths = list.Select(x => status == ExcludedStatus
                    ? (x.PartPath ?? "").Trim() : NormalizePath(x.PartPath))
                .Where(x => x.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var numberCounts = list.GroupBy(item =>
            {
                string id = (item.BuhinNo ?? "").Trim();
                if (id.Length == 0) id = System.IO.Path.GetFileName(item.PartPath ?? "");
                return id.Length == 0 ? "?" : id;
            }, StringComparer.OrdinalIgnoreCase)
                .Select(group => new { Number = group.Key, Count = group.Count() }).ToList();
            string partText = string.Join(", ", numberCounts.Select(x =>
                x.Count > 1 ? x.Number + " x" + x.Count : x.Number));
            string copiesNote = "";
            if (list.Count > 1 && paths.Count > 1 && numberCounts.Any(x => x.Count > 1))
                copiesNote = " [Cùng số BOM xuất hiện ở nhiều đường dẫn; cần đối chiếu nguồn]";
            string devText = "N/A";
            string tolText = "N/A";
            string verStatus = "INCONCLUSIVE";
            string flatStatus = "N/A";
            string foldedStatus = "N/A";
            string meaning = "";
            string comparison = "";
            string nextStep = "";
            string tech = "";

            if (groupRef != null)
            {
                verStatus = groupRef.VerificationStatus ?? "INCONCLUSIVE";
                flatStatus = groupRef.FlatCheckStatus ?? "N/A";
                foldedStatus = groupRef.FoldedCheckStatus ?? "N/A";
                if (groupRef.AppliedToleranceMm.HasValue)
                    tolText = groupRef.AppliedToleranceMm.Value.ToString("F3", CultureInfo.InvariantCulture) + " mm";
                if (groupRef.ActualDeviationMm.HasValue)
                    devText = groupRef.ActualDeviationMm.Value.ToString("F4", CultureInfo.InvariantCulture) + " mm";
                meaning = groupRef.MeaningExplanation ?? "";
                comparison = groupRef.ComparisonExplanation ?? "";
                nextStep = groupRef.NextStepGuidance ?? "";
                tech = groupRef.TechnicalDetails ?? "";
            }
            else if (status == "UNVERIFIED")
            {
                verStatus = "INCONCLUSIVE";
                flatStatus = "INCONCLUSIVE";
                foldedStatus = "INCONCLUSIVE";
                meaning = "Hệ thống chưa đủ dữ liệu hình học để tự động xác minh kết luận cho chi tiết này.";
                comparison = GetFriendlyUnverifiedReason(details);
                nextStep = "Bấm 'Mở Part 3D' để kiểm tra trực tiếp mô hình trên SOLIDWORKS.";
                tech = details;
            }
            else if (status == "NO_MATCH")
            {
                verStatus = "INCONCLUSIVE";
                flatStatus = "N/A";
                foldedStatus = "N/A";
                meaning = "Chi tiết chưa tìm thấy nhóm trùng trong đợt quét hiện tại.";
                comparison = "Chưa tìm thấy nhóm trùng trong lần quét này; chưa chứng minh khác nhau từng cặp đối với mọi chi tiết.";
                nextStep = "Nếu nghi ngờ có chi tiết trùng trong cụm khác, hãy mở rộng phạm vi kiểm tra BOM.";
                tech = "NO_MATCH";
            }
            else if (status == "ERROR")
            {
                verStatus = "INCONCLUSIVE";
                meaning = "Chi tiết gặp lỗi đọc file hoặc gọi API SOLIDWORKS.";
                comparison = details;
                nextStep = "Kiểm tra lại đường dẫn file hoặc quyền truy cập chi tiết.";
                tech = details;
            }
            else if (status == ExcludedStatus)
            {
                verStatus = "N/A";
                meaning = "Bỏ qua khi so sánh trong assembly nguồn.";
                comparison = details;
                tech = details;
            }

            return new SamePartReportV2Row
            {
                RowId = kind + ":" + ordinal + ":" + string.Join("|", paths),
                Kind = kind,
                GroupLabel = groupLabel,
                StatusCode = status,
                StatusLabel = status == "CHECK MIRROR" && groupRef?.VerificationStatus != "VERIFIED_SAME"
                    ? "CẦN KIỂM TRA ĐỐI XỨNG" : DisplayStatus(status),
                PartNumbers = partText,
                ItemCount = list.Count,
                Materials = Join(list.Select(x => x.Material)),
                Thicknesses = Join(list.Select(x => x.Thickness)),
                Configurations = Join(list.Select(x => x.Configuration)),
                FlatConfigurations = Join(list.Select(x => x.FlatConfiguration)),
                Paths = string.Join(System.Environment.NewLine, paths),
                AssemblyPaths = Join(list.SelectMany(x => x.AssemblyPaths)),
                Details = details + copiesNote,
                Items = list,
                GroupRef = groupRef,
                VerificationStatus = verStatus,
                AppliedToleranceText = tolText,
                ActualDeviationText = devText,
                FlatCheckStatus = flatStatus,
                FoldedCheckStatus = foldedStatus,
                MeaningExplanation = meaning,
                ComparisonExplanation = comparison,
                NextStepGuidance = nextStep,
                TechnicalDetails = tech
            };
        }

        private static string Join(IEnumerable<string> items)
        {
            return string.Join(" | ", items.Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        private static string NormalizePath(string source)
        {
            string value = (source ?? "").Trim();
            if (value.Length == 0) return "";
            try { return System.IO.Path.GetFullPath(value); }
            catch { return value; }
        }
    }

    internal static class SamePartReportV2Excel
    {
        // CALL THIS ONLY FROM A USER-INITIATED CLICK EVENT. Never from scan/run/show.
        public static bool SaveWithDialog(SamePartReportV2Snapshot snapshot, IWin32Window owner,
            string preferredDirectory, out string writtenPath)
        {
            writtenPath = "";
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Xuat Excel - CHECK SAME PART";
                dialog.Filter = "Excel Workbook (*.xlsx)|*.xlsx";
                dialog.DefaultExt = "xlsx";
                dialog.AddExtension = true;
                dialog.OverwritePrompt = true;
                dialog.CheckPathExists = true;
                dialog.FileName = "CHECK_SAME_PART_" + snapshot.CreatedAt.ToString("yyyyMMdd_HHmmss") + ".xlsx";
                if (!string.IsNullOrWhiteSpace(preferredDirectory) &&
                    System.IO.Directory.Exists(preferredDirectory))
                    dialog.InitialDirectory = preferredDirectory;
                if (dialog.ShowDialog(owner) != DialogResult.OK)
                    return false;
                writtenPath = dialog.FileName;
            }

            object excelObject = null;
            object bookObject = null;
            object sheetObject = null;
            try
            {
                Type excelType = Type.GetTypeFromProgID("Excel.Application");
                if (excelType == null) throw new InvalidOperationException("Microsoft Excel chua duoc cai dat.");
                excelObject = Activator.CreateInstance(excelType);
                dynamic excel = excelObject;
                excel.DisplayAlerts = false;
                bookObject = excel.Workbooks.Add();
                dynamic workbook = bookObject;
                sheetObject = workbook.Worksheets[1];
                dynamic sheet = sheetObject;
                sheet.Name = "CHECK SAME PART";
                string[] headers = {
                    "Nhóm", "Kết quả", "Trạng thái kiểm chứng", "Số BOM", "Số lượng",
                    "Dung sai (mm)", "Sai lệch đo được (mm)", "Kiểm tra Flat", "Kiểm tra Folded",
                    "Vật liệu", "Bề dày", "Cấu hình", "Flat-Pattern",
                    "Ý nghĩa kết quả", "So sánh chi tiết", "Khuyến nghị xử lý", "Ghi chú / Kỹ thuật",
                    "Đường dẫn Part", "Assembly chứa Part"
                };
                for (int col = 0; col < headers.Length; col++)
                    sheet.Cells[1, col + 1] = headers[col];
                sheet.Columns[4].NumberFormat = "@";
                int rowIndex = 2;
                foreach (SamePartReportV2Row row in snapshot.Rows)
                {
                    sheet.Cells[rowIndex, 1] = row.GroupLabel;
                    sheet.Cells[rowIndex, 2] = row.StatusLabel;
                    sheet.Cells[rowIndex, 3] = row.VerificationStatus;
                    sheet.Cells[rowIndex, 4] = row.PartNumbers;
                    sheet.Cells[rowIndex, 5] = row.ItemCount;
                    sheet.Cells[rowIndex, 6] = row.AppliedToleranceText;
                    sheet.Cells[rowIndex, 7] = row.ActualDeviationText;
                    sheet.Cells[rowIndex, 8] = row.FlatCheckStatus;
                    sheet.Cells[rowIndex, 9] = row.FoldedCheckStatus;
                    sheet.Cells[rowIndex, 10] = row.Materials;
                    sheet.Cells[rowIndex, 11] = row.Thicknesses;
                    sheet.Cells[rowIndex, 12] = row.Configurations;
                    sheet.Cells[rowIndex, 13] = row.FlatConfigurations;
                    sheet.Cells[rowIndex, 14] = row.MeaningExplanation;
                    sheet.Cells[rowIndex, 15] = row.ComparisonExplanation;
                    sheet.Cells[rowIndex, 16] = row.NextStepGuidance;
                    sheet.Cells[rowIndex, 17] = string.IsNullOrWhiteSpace(row.TechnicalDetails) ? row.Details : row.TechnicalDetails;
                    sheet.Cells[rowIndex, 18] = row.Paths;
                    sheet.Cells[rowIndex, 19] = row.AssemblyPaths;
                    rowIndex++;
                }
                dynamic range = sheet.Range[sheet.Cells[1, 1], sheet.Cells[Math.Max(1,rowIndex - 1), headers.Length]];
                range.Font.Name = "Meiryo UI";
                range.Font.Size = 10;
                range.Columns.AutoFit();
                range.VerticalAlignment = -4160;
                sheet.Columns[4].ColumnWidth = Math.Min(40.0, (double)sheet.Columns[4].ColumnWidth);
                sheet.Columns[4].WrapText = true;
                sheet.Rows[1].Font.Bold = true;
                sheet.Columns[9].ColumnWidth = 55;
                sheet.Columns[10].ColumnWidth = 55;
                sheet.Columns[11].ColumnWidth = 55;
                sheet.Columns[9].WrapText = true;
                sheet.Columns[10].WrapText = true;
                sheet.Columns[11].WrapText = true;
                dynamic info = workbook.Worksheets.Add();
                info.Name = "SUMMARY";
                info.Cells[1, 1] = "ReportId"; info.Cells[1, 2] = snapshot.ReportId;
                info.Cells[2, 1] = "CreatedAt"; info.Cells[2, 2] = snapshot.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss");
                info.Cells[3, 1] = "CheckedRows"; info.Cells[3, 2] = snapshot.CheckedRows;
                info.Cells[4, 1] = "ProcessedRows"; info.Cells[4, 2] = snapshot.ProcessedRows;
                info.Cells[5, 1] = "Groups"; info.Cells[5, 2] = snapshot.GroupCount;
                info.Cells[6, 1] = "SameFull"; info.Cells[6, 2] = snapshot.SameFullCount;
                info.Cells[7, 1] = "SameTolerance"; info.Cells[7, 2] = snapshot.SameToleranceCount;
                info.Cells[8, 1] = "SameGeometry"; info.Cells[8, 2] = snapshot.SameGeometryCount;
                info.Cells[9, 1] = "SameFlat"; info.Cells[9, 2] = snapshot.SameFlatCount;
                info.Cells[10, 1] = "CheckMirror"; info.Cells[10, 2] = snapshot.CheckMirrorCount;
                info.Cells[11, 1] = "GroupMembers"; info.Cells[11, 2] = snapshot.GroupMembers;
                info.Cells[12, 1] = "Unverified"; info.Cells[12, 2] = snapshot.NotVerifiedCount;
                info.Cells[13, 1] = "Errors"; info.Cells[13, 2] = snapshot.ErrorCount;
                info.Cells[14, 1] = "NoMatch"; info.Cells[14, 2] = snapshot.NoMatchCount;
                info.Cells[15, 1] = "SourceAssembly"; info.Cells[15, 2] = snapshot.AssemblyPath;
                info.Cells[16, 1] = "OutOfScope"; info.Cells[16, 2] = snapshot.ExcludedCount;
                info.Columns.AutoFit();
                workbook.SaveAs(writtenPath, 51); // 51 = xlOpenXMLWorkbook (.xlsx)
                workbook.Close(false);
                excel.Quit();
                System.Diagnostics.Debug.WriteLine("[CHECK SAME PART][EXCEL_CLICK] report=" + snapshot.ReportId
                    + " rows=" + snapshot.Rows.Count + " path=" + writtenPath);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[CHECK SAME PART][EXCEL_CLICK][ERROR] " + ex);
                try { if (bookObject != null) { dynamic wb = bookObject; wb.Close(false); } } catch { }
                try { if (excelObject != null) { dynamic xl = excelObject; xl.Quit(); } } catch { }
                writtenPath = "";
                MessageBox.Show(owner, "Khong xuat duoc Excel: " + ex.Message,
                    "CHECK SAME PART", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            finally
            {
                // A worksheet COM object must be released before its workbook and application.
                Release(sheetObject);
                Release(bookObject);
                Release(excelObject);
            }
        }
        private static void Release(object com)
        {
            if (com == null) return;
            try { if (System.Runtime.InteropServices.Marshal.IsComObject(com))
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); } catch { }
        }
    }

    // Fallback UI for the repository's older revision. If the local branch already
    // contains the screenshot's rich results form, bind THAT form to the snapshot instead.
    internal sealed class SamePartReportV2Form : Form
    {
        private readonly SamePartReportV2Snapshot snapshot;
        private readonly string preferredDirectory;
        private readonly DataGridView grid;
        private readonly TextBox details;
        private readonly Button exportButton;
        public SamePartReportV2Form(SamePartReportV2Snapshot source, string directory)
        {
            snapshot = source ?? throw new ArgumentNullException("source");
            preferredDirectory = directory;
            Text = "KET QUA CHECK SAME PART - BAO CAO TRUOC, EXCEL THEO YEU CAU";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(850, 520);
            Size = new Size(1100, 700);
            Font = new Font("Meiryo UI", 9F);
            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.RowCount = 4;
            root.ColumnCount = 1;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 57));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
            Controls.Add(root);
            Label summary = new Label();
            summary.Dock = DockStyle.Fill;
            summary.Padding = new Padding(14, 8, 4, 4);
            summary.Font = new Font("Meiryo UI", 10F, FontStyle.Bold);
            summary.Text = "NHOM: " + snapshot.GroupCount
                + "  |  TRUNG 100%: " + snapshot.SameFullCount
                + (snapshot.SameToleranceCount > 0 ? "  |  DUNG SAI: " + snapshot.SameToleranceCount : "")
                + "  |  TRUNG 3D: " + snapshot.SameGeometryCount
                + "  |  TRUNG PHOI: " + snapshot.SameFlatCount
                + "  |  MIRROR: " + snapshot.CheckMirrorCount
                + "  |  CHUA XAC MINH: " + snapshot.NotVerifiedCount
                + "  |  LOI: " + snapshot.ErrorCount
                + "  |  CHƯA TÌM THẤY NHÓM TRÙNG: " + snapshot.NoMatchCount;
            root.Controls.Add(summary, 0, 0);
            grid = new DataGridView();
            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true;
            grid.MultiSelect = false;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.Columns.Add("Group", "Nhom");
            grid.Columns.Add("Result", "Ket qua");
            grid.Columns.Add("BOM", "Bo phan / BOM");
            grid.Columns.Add("Count", "So muc");
            grid.Columns.Add("Material", "Vat lieu");
            grid.Columns.Add("Thickness", "Be day");
            foreach (SamePartReportV2Row row in snapshot.Rows)
            {
                int index = grid.Rows.Add(row.GroupLabel, row.StatusLabel,
                    row.PartNumbers, row.ItemCount, row.Materials, row.Thicknesses);
                grid.Rows[index].Tag = row;
                if (row.StatusCode == "ERROR") grid.Rows[index].DefaultCellStyle.BackColor = Color.MistyRose;
                else if (row.StatusCode == "UNVERIFIED") grid.Rows[index].DefaultCellStyle.BackColor = Color.Moccasin;
                else if (row.StatusCode == "SAME FULL") grid.Rows[index].DefaultCellStyle.BackColor = Color.Honeydew;
                else if (row.StatusCode == "SAME TOLERANCE") grid.Rows[index].DefaultCellStyle.BackColor = Color.Azure;
                else if (row.StatusCode == "SAME FLAT") grid.Rows[index].DefaultCellStyle.BackColor = Color.LemonChiffon;
                else if (row.StatusCode == "CHECK MIRROR") grid.Rows[index].DefaultCellStyle.BackColor = Color.Lavender;
                else if (row.StatusCode == "NO_MATCH") grid.Rows[index].DefaultCellStyle.BackColor = Color.WhiteSmoke;
            }
            root.Controls.Add(grid, 0, 1);
            details = new TextBox();
            details.Dock = DockStyle.Fill;
            details.Multiline = true;
            details.ReadOnly = true;
            details.ScrollBars = ScrollBars.Vertical;
            root.Controls.Add(details, 0, 2);
            grid.SelectionChanged += (sender, args) =>
            {
                if (grid.SelectedRows.Count == 0) return;
                SamePartReportV2Row row = grid.SelectedRows[0].Tag as SamePartReportV2Row;
                if (row == null) return;
                details.Text = "Ket qua: " + row.StatusLabel + System.Environment.NewLine
                    + "Ly do: " + row.Details + System.Environment.NewLine
                    + "Part: " + row.Paths + System.Environment.NewLine
                    + "Assembly: " + row.AssemblyPaths;
            };
            FlowLayoutPanel actions = new FlowLayoutPanel();
            actions.FlowDirection = FlowDirection.RightToLeft;
            actions.Dock = DockStyle.Fill;
            exportButton = new Button();
            exportButton.Text = "Xuat Excel...";
            exportButton.Size = new Size(138, 34);
            exportButton.Click += OnExportClicked;
            Button close = new Button();
            close.Text = "Dong";
            close.Size = new Size(98, 34);
            close.Click += (sender, args) => Close();
            actions.Controls.Add(close);
            actions.Controls.Add(exportButton);
            root.Controls.Add(actions, 0, 3);
        }
        private void OnExportClicked(object sender, EventArgs e)
        {
            exportButton.Enabled = false;
            try
            {
                string path;
                if (SamePartReportV2Excel.SaveWithDialog(snapshot, this, preferredDirectory, out path))
                    MessageBox.Show(this, "Da xuat Excel theo yeu cau:\n" + path,
                        "CHECK SAME PART", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally { exportButton.Enabled = true; }
        }
    }

}
