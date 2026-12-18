using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    internal enum SharedUnitMergeGroupKind
    {
        SeparateDrawings,
        MissingOrOutdatedTableRows
    }

    internal sealed class SharedUnitPartCount
    {
        public string FileName { get; set; } = "";
        public string Configuration { get; set; } = "";
        public int Count { get; set; }
    }

    internal sealed class SharedUnitMergeMember
    {
        public int BomRowIndex { get; set; } = -1;
        public string BomItemNumber { get; set; } = "";
        public string ComponentName { get; set; } = "";
        public string AssemblyPath { get; set; } = "";
        public string DrawingPath { get; set; } = "";
        public string Goban { get; set; } = "";
        public string Weight { get; set; } = "";
        public string BomQuantity { get; set; } = "";
        public string PropertyQuantity { get; set; } = "";
        public string ComponentSignature { get; set; } = "";

        public bool HasOwnDrawing => !string.IsNullOrWhiteSpace(DrawingPath) && File.Exists(DrawingPath);
        public bool HasDrawingPath => !string.IsNullOrWhiteSpace(DrawingPath);

        public string EffectiveQuantity =>
            !string.IsNullOrWhiteSpace(BomQuantity)
                ? BomQuantity.Trim()
                : (PropertyQuantity ?? "").Trim();

        public bool HasQuantityMismatch =>
            !string.IsNullOrWhiteSpace(BomQuantity) &&
            !string.IsNullOrWhiteSpace(PropertyQuantity) &&
            !string.Equals(BomQuantity.Trim(), PropertyQuantity.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class SharedUnitMergeGroup
    {
        public string GroupId { get; set; } = "";
        public string ComponentSignature { get; set; } = "";
        public SharedUnitMergeGroupKind Kind { get; set; }
        public string DefaultBaseDrawingPath { get; set; } = "";
        public string ReasonSummary { get; set; } = "";
        public List<SharedUnitMergeMember> Members { get; } = new List<SharedUnitMergeMember>();
        public List<SharedUnitPartCount> SharedParts { get; } = new List<SharedUnitPartCount>();
    }

    internal sealed class SharedUnitMergeRequest
    {
        public SharedUnitMergeGroup Group { get; set; }
        public string SelectedBaseDrawingPath { get; set; } = "";
    }

    internal sealed class SharedUnitMergeGroupOutcome
    {
        public SharedUnitMergeGroup Group { get; set; }
        public string BaseDrawingPath { get; set; } = "";
        public string BaseComponentName { get; set; } = "";
        public bool TableUpdated { get; set; }
        public bool BaseDrawingSaved { get; set; }
        public bool TableOutsideSheet { get; set; }
        public string AppliedWeightText { get; set; } = "";
        public List<string> MovedBackupFiles { get; } = new List<string>();
        public List<string> UnmovedRedundantFiles { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public string Error { get; set; } = "";

        public bool Succeeded => string.IsNullOrWhiteSpace(Error) && BaseDrawingSaved;
    }

    internal sealed class SharedUnitMergeExecutionSummary
    {
        public List<SharedUnitMergeGroupOutcome> Outcomes { get; } = new List<SharedUnitMergeGroupOutcome>();
        public int SucceededCount => Outcomes.Count(o => o != null && o.Succeeded);
        public int FailedCount => Outcomes.Count(o => o != null && !o.Succeeded);
        public int TotalBackedUpFiles => Outcomes.Sum(o => o != null ? o.MovedBackupFiles.Count : 0);
    }

    internal sealed class DrawingAibanTableRowInput
    {
        public string Goban { get; set; } = "";
        public string WeightText { get; set; } = "";
        public string QuantityText { get; set; } = "";
        public bool IsBaseRow { get; set; }
        public SharedUnitMergeMember SourceMember { get; set; }
    }

    internal sealed class PropertyGobanHint
    {
        public string Goban { get; set; } = "";
        public string QuantityText { get; set; } = "";
        public string SourceDescription { get; set; } = "";
    }

    internal sealed class DrawingAibanTableSnapshot
    {
        public string DrawingPath { get; set; } = "";
        public string SourceWeightText { get; set; } = "";
        public string BaseAssemblyPath { get; set; } = "";
        public string BaseAssemblyGoban { get; set; } = "";
        public List<DrawingAibanTableRowInput> Rows { get; } = new List<DrawingAibanTableRowInput>();
        public List<PropertyGobanHint> PropertySuggestedRows { get; } = new List<PropertyGobanHint>();
    }

    internal sealed class DirectAibanTableEditRequest
    {
        public string TargetDrawingPath { get; set; } = "";
        public string BaseComponentName { get; set; } = "";
        public string BaseGoban { get; set; } = "";
        public bool BackupRedundantDrawings { get; set; } = true;
        public List<DrawingAibanTableRowInput> Rows { get; } = new List<DrawingAibanTableRowInput>();
    }

    internal sealed class DirectAibanTableEditOutcome
    {
        public string TargetDrawingPath { get; set; } = "";
        public bool TableUpdated { get; set; }
        public bool Saved { get; set; }
        public bool TableOutsideSheet { get; set; }
        public string AppliedBaseWeightText { get; set; } = "";
        public List<string> MovedBackupFiles { get; } = new List<string>();
        public List<string> UnmovedRedundantFiles { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public string Error { get; set; } = "";

        public bool Succeeded => string.IsNullOrWhiteSpace(Error) && Saved;
    }

    internal static class SharedUnitDrawingMerger
    {
        private const string UndoTitle = "TAI TOOL - Gom ban ve chung";
        private const string BackupFolderName = "_Backup_DaGom";

        internal static List<SharedUnitPartCount> BuildPartCountSummary(
            IEnumerable<Tuple<string, string>> childPathAndConfigPairs)
        {
            var result = new List<SharedUnitPartCount>();
            if (childPathAndConfigPairs == null)
                return result;

            var aggregated = new Dictionary<string, SharedUnitPartCount>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> pair in childPathAndConfigPairs)
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.Item1))
                    continue;

                string rawPath = pair.Item1.Trim();
                string fileName;
                try
                {
                    fileName = Path.GetFileName(rawPath);
                    if (string.IsNullOrWhiteSpace(fileName))
                        fileName = rawPath;
                }
                catch
                {
                    fileName = rawPath;
                }

                string cfg = (pair.Item2 ?? "").Trim();
                string key = fileName.ToLowerInvariant() + "|" + cfg.ToLowerInvariant();
                SharedUnitPartCount existing;
                if (!aggregated.TryGetValue(key, out existing))
                {
                    existing = new SharedUnitPartCount
                    {
                        FileName = fileName,
                        Configuration = cfg,
                        Count = 0
                    };
                    aggregated[key] = existing;
                }
                existing.Count++;
            }

            result.AddRange(aggregated.Values
                .OrderBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Configuration, StringComparer.OrdinalIgnoreCase));
            return result;
        }

        internal static string StripLeadingFontTags(string text)
        {
            string value = (text ?? "").Trim();
            while (value.StartsWith("<FONT", StringComparison.OrdinalIgnoreCase))
            {
                int tagEnd = value.IndexOf('>');
                if (tagEnd < 0)
                    break;
                value = value.Substring(tagEnd + 1).TrimStart();
            }
            return value.Trim();
        }

        internal static string FormatWeightMatchingTemplate(string rawWeightText, string templateWeightText)
        {
            string template = (templateWeightText ?? "").Trim();
            if (string.IsNullOrWhiteSpace(rawWeightText))
                return template;

            string cleaned = Regex.Replace(rawWeightText.Trim(), @"\(?\s*kg\s*\)?$", "", RegexOptions.IgnoreCase)
                .Replace(",", ".")
                .Trim();
            double numericValue;
            if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out numericValue) ||
                double.IsNaN(numericValue) || double.IsInfinity(numericValue))
            {
                return rawWeightText.Trim();
            }

            if (string.IsNullOrWhiteSpace(template))
                return rawWeightText.Trim();

            Match m = Regex.Match(template, @"^\s*([-+]?\d+(?:\.\d+)?)(.*)$");
            if (!m.Success)
                return rawWeightText.Trim();

            string numPattern = m.Groups[1].Value;
            string suffix = m.Groups[2].Value ?? "";
            int dotIdx = numPattern.IndexOf('.');
            int decimals = dotIdx >= 0 ? (numPattern.Length - dotIdx - 1) : 0;
            double rounded = Math.Round(numericValue, decimals, MidpointRounding.AwayFromZero);
            string fmt = decimals > 0 ? ("0." + new string('0', decimals)) : "0";
            return rounded.ToString(fmt, CultureInfo.InvariantCulture) + suffix;
        }

        internal static string BuildBackupBakPath(
            string sourceDrawingPath,
            Func<string, bool> existsCheck = null,
            DateTime? now = null)
        {
            if (string.IsNullOrWhiteSpace(sourceDrawingPath))
                throw new ArgumentException("Đường dẫn bản vẽ dự phòng trống.", nameof(sourceDrawingPath));

            string fullPath = Path.GetFullPath(sourceDrawingPath.Trim());
            string dir = Path.GetDirectoryName(fullPath) ?? "";
            string fileName = Path.GetFileName(fullPath);
            string backupDir = Path.Combine(dir, BackupFolderName);
            Func<string, bool> exists = existsCheck ?? File.Exists;

            string baseCandidate = Path.Combine(backupDir, fileName + ".bak");
            if (!exists(baseCandidate))
                return baseCandidate;

            string stamp = (now ?? DateTime.Now).ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string stampedCandidate = Path.Combine(backupDir, fileName + "." + stamp + ".bak");
            if (!exists(stampedCandidate))
                return stampedCandidate;

            int counter = 2;
            while (true)
            {
                string numbered = Path.Combine(backupDir, fileName + "." + stamp + "_" + counter.ToString(CultureInfo.InvariantCulture) + ".bak");
                if (!exists(numbered))
                    return numbered;
                counter++;
            }
        }

        internal static string MoveDrawingFileToBackupBak(string sourceDrawingPath)
        {
            if (string.IsNullOrWhiteSpace(sourceDrawingPath))
                throw new ArgumentException("Đường dẫn file bản vẽ trống.", nameof(sourceDrawingPath));

            string fullPath = Path.GetFullPath(sourceDrawingPath.Trim());
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("Không tìm thấy file bản vẽ cần dự phòng.", fullPath);

            string dest = BuildBackupBakPath(fullPath);
            string backupDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(backupDir))
                Directory.CreateDirectory(backupDir);

            File.Move(fullPath, dest);
            return dest;
        }

        internal static void ApplyMergeOutcomeToBatchResult(
            DrawingBatchCheckResult batchResult,
            SharedUnitMergeGroupOutcome outcome)
        {
            if (batchResult == null || outcome == null || !outcome.Succeeded || outcome.Group == null)
                return;

            SharedUnitMergeGroup group = outcome.Group;
            SharedUnitMergeMember baseMember = group.Members.FirstOrDefault(m =>
                m != null && PathsEqualSafe(m.DrawingPath, outcome.BaseDrawingPath));
            string baseComponentName = !string.IsNullOrWhiteSpace(outcome.BaseComponentName)
                ? outcome.BaseComponentName
                : (baseMember != null ? baseMember.ComponentName : Path.GetFileNameWithoutExtension(outcome.BaseDrawingPath ?? ""));

            var orderedGobans = new List<string>();
            foreach (SharedUnitMergeMember m in group.Members)
            {
                if (m != null && !string.IsNullOrWhiteSpace(m.Goban))
                    orderedGobans.Add(m.Goban.Trim());
            }
            string allGobans = string.Join(" / ", orderedGobans);
            string baseDrwFile = Path.GetFileName(outcome.BaseDrawingPath ?? "");

            foreach (SharedUnitMergeMember member in group.Members)
            {
                if (member == null)
                    continue;

                DrawingCheckItemResult item = FindMatchingBatchItem(batchResult.Items, member);
                if (item == null)
                    continue;

                bool isBase = baseMember != null
                    ? ReferenceEquals(member, baseMember)
                    : PathsEqualSafe(item.DrawingPath, outcome.BaseDrawingPath);

                RemoveStaleSharedAuditFields(item.Fields, clearOutsideSheetWarning: !outcome.TableOutsideSheet);

                if (isBase)
                {
                    item.Goban = member.Goban ?? "";
                    item.IsSharedUnitConsumer = false;
                    item.SharedDrawingBaseComponent = "";
                    item.DrawingPath = outcome.BaseDrawingPath;

                    // Remove legacy single-row fields without [Goban] suffix because table now has multi-row entries
                    item.Fields.RemoveAll(f =>
                        f != null &&
                        (string.Equals(f.FieldName, "ASM:合番", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(f.FieldName, "ASM:重量", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(f.FieldName, "ASM:数量", StringComparison.OrdinalIgnoreCase)));

                    UpsertField(item.Fields, new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番一覧",
                        BomValue = allGobans,
                        DrawingValue = allGobans,
                        Source = "ASSEMBLY_SHARED_SUMMARY_TABLE",
                        Status = DrawingBomCheckStatus.OK,
                        Message = "Đã gom bản vẽ chung " + group.Members.Count.ToString(CultureInfo.InvariantCulture) + " UNIT (số lượng theo BOM)."
                    }, insertAtTop: true);

                    foreach (SharedUnitMergeMember gm in group.Members)
                    {
                        if (gm == null || string.IsNullOrWhiteSpace(gm.Goban))
                            continue;
                        string gTag = gm.Goban.Trim();
                        string weightVal = !string.IsNullOrWhiteSpace(gm.Weight) ? gm.Weight : (outcome.AppliedWeightText ?? "");
                        string qtyVal = gm.EffectiveQuantity;

                        UpsertField(item.Fields, new DrawingBomFieldResult
                        {
                            FieldName = "ASM:合番 [" + gTag + "]",
                            BomValue = gTag,
                            DrawingValue = gTag,
                            Source = ReferenceEquals(gm, member) ? "ASSEMBLY_TABLE_PROPERTY" : "SHARED_UNIT_ASSEMBLY",
                            Status = DrawingBomCheckStatus.OK,
                            Message = "Khớp bảng bản vẽ chung."
                        });

                        if (!string.IsNullOrWhiteSpace(weightVal))
                        {
                            UpsertField(item.Fields, new DrawingBomFieldResult
                            {
                                FieldName = "ASM:重量 [" + gTag + "]",
                                BomValue = weightVal,
                                DrawingValue = weightVal,
                                Source = ReferenceEquals(gm, member) ? "ASSEMBLY_TABLE_PROPERTY" : "SHARED_UNIT_ASSEMBLY",
                                Status = DrawingBomCheckStatus.OK,
                                Message = "Khớp bảng bản vẽ chung."
                            });
                        }

                        if (!string.IsNullOrWhiteSpace(qtyVal))
                        {
                            UpsertField(item.Fields, new DrawingBomFieldResult
                            {
                                FieldName = "ASM:数量 [" + gTag + "]",
                                BomValue = qtyVal,
                                DrawingValue = qtyVal,
                                Source = ReferenceEquals(gm, member) ? "ASSEMBLY_TABLE_PROPERTY" : "SHARED_UNIT_ASSEMBLY",
                                Status = DrawingBomCheckStatus.OK,
                                Message = "Khớp bảng bản vẽ chung (theo BOM)."
                            });
                        }
                    }

                    if (outcome.TableOutsideSheet)
                        UpsertField(item.Fields, CreateOutsideSheetWarningField(member.Goban));
                }
                else
                {
                    string oldDrawingPath = item.DrawingPath;
                    item.DrawingPath = outcome.BaseDrawingPath;
                    item.Goban = member.Goban ?? "";
                    item.IsSharedUnitConsumer = true;
                    item.SharedDrawingBaseComponent = baseComponentName;

                    item.Fields.Clear();
                    item.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:共通図",
                        BomValue = baseComponentName + " (chung Component với " + member.ComponentName + ")",
                        DrawingValue = baseDrwFile,
                        Source = "SHARED_UNIT_DRAWING",
                        Status = DrawingBomCheckStatus.OK,
                        Message = "Đã gom dùng chung bản vẽ " + baseDrwFile + " (số lượng theo BOM)."
                    });

                    string gTag = (member.Goban ?? "").Trim();
                    string weightVal = !string.IsNullOrWhiteSpace(member.Weight) ? member.Weight : (outcome.AppliedWeightText ?? "");
                    string qtyVal = member.EffectiveQuantity;

                    item.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番 [" + gTag + "]",
                        BomValue = gTag,
                        DrawingValue = gTag,
                        Source = "SHARED_UNIT_ASSEMBLY",
                        Status = DrawingBomCheckStatus.OK,
                        Message = "Khớp bảng bản vẽ chung " + baseDrwFile + "."
                    });
                    item.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:重量 [" + gTag + "]",
                        BomValue = weightVal,
                        DrawingValue = weightVal,
                        Source = "SHARED_UNIT_ASSEMBLY",
                        Status = DrawingBomCheckStatus.OK,
                        Message = "Khớp bảng bản vẽ chung " + baseDrwFile + "."
                    });
                    item.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:数量 [" + gTag + "]",
                        BomValue = qtyVal,
                        DrawingValue = qtyVal,
                        Source = "SHARED_UNIT_ASSEMBLY",
                        Status = DrawingBomCheckStatus.OK,
                        Message = "Khớp bảng bản vẽ chung " + baseDrwFile + " (theo BOM)."
                    });

                    bool stillUnmoved = outcome.UnmovedRedundantFiles.Any(p => PathsEqualSafe(p, oldDrawingPath));
                    if (stillUnmoved)
                    {
                        item.Fields.Add(new DrawingBomFieldResult
                        {
                            FieldName = "ASM:共通図・FileThua",
                            BomValue = "(Đã gom sang " + baseDrwFile + ")",
                            DrawingValue = Path.GetFileName(oldDrawingPath ?? "") + " (đang mở chưa lưu)",
                            Source = "SHARED_UNIT_DRAWING_AUDIT",
                            Status = DrawingBomCheckStatus.Warning,
                            Message = "File bản vẽ cũ đang mở có thay đổi chưa lưu nên chưa tự động chuyển vào _Backup_DaGom\\. Hãy đóng file cũ rồi tự cất/đổi đuôi."
                        });
                    }
                }

                RecomputeItemStatus(item);
            }

            if (outcome.UnmovedRedundantFiles.Count == 0 && batchResult.SharedMergeGroups != null)
            {
                batchResult.SharedMergeGroups.RemoveAll(g =>
                    g != null &&
                    (ReferenceEquals(g, group) ||
                     (!string.IsNullOrWhiteSpace(group.GroupId) &&
                      string.Equals(g.GroupId, group.GroupId, StringComparison.OrdinalIgnoreCase))));
            }

            batchResult.Message =
                "Đã kiểm tra " + batchResult.ProcessedCount + "/" + batchResult.TotalSelected + " dòng BOM · " +
                batchResult.OkCount + " khớp · " + batchResult.NgCount + " sai lệch · " + batchResult.WarningCount + " cần xem lại";
        }

        internal static SharedUnitMergeExecutionSummary Execute(
            ISldWorks swApp,
            IList<SharedUnitMergeRequest> requests,
            DrawingBatchCheckResult batchResult = null)
        {
            var summary = new SharedUnitMergeExecutionSummary();
            if (swApp == null)
                throw new InvalidOperationException("Chưa kết nối với SOLIDWORKS.");
            if (requests == null || requests.Count == 0)
                return summary;

            ModelDoc2 originalDoc = null;
            string originalTitle = "";
            try
            {
                originalDoc = swApp.ActiveDoc as ModelDoc2;
                if (originalDoc != null)
                    originalTitle = originalDoc.GetTitle() ?? "";
            }
            catch { }

            try
            {
                foreach (SharedUnitMergeRequest req in requests)
                {
                    if (req == null || req.Group == null)
                        continue;

                    SharedUnitMergeGroupOutcome outcome = ExecuteGroupMerge(swApp, req);
                    summary.Outcomes.Add(outcome);
                    if (outcome.Succeeded && batchResult != null)
                        ApplyMergeOutcomeToBatchResult(batchResult, outcome);
                }
            }
            finally
            {
                RestoreActiveDocument(swApp, originalTitle);
            }

            return summary;
        }

        private static SharedUnitMergeGroupOutcome ExecuteGroupMerge(
            ISldWorks swApp,
            SharedUnitMergeRequest request)
        {
            SharedUnitMergeGroup group = request.Group;
            string basePath = !string.IsNullOrWhiteSpace(request.SelectedBaseDrawingPath)
                ? request.SelectedBaseDrawingPath.Trim()
                : (group.DefaultBaseDrawingPath ?? "");

            var outcome = new SharedUnitMergeGroupOutcome
            {
                Group = group,
                BaseDrawingPath = basePath
            };

            if (string.IsNullOrWhiteSpace(basePath) || !File.Exists(basePath))
            {
                outcome.Error = "Không tìm thấy file bản vẽ gốc để gom: " + basePath;
                return outcome;
            }

            string fullBasePath;
            try { fullBasePath = Path.GetFullPath(basePath); }
            catch { fullBasePath = basePath; }
            outcome.BaseDrawingPath = fullBasePath;

            SharedUnitMergeMember baseMember = group.Members.FirstOrDefault(m =>
                m != null && PathsEqualSafe(m.DrawingPath, fullBasePath));
            if (baseMember == null)
            {
                outcome.Error = "Bản vẽ gốc đã chọn không thuộc nhóm Assembly này.";
                return outcome;
            }
            outcome.BaseComponentName = baseMember.ComponentName;

            var orderedMembers = new List<SharedUnitMergeMember> { baseMember };
            orderedMembers.AddRange(group.Members.Where(m => m != null && !ReferenceEquals(m, baseMember)));

            var units = new List<Tuple<string, string>>();
            var seenCodes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (SharedUnitMergeMember m in orderedMembers)
            {
                string code = (m.Goban ?? "").Trim();
                string qty = (m.EffectiveQuantity ?? "").Trim();
                if (string.IsNullOrWhiteSpace(code))
                {
                    outcome.Error = "Assembly '" + m.ComponentName + "' chưa có giá trị 合番.";
                    return outcome;
                }
                if (string.IsNullOrWhiteSpace(qty))
                {
                    outcome.Error = "Assembly '" + m.ComponentName + "' (" + code + ") chưa có số lượng (数量) từ BOM hoặc Property.";
                    return outcome;
                }
                string prevQty;
                if (seenCodes.TryGetValue(code, out prevQty))
                {
                    if (!string.Equals(prevQty, qty, StringComparison.Ordinal))
                    {
                        outcome.Error = "Trùng 合番 '" + code + "' với số lượng khác nhau ('" + prevQty + "' vs '" + qty + "').";
                        return outcome;
                    }
                    continue;
                }
                seenCodes[code] = qty;
                units.Add(Tuple.Create(code, qty));
            }

            ModelDoc2 drawingModel = null;
            bool openedByMerger = false;
            try
            {
                drawingModel = FindOpenDocumentByExactPath(swApp, fullBasePath);
                if (drawingModel == null)
                {
                    int errors = 0, warnings = 0;
                    drawingModel = swApp.OpenDoc6(
                        fullBasePath,
                        (int)swDocumentTypes_e.swDocDRAWING,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                        "",
                        ref errors,
                        ref warnings) as ModelDoc2;
                    if (drawingModel == null)
                    {
                        outcome.Error = "SOLIDWORKS không mở được bản vẽ gốc (mã lỗi " + errors.ToString(CultureInfo.InvariantCulture) + ").";
                        return outcome;
                    }
                    openedByMerger = true;
                }

                if (!PathsEqualSafe(drawingModel.GetPathName(), fullBasePath))
                {
                    outcome.Error = "SOLIDWORKS trả về bản vẽ khác với tệp gốc đã chọn.";
                    return outcome;
                }

                int actErrors = 0;
                swApp.ActivateDoc3(
                    drawingModel.GetTitle(),
                    false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                    ref actErrors);
                drawingModel = swApp.ActiveDoc as ModelDoc2;
                if (drawingModel == null || !PathsEqualSafe(drawingModel.GetPathName(), fullBasePath))
                {
                    outcome.Error = "Không thể kích hoạt bản vẽ gốc trong SOLIDWORKS.";
                    return outcome;
                }

                if (drawingModel.IsOpenedViewOnly())
                {
                    outcome.Error = "Bản vẽ gốc đang mở ở chế độ View Only.";
                    return outcome;
                }
                if (drawingModel.IsOpenedReadOnly() &&
                    (!drawingModel.SetReadOnlyState(false) || drawingModel.IsOpenedReadOnly()))
                {
                    outcome.Error = "Bản vẽ gốc đang Read-Only và không thể mở khóa ghi.";
                    return outcome;
                }

                DrawingDoc drawing = drawingModel as DrawingDoc;
                if (drawing == null)
                {
                    outcome.Error = "Tệp gốc không phải DrawingDoc.";
                    return outcome;
                }

                int headerRow, aibanCol, weightCol, qtyCol;
                ITableAnnotation targetTable = FindTargetAibanTable(drawing, out headerRow, out aibanCol, out weightCol, out qtyCol);

                bool changed;
                string appliedWeight;
                bool tableOutsideSheet;
                SyncAibanTable(
                    drawingModel,
                    drawing,
                    targetTable,
                    headerRow,
                    aibanCol,
                    weightCol,
                    qtyCol,
                    (baseMember.Goban ?? "").Trim(),
                    units,
                    outcome.Warnings,
                    out changed,
                    out appliedWeight,
                    out tableOutsideSheet);

                outcome.TableUpdated = changed;
                outcome.AppliedWeightText = appliedWeight;
                outcome.TableOutsideSheet = tableOutsideSheet;

                bool saved = true;
                if (changed || drawingModel.GetSaveFlag())
                {
                    int saveErrors = 0, saveWarnings = 0;
                    saved = drawingModel.Save3(
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                        ref saveErrors,
                        ref saveWarnings);
                    if (!saved)
                    {
                        outcome.Error = "Không lưu được bản vẽ gốc sau khi sửa bảng (mã lỗi " + saveErrors.ToString(CultureInfo.InvariantCulture) + "). File thừa được giữ nguyên.";
                        return outcome;
                    }
                }
                outcome.BaseDrawingSaved = saved;
            }
            catch (Exception ex)
            {
                outcome.Error = ex.Message;
                return outcome;
            }
            finally
            {
                if (openedByMerger && drawingModel != null)
                {
                    try
                    {
                        // Close only if clean so unsaved edits cannot be silently discarded
                        if (!drawingModel.GetSaveFlag())
                            swApp.QuitDoc(drawingModel.GetTitle());
                    }
                    catch { }
                }
            }

            // Base drawing is saved! Now safely move redundant drawings into _Backup_DaGom\*.SLDDRW.bak
            MoveRedundantDrawingsToBackup(
                swApp,
                orderedMembers.Where(m => m != null && !ReferenceEquals(m, baseMember)).Select(m => m.DrawingPath),
                fullBasePath,
                outcome.MovedBackupFiles,
                outcome.UnmovedRedundantFiles,
                outcome.Warnings);

            return outcome;
        }

        internal static List<PropertyGobanHint> ParseGobanPropertyEntries(string rawGobanProperty)
        {
            var result = new List<PropertyGobanHint>();
            if (string.IsNullOrWhiteSpace(rawGobanProperty))
                return result;

            string normalized = rawGobanProperty.Replace('\u3000', ' ').Trim();
            string[] segments = Regex.Split(normalized, @"\s*(?:\r?\n|,|，|、|;|；|/|／)\s*");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawSeg in segments)
            {
                string seg = (rawSeg ?? "").Trim();
                if (string.IsNullOrWhiteSpace(seg))
                    continue;

                int colonCount = 0;
                for (int i = 0; i < seg.Length; i++)
                {
                    if (seg[i] == ':' || seg[i] == '：')
                        colonCount++;
                }

                if (colonCount == 1)
                {
                    Match m = Regex.Match(
                        seg,
                        @"^(?<goban>.+?)\s*[:：]\s*(?<qty>\d+(?:[\.,]\d+)?)\s*枚?$",
                        RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        string g = (m.Groups["goban"].Value ?? "").Trim();
                        string q = (m.Groups["qty"].Value ?? "").Replace(",", ".").Trim();
                        if (!IsPlaceholderGoban(g) && seen.Add(g))
                        {
                            result.Add(new PropertyGobanHint
                            {
                                Goban = g,
                                QuantityText = q
                            });
                        }
                    }
                    else
                    {
                        // Handle trailing colon without qty, e.g. "R1 :"
                        Match mNoQty = Regex.Match(seg, @"^(?<goban>.+?)\s*[:：]\s*$");
                        if (mNoQty.Success)
                        {
                            string g = (mNoQty.Groups["goban"].Value ?? "").Trim();
                            if (!IsPlaceholderGoban(g) && seen.Add(g))
                            {
                                result.Add(new PropertyGobanHint
                                {
                                    Goban = g,
                                    QuantityText = ""
                                });
                            }
                        }
                    }
                }
                else if (colonCount > 1)
                {
                    MatchCollection matches = Regex.Matches(
                        seg,
                        @"(?<goban>[^\s:：]+)\s*[:：]\s*(?<qty>\d+(?:[\.,]\d+)?)\s*枚?",
                        RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        if (!m.Success) continue;
                        string g = (m.Groups["goban"].Value ?? "").Trim();
                        string q = (m.Groups["qty"].Value ?? "").Replace(",", ".").Trim();
                        if (!IsPlaceholderGoban(g) && seen.Add(g))
                        {
                            result.Add(new PropertyGobanHint
                            {
                                Goban = g,
                                QuantityText = q
                            });
                        }
                    }
                }
                else
                {
                    if (!IsPlaceholderGoban(seg) && seen.Add(seg))
                    {
                        result.Add(new PropertyGobanHint
                        {
                            Goban = seg,
                            QuantityText = ""
                        });
                    }
                }
            }

            return result;
        }

        private static bool IsPlaceholderGoban(string goban)
        {
            if (string.IsNullOrWhiteSpace(goban))
                return true;
            string t = goban.Trim();
            return t == "-" || t == "—" || t == "―" || t == "－" ||
                   string.Equals(t, "なし", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(t, "単品搬入", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class AggregatedPartGobanData
        {
            public string FileName;
            public int InstanceCount;
            public string RawGoban;
            public List<PropertyGobanHint> Entries;
            public Dictionary<string, PropertyGobanHint> ByGoban;
        }

        internal static List<PropertyGobanHint> IntersectChildPartGobanProperties(
            IEnumerable<Tuple<string, int, string>> childPartNameCountAndRawGoban)
        {
            var result = new List<PropertyGobanHint>();
            if (childPartNameCountAndRawGoban == null)
                return result;

            var byFile = new Dictionary<string, Tuple<string, int, string>>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();
            foreach (Tuple<string, int, string> item in childPartNameCountAndRawGoban)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Item1))
                    continue;
                string fileName = item.Item1.Trim();
                int count = item.Item2 > 0 ? item.Item2 : 1;
                string raw = item.Item3 ?? "";

                Tuple<string, int, string> existing;
                if (!byFile.TryGetValue(fileName, out existing))
                {
                    byFile[fileName] = Tuple.Create(fileName, count, raw);
                    orderedKeys.Add(fileName);
                }
                else
                {
                    string mergedRaw = !string.IsNullOrWhiteSpace(existing.Item3) ? existing.Item3 : raw;
                    byFile[fileName] = Tuple.Create(existing.Item1, existing.Item2 + count, mergedRaw);
                }
            }

            var nonEmptyParts = new List<AggregatedPartGobanData>();
            foreach (string key in orderedKeys)
            {
                Tuple<string, int, string> tuple = byFile[key];
                List<PropertyGobanHint> entries = ParseGobanPropertyEntries(tuple.Item3);
                if (entries.Count == 0)
                    continue;

                var map = new Dictionary<string, PropertyGobanHint>(StringComparer.OrdinalIgnoreCase);
                foreach (PropertyGobanHint e in entries)
                {
                    if (!map.ContainsKey(e.Goban))
                        map[e.Goban] = e;
                }

                nonEmptyParts.Add(new AggregatedPartGobanData
                {
                    FileName = tuple.Item1,
                    InstanceCount = tuple.Item2,
                    RawGoban = tuple.Item3,
                    Entries = entries,
                    ByGoban = map
                });
            }

            if (nonEmptyParts.Count == 0)
                return result;

            AggregatedPartGobanData basePart = nonEmptyParts.OrderBy(p => p.Entries.Count).First();
            string srcDesc = nonEmptyParts.Count == 1
                ? ("Property 合番 của " + nonEmptyParts[0].FileName)
                : ("Property 合番 chung của " + nonEmptyParts.Count.ToString(CultureInfo.InvariantCulture) +
                   " Part (" + string.Join(", ", nonEmptyParts.Take(2).Select(p => p.FileName)) +
                   (nonEmptyParts.Count > 2 ? ", ..." : "") + ")");

            foreach (PropertyGobanHint candidate in basePart.Entries)
            {
                bool inAll = nonEmptyParts.All(p => p.ByGoban.ContainsKey(candidate.Goban));
                if (!inAll)
                    continue;

                string chosenQty = ResolveIntersectedUnitQuantity(nonEmptyParts, candidate.Goban);
                result.Add(new PropertyGobanHint
                {
                    Goban = candidate.Goban,
                    QuantityText = chosenQty,
                    SourceDescription = srcDesc
                });
            }

            return result;
        }

        private static string ResolveIntersectedUnitQuantity(
            List<AggregatedPartGobanData> parts,
            string goban)
        {
            // Prefer instanceCount == 1 parts first so per-unit quantity is unambiguous
            foreach (int pass in new[] { 0, 1 })
            {
                foreach (AggregatedPartGobanData part in parts)
                {
                    if (pass == 0 && part.InstanceCount != 1) continue;
                    if (pass == 1 && part.InstanceCount == 1) continue;

                    PropertyGobanHint hint;
                    if (!part.ByGoban.TryGetValue(goban, out hint) || hint == null)
                        continue;

                    string qRaw = (hint.QuantityText ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(qRaw))
                        continue;

                    int intVal;
                    if (int.TryParse(qRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out intVal))
                    {
                        if (part.InstanceCount > 1 && intVal > 0 && (intVal % part.InstanceCount) == 0)
                            return (intVal / part.InstanceCount).ToString(CultureInfo.InvariantCulture);
                        return intVal.ToString(CultureInfo.InvariantCulture);
                    }

                    double dblVal;
                    if (double.TryParse(qRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out dblVal))
                        return qRaw;
                }
            }
            return "";
        }

        internal static void RefreshMissingOrStaleCatalogProperties(
            ISldWorks swApp,
            IList<SharedUnitMergeMember> catalog)
        {
            if (swApp == null || catalog == null || catalog.Count == 0)
                return;

            foreach (SharedUnitMergeMember member in catalog)
            {
                if (member == null || string.IsNullOrWhiteSpace(member.AssemblyPath))
                    continue;

                ModelDoc2 asmDoc = FindOpenDocumentByExactPath(swApp, member.AssemblyPath);
                bool openedTemp = false;
                try
                {
                    if (asmDoc == null && string.IsNullOrWhiteSpace(member.Goban) && File.Exists(member.AssemblyPath))
                    {
                        int errors = 0, warnings = 0;
                        asmDoc = swApp.OpenDoc6(
                            member.AssemblyPath,
                            (int)swDocumentTypes_e.swDocASSEMBLY,
                            (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly,
                            "",
                            ref errors,
                            ref warnings) as ModelDoc2;
                        openedTemp = asmDoc != null;
                    }

                    if (asmDoc == null)
                        continue;

                    string cfgName = "";
                    try { cfgName = asmDoc.ConfigurationManager?.ActiveConfiguration?.Name ?? ""; } catch { }

                    string liveGoban = ReadModelCustomProperty(asmDoc, cfgName, "合番");
                    if (!string.IsNullOrWhiteSpace(liveGoban))
                        member.Goban = liveGoban;

                    if (string.IsNullOrWhiteSpace(member.Weight))
                    {
                        string liveWeight = ReadModelCustomProperty(asmDoc, cfgName, "重量");
                        if (!string.IsNullOrWhiteSpace(liveWeight))
                            member.Weight = liveWeight;
                    }
                }
                catch { }
                finally
                {
                    if (openedTemp && asmDoc != null)
                    {
                        try { swApp.QuitDoc(asmDoc.GetTitle()); } catch { }
                    }
                }
            }
        }

        internal static DrawingAibanTableSnapshot ReadCurrentAibanRows(ISldWorks swApp, string drawingPath)
        {
            if (swApp == null)
                throw new InvalidOperationException("Chưa kết nối với SOLIDWORKS.");
            if (string.IsNullOrWhiteSpace(drawingPath) || !File.Exists(drawingPath))
                throw new FileNotFoundException("Không tìm thấy file bản vẽ.", drawingPath ?? "");

            string fullPath = Path.GetFullPath(drawingPath.Trim());
            var snapshot = new DrawingAibanTableSnapshot { DrawingPath = fullPath };

            ModelDoc2 doc = null;
            bool openedTemp = false;
            ModelDoc2 baseAsmModel = null;
            bool openedBaseAsmTemp = false;
            try
            {
                doc = FindOpenDocumentByExactPath(swApp, fullPath);
                if (doc == null)
                {
                    int errors = 0, warnings = 0;
                    doc = swApp.OpenDoc6(
                        fullPath,
                        (int)swDocumentTypes_e.swDocDRAWING,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly,
                        "",
                        ref errors,
                        ref warnings) as ModelDoc2;
                    if (doc == null)
                        throw new InvalidOperationException("Không mở được bản vẽ để đọc bảng (mã lỗi " + errors.ToString(CultureInfo.InvariantCulture) + ").");
                    openedTemp = true;
                }

                DrawingDoc drawing = doc as DrawingDoc;
                if (drawing == null)
                    throw new InvalidOperationException("Tệp không phải DrawingDoc.");

                string baseAsmPath, baseAsmConfig;
                TryFindBaseAssemblyOnDrawing(drawing, out baseAsmPath, out baseAsmConfig, out baseAsmModel);
                if (baseAsmModel == null && !string.IsNullOrWhiteSpace(baseAsmPath))
                {
                    baseAsmModel = FindOpenDocumentByExactPath(swApp, baseAsmPath);
                    if (baseAsmModel == null && File.Exists(baseAsmPath))
                    {
                        int aErr = 0, aWarn = 0;
                        baseAsmModel = swApp.OpenDoc6(
                            baseAsmPath,
                            (int)swDocumentTypes_e.swDocASSEMBLY,
                            (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly,
                            baseAsmConfig ?? "",
                            ref aErr,
                            ref aWarn) as ModelDoc2;
                        openedBaseAsmTemp = baseAsmModel != null;
                    }
                }

                snapshot.BaseAssemblyPath = baseAsmPath ?? "";
                string basePropGoban = ReadModelCustomProperty(baseAsmModel, baseAsmConfig, "合番");
                string basePropWeight = ReadModelCustomProperty(baseAsmModel, baseAsmConfig, "重量");
                string basePropQty = ReadModelCustomProperty(baseAsmModel, baseAsmConfig, "数量");
                if (string.IsNullOrWhiteSpace(basePropQty))
                    basePropQty = ReadModelCustomProperty(baseAsmModel, baseAsmConfig, "Qty");
                snapshot.BaseAssemblyGoban = basePropGoban;

                int headerRow, aibanCol, weightCol, qtyCol;
                ITableAnnotation tbl = FindTargetAibanTable(drawing, out headerRow, out aibanCol, out weightCol, out qtyCol);

                for (int r = headerRow + 1; r < tbl.TotalRowCount; r++)
                {
                    if (tbl.get_RowHidden(r))
                        continue;

                    string g = DisplayText(tbl, r, aibanCol);
                    string w = DisplayText(tbl, r, weightCol);
                    string q = DisplayText(tbl, r, qtyCol);
                    string rawG = "";
                    string rawW = "";
                    string rawQ = "";
                    try { rawG = tbl.get_Text2(r, aibanCol, true) ?? ""; } catch { }
                    try { rawW = tbl.get_Text2(r, weightCol, true) ?? ""; } catch { }
                    try { rawQ = tbl.get_Text2(r, qtyCol, true) ?? ""; } catch { }

                    if (string.IsNullOrWhiteSpace(g) &&
                        rawG.IndexOf("$PRPSHEET", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        !string.IsNullOrWhiteSpace(basePropGoban))
                    {
                        g = basePropGoban;
                    }

                    if ((string.IsNullOrWhiteSpace(w) || string.Equals(w, "(kg)", StringComparison.OrdinalIgnoreCase)) &&
                        rawW.IndexOf("$PRPSHEET", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        !string.IsNullOrWhiteSpace(basePropWeight))
                    {
                        string suffix = ExtractPrpSheetTrailingSuffix(rawW);
                        if (!string.IsNullOrWhiteSpace(suffix))
                            w = FormatWeightMatchingTemplate(basePropWeight, "0.0" + suffix);
                        else
                            w = basePropWeight;
                    }

                    if (string.IsNullOrWhiteSpace(q) &&
                        rawQ.IndexOf("$PRPSHEET", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        !string.IsNullOrWhiteSpace(basePropQty))
                    {
                        q = basePropQty;
                    }

                    if (string.IsNullOrWhiteSpace(snapshot.SourceWeightText) && !string.IsNullOrWhiteSpace(w))
                        snapshot.SourceWeightText = w;

                    snapshot.Rows.Add(new DrawingAibanTableRowInput
                    {
                        Goban = g,
                        WeightText = w,
                        QuantityText = q,
                        IsBaseRow = snapshot.Rows.Count == 0
                    });
                }

                if (baseAsmModel != null)
                {
                    snapshot.PropertySuggestedRows.AddRange(
                        CollectChildPartGobanProperties(swApp, baseAsmModel, baseAsmConfig));
                }

                return snapshot;
            }
            finally
            {
                if (openedBaseAsmTemp && baseAsmModel != null)
                {
                    try { swApp.QuitDoc(baseAsmModel.GetTitle()); } catch { }
                }
                if (openedTemp && doc != null)
                {
                    try { swApp.QuitDoc(doc.GetTitle()); } catch { }
                }
            }
        }

        private static string ExtractPrpSheetTrailingSuffix(string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText))
                return "";
            int lastQuote = rawText.LastIndexOf('"');
            if (lastQuote >= 0 && lastQuote + 1 < rawText.Length)
                return rawText.Substring(lastQuote + 1).Trim();
            return "";
        }

        private static void TryFindBaseAssemblyOnDrawing(
            DrawingDoc drawing,
            out string asmPath,
            out string asmConfig,
            out ModelDoc2 asmModel)
        {
            asmPath = "";
            asmConfig = "";
            asmModel = null;
            if (drawing == null)
                return;

            string propViewName = "";
            try
            {
                Sheet sheet = drawing.GetCurrentSheet() as Sheet;
                propViewName = (sheet?.CustomPropertyView ?? "").Trim();
            }
            catch { }

            SolidWorks.Interop.sldworks.View view = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
            if (view != null)
                view = view.GetNextView() as SolidWorks.Interop.sldworks.View;

            while (view != null)
            {
                ModelDoc2 refModel = null;
                string refPath = "";
                try { refModel = view.ReferencedDocument as ModelDoc2; } catch { }
                if (refModel != null)
                {
                    try { refPath = refModel.GetPathName() ?? ""; } catch { }
                }
                if (string.IsNullOrWhiteSpace(refPath))
                {
                    try { refPath = view.GetReferencedModelName() ?? ""; } catch { }
                }

                if (!string.IsNullOrWhiteSpace(refPath) &&
                    refPath.Trim().EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase))
                {
                    string vCfg = "";
                    try { vCfg = view.ReferencedConfiguration ?? ""; } catch { }

                    if (!string.IsNullOrWhiteSpace(propViewName) &&
                        string.Equals((view.Name ?? "").Trim(), propViewName, StringComparison.OrdinalIgnoreCase))
                    {
                        asmPath = refPath;
                        asmConfig = vCfg;
                        asmModel = refModel;
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(asmPath))
                    {
                        asmPath = refPath;
                        asmConfig = vCfg;
                        asmModel = refModel;
                    }
                }

                view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
            }
        }

        private static string ReadModelCustomProperty(
            ModelDoc2 model,
            string configurationName,
            string propName)
        {
            if (model == null || string.IsNullOrWhiteSpace(propName))
                return "";

            try
            {
                if (!string.IsNullOrWhiteSpace(configurationName))
                {
                    CustomPropertyManager cfgMgr = model.Extension.get_CustomPropertyManager(configurationName);
                    string raw, resolved;
                    bool wasRes, link;
                    cfgMgr.Get6(propName, false, out raw, out resolved, out wasRes, out link);
                    if (!string.IsNullOrWhiteSpace(resolved))
                        return resolved.Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                        return raw.Trim();
                }

                CustomPropertyManager globalMgr = model.Extension.get_CustomPropertyManager("");
                string gRaw, gResolved;
                bool gWasRes, gLink;
                globalMgr.Get6(propName, false, out gRaw, out gResolved, out gWasRes, out gLink);
                if (!string.IsNullOrWhiteSpace(gResolved))
                    return gResolved.Trim();
                return (gRaw ?? "").Trim();
            }
            catch
            {
                return "";
            }
        }

        private sealed class LeafPartAggregate
        {
            public string FileName;
            public string Path;
            public string Config;
            public int Count;
            public ModelDoc2 Model;
        }

        private static List<PropertyGobanHint> CollectChildPartGobanProperties(
            ISldWorks swApp,
            ModelDoc2 baseAsmModel,
            string configName)
        {
            var aggregated = new Dictionary<string, LeafPartAggregate>(StringComparer.OrdinalIgnoreCase);
            var orderedNames = new List<string>();
            try
            {
                Configuration cfg = null;
                if (!string.IsNullOrWhiteSpace(configName))
                {
                    try { cfg = baseAsmModel.GetConfigurationByName(configName) as Configuration; } catch { }
                }
                if (cfg == null)
                {
                    try { cfg = baseAsmModel.ConfigurationManager?.ActiveConfiguration; } catch { }
                }

                Component2 root = cfg != null ? (cfg.GetRootComponent3(true) as Component2) : null;
                if (root != null)
                    CollectLeafPartsForGobanRecursive(root, aggregated, orderedNames);
            }
            catch { }

            if (orderedNames.Count == 0)
                return new List<PropertyGobanHint>();

            var partTuples = new List<Tuple<string, int, string>>();
            foreach (string key in orderedNames)
            {
                LeafPartAggregate agg = aggregated[key];
                ModelDoc2 partModel = agg.Model;
                bool openedTemp = false;
                try
                {
                    if (partModel == null && !string.IsNullOrWhiteSpace(agg.Path))
                    {
                        partModel = FindOpenDocumentByExactPath(swApp, agg.Path);
                        if (partModel == null && File.Exists(agg.Path))
                        {
                            int err = 0, warn = 0;
                            partModel = swApp.OpenDoc6(
                                agg.Path,
                                (int)swDocumentTypes_e.swDocPART,
                                (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly,
                                agg.Config ?? "",
                                ref err,
                                ref warn) as ModelDoc2;
                            openedTemp = partModel != null;
                        }
                    }

                    string rawGoban = partModel != null
                        ? ReadModelCustomProperty(partModel, agg.Config, "合番")
                        : "";
                    partTuples.Add(Tuple.Create(agg.FileName, agg.Count, rawGoban));
                }
                catch { }
                finally
                {
                    if (openedTemp && partModel != null)
                    {
                        try { swApp.QuitDoc(partModel.GetTitle()); } catch { }
                    }
                }
            }

            return IntersectChildPartGobanProperties(partTuples);
        }

        private static void CollectLeafPartsForGobanRecursive(
            Component2 parent,
            Dictionary<string, LeafPartAggregate> aggregated,
            List<string> orderedNames)
        {
            if (parent == null)
                return;

            object[] children = null;
            try { children = parent.GetChildren() as object[]; } catch { }
            if (children == null || children.Length == 0)
                return;

            foreach (object obj in children)
            {
                Component2 child = obj as Component2;
                if (child == null) continue;

                int supState = -1;
                try { supState = child.GetSuppression2(); } catch { }
                if (supState == (int)swComponentSuppressionState_e.swComponentSuppressed ||
                    supState == (int)swComponentSuppressionState_e.swComponentInternalIdMismatch)
                    continue;

                bool suppressed = false, envelope = false;
                try { suppressed = child.IsSuppressed(); } catch { }
                try { envelope = child.IsEnvelope(); } catch { }
                if (suppressed || envelope)
                    continue;

                string childPath = "";
                string childCfg = "";
                try { childPath = child.GetPathName() ?? ""; } catch { }
                try { childCfg = child.ReferencedConfiguration ?? ""; } catch { }
                if (string.IsNullOrWhiteSpace(childPath))
                    continue;

                if (childPath.Trim().EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase))
                {
                    CollectLeafPartsForGobanRecursive(child, aggregated, orderedNames);
                    continue;
                }

                if (!childPath.Trim().EndsWith(".SLDPRT", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!Has3DBodyIfResolved(child))
                    continue;

                string fileName;
                try { fileName = Path.GetFileName(childPath); } catch { fileName = childPath; }
                if (string.IsNullOrWhiteSpace(fileName))
                    continue;

                LeafPartAggregate agg;
                if (!aggregated.TryGetValue(fileName, out agg))
                {
                    ModelDoc2 childModel = null;
                    try { childModel = child.GetModelDoc2() as ModelDoc2; } catch { }
                    agg = new LeafPartAggregate
                    {
                        FileName = fileName,
                        Path = childPath,
                        Config = childCfg,
                        Count = 0,
                        Model = childModel
                    };
                    aggregated[fileName] = agg;
                    orderedNames.Add(fileName);
                }
                agg.Count++;
            }
        }

        private static bool Has3DBodyIfResolved(Component2 component)
        {
            if (component == null)
                return false;

            int supState = -1;
            try { supState = component.GetSuppression2(); } catch { }
            if (supState != (int)swComponentSuppressionState_e.swComponentResolved &&
                supState != (int)swComponentSuppressionState_e.swComponentFullyResolved)
            {
                return true;
            }

            try
            {
                object info;
                object solidBodies = component.GetBodies3((int)swBodyType_e.swSolidBody, out info);
                if (solidBodies is Array solidArr && solidArr.Length > 0)
                    return true;

                object sheetBodies = component.GetBodies3((int)swBodyType_e.swSheetBody, out info);
                if (sheetBodies is Array sheetArr && sheetArr.Length > 0)
                    return true;

                return false;
            }
            catch
            {
                return true;
            }
        }

        internal static DirectAibanTableEditOutcome ExecuteDirectTableEdit(
            ISldWorks swApp,
            DirectAibanTableEditRequest request,
            DrawingBatchCheckResult batchResult = null)
        {
            if (swApp == null)
                throw new InvalidOperationException("Chưa kết nối với SOLIDWORKS.");
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            var outcome = new DirectAibanTableEditOutcome
            {
                TargetDrawingPath = request.TargetDrawingPath ?? ""
            };

            if (string.IsNullOrWhiteSpace(request.TargetDrawingPath) || !File.Exists(request.TargetDrawingPath))
            {
                outcome.Error = "Không tìm thấy file bản vẽ đích: " + (request.TargetDrawingPath ?? "");
                return outcome;
            }
            if (request.Rows == null || request.Rows.Count == 0)
            {
                outcome.Error = "Bảng phải có ít nhất 1 dòng (dòng gốc).";
                return outcome;
            }

            string fullPath;
            try { fullPath = Path.GetFullPath(request.TargetDrawingPath.Trim()); }
            catch { fullPath = request.TargetDrawingPath.Trim(); }
            outcome.TargetDrawingPath = fullPath;

            var seenCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (DrawingAibanTableRowInput row in request.Rows)
            {
                if (row == null || string.IsNullOrWhiteSpace(row.Goban))
                {
                    outcome.Error = "Có dòng trong bảng bị trống giá trị 合番.";
                    return outcome;
                }
                string code = row.Goban.Trim();
                if (!seenCodes.Add(code))
                {
                    outcome.Error = "Bị trùng dòng 合番 '" + code + "' trong danh sách sẽ ghi.";
                    return outcome;
                }
                if (string.IsNullOrWhiteSpace(row.QuantityText))
                {
                    outcome.Error = "Dòng 合番 '" + code + "' chưa có số lượng (数量).";
                    return outcome;
                }
            }

            ModelDoc2 originalDoc = null;
            string originalTitle = "";
            try
            {
                originalDoc = swApp.ActiveDoc as ModelDoc2;
                if (originalDoc != null)
                    originalTitle = originalDoc.GetTitle() ?? "";
            }
            catch { }

            ModelDoc2 drawingModel = null;
            bool openedByEditor = false;
            try
            {
                drawingModel = FindOpenDocumentByExactPath(swApp, fullPath);
                if (drawingModel == null)
                {
                    int errors = 0, warnings = 0;
                    drawingModel = swApp.OpenDoc6(
                        fullPath,
                        (int)swDocumentTypes_e.swDocDRAWING,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                        "",
                        ref errors,
                        ref warnings) as ModelDoc2;
                    if (drawingModel == null)
                    {
                        outcome.Error = "SOLIDWORKS không mở được bản vẽ (mã lỗi " + errors.ToString(CultureInfo.InvariantCulture) + ").";
                        return outcome;
                    }
                    openedByEditor = true;
                }

                if (!PathsEqualSafe(drawingModel.GetPathName(), fullPath))
                {
                    outcome.Error = "SOLIDWORKS trả về bản vẽ khác với tệp đã chọn.";
                    return outcome;
                }

                int actErrors = 0;
                swApp.ActivateDoc3(
                    drawingModel.GetTitle(),
                    false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                    ref actErrors);
                drawingModel = swApp.ActiveDoc as ModelDoc2;
                if (drawingModel == null || !PathsEqualSafe(drawingModel.GetPathName(), fullPath))
                {
                    outcome.Error = "Không thể kích hoạt bản vẽ trong SOLIDWORKS.";
                    return outcome;
                }

                if (drawingModel.IsOpenedViewOnly())
                {
                    outcome.Error = "Bản vẽ đang mở ở chế độ View Only.";
                    return outcome;
                }
                if (drawingModel.IsOpenedReadOnly() &&
                    (!drawingModel.SetReadOnlyState(false) || drawingModel.IsOpenedReadOnly()))
                {
                    outcome.Error = "Bản vẽ đang Read-Only và không thể mở khóa ghi.";
                    return outcome;
                }

                DrawingDoc drawing = drawingModel as DrawingDoc;
                if (drawing == null)
                {
                    outcome.Error = "Tệp không phải DrawingDoc.";
                    return outcome;
                }

                int headerRow, aibanCol, weightCol, qtyCol;
                ITableAnnotation targetTable = FindTargetAibanTable(drawing, out headerRow, out aibanCol, out weightCol, out qtyCol);

                bool changed;
                string appliedWeight;
                bool tableOutsideSheet;
                SyncAibanTable(
                    drawingModel,
                    drawing,
                    targetTable,
                    headerRow,
                    aibanCol,
                    weightCol,
                    qtyCol,
                    (request.BaseGoban ?? "").Trim(),
                    request.Rows,
                    outcome.Warnings,
                    out changed,
                    out appliedWeight,
                    out tableOutsideSheet);

                outcome.TableUpdated = changed;
                outcome.AppliedBaseWeightText = appliedWeight;
                outcome.TableOutsideSheet = tableOutsideSheet;

                bool saved = true;
                if (changed || drawingModel.GetSaveFlag())
                {
                    int saveErrors = 0, saveWarnings = 0;
                    saved = drawingModel.Save3(
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                        ref saveErrors,
                        ref saveWarnings);
                    if (!saved)
                    {
                        outcome.Error = "Không lưu được bản vẽ sau khi sửa bảng (mã lỗi " + saveErrors.ToString(CultureInfo.InvariantCulture) + ").";
                        return outcome;
                    }
                }
                outcome.Saved = saved;
            }
            catch (Exception ex)
            {
                outcome.Error = ex.Message;
                return outcome;
            }
            finally
            {
                if (openedByEditor && drawingModel != null)
                {
                    try
                    {
                        if (!drawingModel.GetSaveFlag())
                            swApp.QuitDoc(drawingModel.GetTitle());
                    }
                    catch { }
                }
                RestoreActiveDocument(swApp, originalTitle);
            }

            if (request.BackupRedundantDrawings)
            {
                MoveRedundantDrawingsToBackup(
                    swApp,
                    request.Rows.Where(r => r != null && !r.IsBaseRow && r.SourceMember != null)
                        .Select(r => r.SourceMember.DrawingPath),
                    fullPath,
                    outcome.MovedBackupFiles,
                    outcome.UnmovedRedundantFiles,
                    outcome.Warnings);
            }

            if (outcome.Succeeded && batchResult != null)
                ApplyDirectTableEditToBatchResult(batchResult, request, outcome);

            return outcome;
        }

        internal static void ApplyDirectTableEditToBatchResult(
            DrawingBatchCheckResult batchResult,
            DirectAibanTableEditRequest request,
            DirectAibanTableEditOutcome outcome)
        {
            if (batchResult == null || request == null || outcome == null || !outcome.Succeeded)
                return;

            string fullTargetPath;
            try { fullTargetPath = Path.GetFullPath(request.TargetDrawingPath.Trim()); }
            catch { fullTargetPath = (request.TargetDrawingPath ?? "").Trim(); }
            string targetFile = Path.GetFileName(fullTargetPath);

            DrawingCheckItemResult baseItem = batchResult.Items.FirstOrDefault(it =>
                it != null && !it.IsSharedUnitConsumer && PathsEqualSafe(it.DrawingPath, fullTargetPath));
            if (baseItem == null && !string.IsNullOrWhiteSpace(request.BaseComponentName))
            {
                baseItem = batchResult.Items.FirstOrDefault(it =>
                    it != null && string.Equals(it.Component, request.BaseComponentName, StringComparison.OrdinalIgnoreCase));
            }

            string baseComponentName = !string.IsNullOrWhiteSpace(request.BaseComponentName)
                ? request.BaseComponentName
                : (baseItem != null ? baseItem.Component : Path.GetFileNameWithoutExtension(fullTargetPath));

            var orderedGobans = new List<string>();
            var activeGobanSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DrawingAibanTableRowInput r in request.Rows)
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Goban)) continue;
                string g = r.Goban.Trim();
                orderedGobans.Add(g);
                activeGobanSet.Add(g);
            }
            string allGobans = string.Join(" / ", orderedGobans);

            if (baseItem != null)
            {
                baseItem.DrawingPath = fullTargetPath;
                if (string.IsNullOrWhiteSpace(baseItem.Goban) && !string.IsNullOrWhiteSpace(request.BaseGoban))
                    baseItem.Goban = request.BaseGoban;
                baseItem.IsSharedUnitConsumer = false;
                baseItem.SharedDrawingBaseComponent = "";
                RemoveStaleSharedAuditFields(baseItem.Fields, clearOutsideSheetWarning: !outcome.TableOutsideSheet);

                if (request.Rows.Count == 1)
                {
                    DrawingAibanTableRowInput single = request.Rows[0];
                    string g = single.Goban.Trim();
                    string w = !string.IsNullOrWhiteSpace(single.SourceMember?.Weight)
                        ? single.SourceMember.Weight
                        : (!string.IsNullOrWhiteSpace(single.WeightText) ? single.WeightText.Trim() : (outcome.AppliedBaseWeightText ?? ""));
                    string q = (single.QuantityText ?? "").Trim();

                    baseItem.Fields.RemoveAll(f =>
                        f != null && !string.IsNullOrWhiteSpace(f.FieldName) &&
                        (string.Equals(f.FieldName, "ASM:合番一覧", StringComparison.OrdinalIgnoreCase) ||
                         f.FieldName.StartsWith("ASM:合番 [", StringComparison.OrdinalIgnoreCase) ||
                         f.FieldName.StartsWith("ASM:重量 [", StringComparison.OrdinalIgnoreCase) ||
                         f.FieldName.StartsWith("ASM:数量 [", StringComparison.OrdinalIgnoreCase)));

                    UpsertField(baseItem.Fields, new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番", BomValue = g, DrawingValue = g,
                        Source = "ASSEMBLY_TABLE_PROPERTY", Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng 合番 trên bản vẽ."
                    });
                    if (!string.IsNullOrWhiteSpace(w))
                    {
                        UpsertField(baseItem.Fields, new DrawingBomFieldResult
                        {
                            FieldName = "ASM:重量", BomValue = w, DrawingValue = w,
                            Source = "ASSEMBLY_TABLE_PROPERTY", Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng 重量 trên bản vẽ."
                        });
                    }
                    UpsertField(baseItem.Fields, new DrawingBomFieldResult
                    {
                        FieldName = "ASM:数量", BomValue = q, DrawingValue = q,
                        Source = "ASSEMBLY_TABLE_PROPERTY", Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng 数量 trên bản vẽ (theo BOM)."
                    });
                }
                else
                {
                    baseItem.Fields.RemoveAll(f =>
                        f != null && !string.IsNullOrWhiteSpace(f.FieldName) &&
                        (string.Equals(f.FieldName, "ASM:合番", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(f.FieldName, "ASM:重量", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(f.FieldName, "ASM:数量", StringComparison.OrdinalIgnoreCase) ||
                         (IsBracketedTableField(f.FieldName) && !activeGobanSet.Contains(ExtractBracketToken(f.FieldName)))));

                    UpsertField(baseItem.Fields, new DrawingBomFieldResult
                    {
                        FieldName = "ASM:合番一覧",
                        BomValue = allGobans,
                        DrawingValue = allGobans,
                        Source = "ASSEMBLY_SHARED_SUMMARY_TABLE",
                        Status = DrawingBomCheckStatus.OK,
                        Message = "Đã cập nhật bảng bản vẽ chung " + request.Rows.Count.ToString(CultureInfo.InvariantCulture) + " UNIT (số lượng theo BOM)."
                    }, insertAtTop: true);

                    foreach (DrawingAibanTableRowInput r in request.Rows)
                    {
                        if (r == null || string.IsNullOrWhiteSpace(r.Goban)) continue;
                        string gTag = r.Goban.Trim();
                        string wVal = !string.IsNullOrWhiteSpace(r.SourceMember?.Weight)
                            ? r.SourceMember.Weight
                            : (!string.IsNullOrWhiteSpace(r.WeightText) ? r.WeightText.Trim() : (outcome.AppliedBaseWeightText ?? ""));
                        string qVal = (r.QuantityText ?? "").Trim();
                        string src = r.IsBaseRow ? "ASSEMBLY_TABLE_PROPERTY" : "SHARED_UNIT_ASSEMBLY";

                        UpsertField(baseItem.Fields, new DrawingBomFieldResult
                        {
                            FieldName = "ASM:合番 [" + gTag + "]", BomValue = gTag, DrawingValue = gTag,
                            Source = src, Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng bản vẽ."
                        });
                        if (!string.IsNullOrWhiteSpace(wVal))
                        {
                            UpsertField(baseItem.Fields, new DrawingBomFieldResult
                            {
                                FieldName = "ASM:重量 [" + gTag + "]", BomValue = wVal, DrawingValue = wVal,
                                Source = src, Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng bản vẽ."
                            });
                        }
                        UpsertField(baseItem.Fields, new DrawingBomFieldResult
                        {
                            FieldName = "ASM:数量 [" + gTag + "]", BomValue = qVal, DrawingValue = qVal,
                            Source = src, Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng bản vẽ (theo BOM)."
                        });
                    }
                }

                if (outcome.TableOutsideSheet)
                    UpsertField(baseItem.Fields, CreateOutsideSheetWarningField(request.BaseGoban));

                RecomputeItemStatus(baseItem);
            }

            var updatedConsumers = new HashSet<DrawingCheckItemResult>();
            foreach (DrawingAibanTableRowInput r in request.Rows)
            {
                if (r == null || r.IsBaseRow || string.IsNullOrWhiteSpace(r.Goban))
                    continue;

                string gTag = r.Goban.Trim();
                DrawingCheckItemResult consumer = r.SourceMember != null
                    ? FindMatchingBatchItem(batchResult.Items, r.SourceMember)
                    : null;
                if (consumer == null)
                {
                    consumer = batchResult.Items.FirstOrDefault(it =>
                        it != null &&
                        !ReferenceEquals(it, baseItem) &&
                        string.Equals((it.Goban ?? "").Trim(), gTag, StringComparison.OrdinalIgnoreCase));
                }
                if (consumer == null || ReferenceEquals(consumer, baseItem))
                    continue;

                updatedConsumers.Add(consumer);
                string oldDrw = consumer.DrawingPath;
                consumer.DrawingPath = fullTargetPath;
                consumer.Goban = gTag;
                consumer.IsSharedUnitConsumer = true;
                consumer.SharedDrawingBaseComponent = baseComponentName;

                string wVal = !string.IsNullOrWhiteSpace(r.SourceMember?.Weight)
                    ? r.SourceMember.Weight
                    : (!string.IsNullOrWhiteSpace(r.WeightText) ? r.WeightText.Trim() : (outcome.AppliedBaseWeightText ?? ""));
                string qVal = (r.QuantityText ?? "").Trim();

                consumer.Fields.Clear();
                consumer.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:共通図",
                    BomValue = baseComponentName + " (bảng " + targetFile + ")",
                    DrawingValue = targetFile,
                    Source = "SHARED_UNIT_DRAWING",
                    Status = DrawingBomCheckStatus.OK,
                    Message = "Đã ghi dòng '" + gTag + "' vào bản vẽ chung " + targetFile + " (theo BOM)."
                });
                consumer.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:合番 [" + gTag + "]", BomValue = gTag, DrawingValue = gTag,
                    Source = "SHARED_UNIT_ASSEMBLY", Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng trên " + targetFile + "."
                });
                if (!string.IsNullOrWhiteSpace(wVal))
                {
                    consumer.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:重量 [" + gTag + "]", BomValue = wVal, DrawingValue = wVal,
                        Source = "SHARED_UNIT_ASSEMBLY", Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng trên " + targetFile + "."
                    });
                }
                consumer.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:数量 [" + gTag + "]", BomValue = qVal, DrawingValue = qVal,
                    Source = "SHARED_UNIT_ASSEMBLY", Status = DrawingBomCheckStatus.OK, Message = "Khớp bảng trên " + targetFile + " (theo BOM)."
                });

                bool unmoved = !string.IsNullOrWhiteSpace(oldDrw) &&
                    !PathsEqualSafe(oldDrw, fullTargetPath) &&
                    outcome.UnmovedRedundantFiles.Any(p => PathsEqualSafe(p, oldDrw));
                if (unmoved)
                {
                    consumer.Fields.Add(new DrawingBomFieldResult
                    {
                        FieldName = "ASM:共通図・FileThua",
                        BomValue = "(Đã ghi sang " + targetFile + ")",
                        DrawingValue = Path.GetFileName(oldDrw) + " (đang mở chưa lưu)",
                        Source = "SHARED_UNIT_DRAWING_AUDIT",
                        Status = DrawingBomCheckStatus.Warning,
                        Message = "File bản vẽ riêng cũ đang mở có thay đổi chưa lưu nên chưa chuyển vào _Backup_DaGom\\. Hãy đóng file cũ rồi tự cất/đổi đuôi."
                    });
                }

                RecomputeItemStatus(consumer);
            }

            // Any former consumer pointing to fullTargetPath whose Goban was removed from the table
            foreach (DrawingCheckItemResult item in batchResult.Items)
            {
                if (item == null || ReferenceEquals(item, baseItem) || updatedConsumers.Contains(item))
                    continue;
                if (!item.IsSharedUnitConsumer || !PathsEqualSafe(item.DrawingPath, fullTargetPath))
                    continue;
                string g = (item.Goban ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(g) && activeGobanSet.Contains(g))
                    continue;

                item.IsSharedUnitConsumer = false;
                item.SharedDrawingBaseComponent = "";
                item.Fields.Clear();
                item.Fields.Add(new DrawingBomFieldResult
                {
                    FieldName = "ASM:共通図",
                    BomValue = g,
                    DrawingValue = "(Đã xóa khỏi bảng " + targetFile + ")",
                    Source = "SHARED_UNIT_DRAWING_AUDIT",
                    Status = DrawingBomCheckStatus.Warning,
                    Message = "Dòng '" + g + "' đã bị xóa khỏi bảng trên " + targetFile + "."
                });
                RecomputeItemStatus(item);
            }

            if (outcome.UnmovedRedundantFiles.Count == 0 && batchResult.SharedMergeGroups != null)
            {
                batchResult.SharedMergeGroups.RemoveAll(g =>
                    g != null && g.Members.Any(m => m != null && PathsEqualSafe(m.DrawingPath, fullTargetPath)));
            }

            batchResult.ReportPath = "";
            batchResult.Message =
                "Đã kiểm tra " + batchResult.ProcessedCount + "/" + batchResult.TotalSelected + " dòng BOM · " +
                batchResult.OkCount + " khớp · " + batchResult.NgCount + " sai lệch · " + batchResult.WarningCount + " cần xem lại";
        }

        private static bool IsBracketedTableField(string fieldName)
        {
            return fieldName.StartsWith("ASM:合番 [", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.StartsWith("ASM:重量 [", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.StartsWith("ASM:数量 [", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractBracketToken(string fieldName)
        {
            if (string.IsNullOrWhiteSpace(fieldName)) return "";
            int open = fieldName.IndexOf('[');
            int close = fieldName.LastIndexOf(']');
            return (open >= 0 && close > open) ? fieldName.Substring(open + 1, close - open - 1).Trim() : "";
        }

        private static void MoveRedundantDrawingsToBackup(
            ISldWorks swApp,
            IEnumerable<string> candidateDrawingPaths,
            string fullBasePath,
            List<string> movedBackupFiles,
            List<string> unmovedRedundantFiles,
            List<string> warnings)
        {
            var processedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawPath in candidateDrawingPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || PathsEqualSafe(rawPath, fullBasePath))
                    continue;

                string normRedundant;
                try { normRedundant = Path.GetFullPath(rawPath.Trim()); }
                catch { normRedundant = rawPath.Trim(); }

                if (!processedPaths.Add(normRedundant) || !File.Exists(normRedundant))
                    continue;

                ModelDoc2 openRedundant = FindOpenDocumentByExactPath(swApp, normRedundant);
                if (openRedundant != null)
                {
                    bool dirty = false;
                    try { dirty = openRedundant.GetSaveFlag(); } catch { }
                    if (dirty)
                    {
                        unmovedRedundantFiles.Add(normRedundant);
                        warnings.Add(
                            Path.GetFileName(normRedundant) + " đang mở trong SOLIDWORKS và có thay đổi chưa lưu nên chưa tự động di chuyển.");
                        continue;
                    }

                    try
                    {
                        swApp.QuitDoc(openRedundant.GetTitle());
                    }
                    catch (Exception quitEx)
                    {
                        unmovedRedundantFiles.Add(normRedundant);
                        warnings.Add("Không đóng được " + Path.GetFileName(normRedundant) + ": " + quitEx.Message);
                        continue;
                    }
                }

                try
                {
                    string movedDest = MoveDrawingFileToBackupBak(normRedundant);
                    movedBackupFiles.Add(movedDest);
                }
                catch (Exception moveEx)
                {
                    unmovedRedundantFiles.Add(normRedundant);
                    warnings.Add("Không chuyển được " + Path.GetFileName(normRedundant) + " vào _Backup_DaGom: " + moveEx.Message);
                }
            }
        }

        internal static bool IsValidNoteExtent(double[] extent)
        {
            if (extent == null || extent.Length < 5)
                return false;
            if (double.IsNaN(extent[0]) || double.IsNaN(extent[1]) ||
                double.IsNaN(extent[3]) || double.IsNaN(extent[4]) ||
                double.IsInfinity(extent[0]) || double.IsInfinity(extent[1]) ||
                double.IsInfinity(extent[3]) || double.IsInfinity(extent[4]))
            {
                return false;
            }
            return extent[3] > extent[0] + 1e-6 && extent[4] > extent[1] + 1e-6;
        }

        internal static bool TryComputeTableRect(
            double anchorX,
            double anchorY,
            double width,
            double height,
            int anchorType,
            out double minX,
            out double maxX,
            out double minY,
            out double maxY)
        {
            minX = maxX = minY = maxY = 0.0;
            if (!(width > 0.0 && height > 0.0) ||
                double.IsNaN(anchorX) || double.IsNaN(anchorY) ||
                double.IsNaN(width) || double.IsNaN(height) ||
                double.IsInfinity(anchorX) || double.IsInfinity(anchorY) ||
                double.IsInfinity(width) || double.IsInfinity(height))
            {
                return false;
            }

            // Matches SolidWorks.Interop.swconst.swBOMConfigurationAnchorType_e (1=TopLeft, 2=TopRight, 3=BottomLeft, 4=BottomRight)
            switch (anchorType)
            {
                case 1:
                    minX = anchorX; maxX = anchorX + width;
                    minY = anchorY - height; maxY = anchorY;
                    return true;
                case 2:
                    minX = anchorX - width; maxX = anchorX;
                    minY = anchorY - height; maxY = anchorY;
                    return true;
                case 3:
                    minX = anchorX; maxX = anchorX + width;
                    minY = anchorY; maxY = anchorY + height;
                    return true;
                case 4:
                    minX = anchorX - width; maxX = anchorX;
                    minY = anchorY; maxY = anchorY + height;
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsTableFootprintInsideSheet(
            double anchorX,
            double anchorY,
            double width,
            double height,
            int anchorType,
            double sheetW,
            double sheetH,
            bool requireFullContainment = false)
        {
            if (sheetW <= 0.0 || sheetH <= 0.0)
                return true;

            double minX, maxX, minY, maxY;
            if (!TryComputeTableRect(anchorX, anchorY, width, height, anchorType, out minX, out maxX, out minY, out maxY))
                return false;

            const double eps = 0.0005;
            if (requireFullContainment)
            {
                return minX >= -eps && maxX <= sheetW + eps &&
                       minY >= -eps && maxY <= sheetH + eps;
            }

            return maxX >= -eps && minX <= sheetW + eps &&
                   maxY >= -eps && minY <= sheetH + eps;
        }

        internal static bool ComputeSafeAnchoredTablePosition(
            double beforeX,
            double beforeY,
            double beforeHeight,
            double afterWidth,
            double afterHeight,
            int anchorType,
            double sheetW,
            double sheetH,
            out double targetX,
            out double targetY)
        {
            targetX = beforeX;
            targetY = beforeY;
            if (double.IsNaN(beforeX) || double.IsNaN(beforeY) ||
                double.IsInfinity(beforeX) || double.IsInfinity(beforeY))
            {
                return false;
            }

            if ((anchorType == 1 || anchorType == 2) &&
                beforeHeight > 0.0 && afterHeight > 0.0 &&
                !double.IsNaN(beforeHeight) && !double.IsNaN(afterHeight))
            {
                targetY = beforeY + (afterHeight - beforeHeight);
            }

            if (sheetW > 0.0 && sheetH > 0.0 && afterWidth > 0.0 && afterHeight > 0.0)
            {
                if (afterWidth <= sheetW)
                {
                    if (anchorType == 1 || anchorType == 3)
                    {
                        if (targetX < 0.0) targetX = 0.0;
                        if (targetX + afterWidth > sheetW) targetX = sheetW - afterWidth;
                    }
                    else if (anchorType == 2 || anchorType == 4)
                    {
                        if (targetX < afterWidth) targetX = afterWidth;
                        if (targetX > sheetW) targetX = sheetW;
                    }
                }

                if (afterHeight <= sheetH)
                {
                    if (anchorType == 1 || anchorType == 2)
                    {
                        if (targetY < afterHeight) targetY = afterHeight;
                        if (targetY > sheetH) targetY = sheetH;
                    }
                    else if (anchorType == 3 || anchorType == 4)
                    {
                        if (targetY < 0.0) targetY = 0.0;
                        if (targetY + afterHeight > sheetH) targetY = sheetH - afterHeight;
                    }
                }
            }

            return Math.Abs(targetX - beforeX) > 1e-6 || Math.Abs(targetY - beforeY) > 1e-6;
        }

        private static bool TryGetCurrentSheetSize(DrawingDoc drawing, out double sheetW, out double sheetH)
        {
            sheetW = 0.0;
            sheetH = 0.0;
            if (drawing == null)
                return false;
            try
            {
                Sheet sheet = drawing.GetCurrentSheet() as Sheet;
                if (sheet == null)
                    return false;
                double w = 0.0, h = 0.0;
                ((ISheet)sheet).GetSize(ref w, ref h);
                if (w > 0.0 && h > 0.0 && !double.IsNaN(w) && !double.IsNaN(h))
                {
                    sheetW = w;
                    sheetH = h;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private sealed class AibanTableCandidate
        {
            public ITableAnnotation Table { get; set; }
            public int HeaderRow { get; set; }
            public int AibanCol { get; set; }
            public int WeightCol { get; set; }
            public int QtyCol { get; set; }
        }

        private static ITableAnnotation FindTargetAibanTable(
            DrawingDoc drawing,
            out int headerRow,
            out int aibanCol,
            out int weightCol,
            out int qtyCol)
        {
            headerRow = -1;
            aibanCol = -1;
            weightCol = -1;
            qtyCol = -1;

            double sheetW, sheetH;
            TryGetCurrentSheetSize(drawing, out sheetW, out sheetH);

            var insideCandidates = new List<AibanTableCandidate>();
            var outsideCandidates = new List<AibanTableCandidate>();

            SolidWorks.Interop.sldworks.View view = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
            while (view != null)
            {
                object[] tables = null;
                try { tables = view.GetTableAnnotations() as object[]; } catch { }
                if (tables != null)
                {
                    foreach (object obj in tables)
                    {
                        ITableAnnotation tbl = obj as ITableAnnotation;
                        if (tbl == null || tbl.Type != (int)swTableAnnotationType_e.swTableAnnotation_General)
                            continue;

                        for (int r = 0; r < tbl.RowCount; r++)
                        {
                            int a = -1, w = -1, q = -1;
                            for (int c = 0; c < tbl.ColumnCount; c++)
                            {
                                string txt = DisplayText(tbl, r, c);
                                if (txt.Contains("合番")) a = c;
                                if (txt.Contains("重量")) w = c;
                                if (txt.Contains("数量")) q = c;
                            }

                            if (a >= 0 && w >= 0 && q >= 0 && a != w && a != q && w != q)
                            {
                                int splitIdx = 0, splitCnt = 0, splitFirst = 0, splitLast = 0;
                                if (tbl.GetSplitInformation(ref splitIdx, ref splitCnt, ref splitFirst, ref splitLast) != 0)
                                    throw new InvalidOperationException("Bảng 合番 đang bị chia tách (Split). Hãy gộp bảng lại trước khi chạy.");

                                var cand = new AibanTableCandidate
                                {
                                    Table = tbl,
                                    HeaderRow = r,
                                    AibanCol = a,
                                    WeightCol = w,
                                    QtyCol = q
                                };

                                double[] pos = TryGetTablePosition(tbl);
                                double tblW = GetTotalVisibleTableWidth(tbl);
                                double tblH = GetTotalVisibleTableHeight(tbl);
                                bool isInside = pos == null || pos.Length < 2 ||
                                    IsTableFootprintInsideSheet(pos[0], pos[1], tblW, tblH, tbl.AnchorType, sheetW, sheetH, requireFullContainment: false);

                                if (isInside)
                                    insideCandidates.Add(cand);
                                else
                                    outsideCandidates.Add(cand);
                                break;
                            }
                        }
                    }
                }
                view = view.GetNextView() as SolidWorks.Interop.sldworks.View;
            }

            AibanTableCandidate selected = null;
            if (insideCandidates.Count > 1)
                throw new InvalidOperationException("Tìm thấy nhiều hơn một bảng 合番 / 重量 / 数量 trong khung bản vẽ trên sheet hiện tại.");
            if (insideCandidates.Count == 1)
                selected = insideCandidates[0];
            else if (outsideCandidates.Count > 1)
                throw new InvalidOperationException("Tìm thấy nhiều hơn một bảng 合番 / 重量 / 数量 trên sheet hiện tại.");
            else if (outsideCandidates.Count == 1)
                selected = outsideCandidates[0];

            if (selected == null)
                throw new InvalidOperationException("Không tìm thấy bảng tổng hợp 合番 / 重量 / 数量 trên sheet hiện tại của bản vẽ gốc.");

            headerRow = selected.HeaderRow;
            aibanCol = selected.AibanCol;
            weightCol = selected.WeightCol;
            qtyCol = selected.QtyCol;
            return selected.Table;
        }

        private static void SyncAibanTable(
            ModelDoc2 drawingModel,
            DrawingDoc drawing,
            ITableAnnotation tbl,
            int headerRow,
            int aibanCol,
            int weightCol,
            int qtyCol,
            string baseAiban,
            List<Tuple<string, string>> units,
            List<string> warnings,
            out bool changed,
            out string appliedWeightText,
            out bool tableRemainsOutsideSheet)
        {
            var rowInputs = new List<DrawingAibanTableRowInput>();
            foreach (Tuple<string, string> u in units)
            {
                bool isBase = !string.IsNullOrWhiteSpace(baseAiban)
                    ? string.Equals(u.Item1, baseAiban, StringComparison.Ordinal)
                    : rowInputs.Count == 0;
                rowInputs.Add(new DrawingAibanTableRowInput
                {
                    Goban = u.Item1,
                    WeightText = "",
                    QuantityText = u.Item2,
                    IsBaseRow = isBase
                });
            }
            SyncAibanTable(
                drawingModel,
                drawing,
                tbl,
                headerRow,
                aibanCol,
                weightCol,
                qtyCol,
                baseAiban,
                rowInputs,
                warnings,
                out changed,
                out appliedWeightText,
                out tableRemainsOutsideSheet);
        }

        private static void SyncAibanTable(
            ModelDoc2 drawingModel,
            DrawingDoc drawing,
            ITableAnnotation tbl,
            int headerRow,
            int aibanCol,
            int weightCol,
            int qtyCol,
            string baseAiban,
            List<DrawingAibanTableRowInput> rowInputs,
            List<string> warnings,
            out bool changed,
            out string appliedWeightText,
            out bool tableRemainsOutsideSheet)
        {
            changed = false;
            appliedWeightText = "";
            tableRemainsOutsideSheet = false;

            var inputLookup = new Dictionary<string, DrawingAibanTableRowInput>(StringComparer.Ordinal);
            foreach (DrawingAibanTableRowInput rIn in rowInputs)
            {
                if (rIn != null && !string.IsNullOrWhiteSpace(rIn.Goban))
                    inputLookup[rIn.Goban.Trim()] = rIn;
            }

            var retained = new Dictionary<string, int>(StringComparer.Ordinal);
            int sourceRow = headerRow + 1;
            int initialRows = tbl.TotalRowCount;
            int initialVisible = tbl.RowCount;
            double beforeHeight = GetTotalVisibleTableHeight(tbl);
            double beforeWidth = GetTotalVisibleTableWidth(tbl);
            double[] beforePos = TryGetTablePosition(tbl);
            double sheetW, sheetH;
            TryGetCurrentSheetSize(drawing, out sheetW, out sheetH);
            bool startedInsideSheet = beforePos == null || beforePos.Length < 2 ||
                IsTableFootprintInsideSheet(beforePos[0], beforePos[1], beforeWidth, beforeHeight, tbl.AnchorType, sheetW, sheetH, requireFullContainment: false);
            bool[] keepRow = new bool[initialRows];

            for (int r = sourceRow; r < initialRows; r++)
            {
                string code = DisplayText(tbl, r, aibanCol);
                if (string.IsNullOrWhiteSpace(code) && r == headerRow + 1 && !string.IsNullOrWhiteSpace(baseAiban))
                {
                    string rawCode = "";
                    try { rawCode = tbl.get_Text2(r, aibanCol, true) ?? ""; } catch { }
                    if (rawCode.IndexOf("$PRPSHEET", StringComparison.OrdinalIgnoreCase) >= 0)
                        code = baseAiban;
                }
                if (inputLookup.ContainsKey(code))
                {
                    int existingRow;
                    if (!retained.TryGetValue(code, out existingRow))
                    {
                        retained[code] = r;
                    }
                    else if (tbl.get_RowHidden(existingRow) && !tbl.get_RowHidden(r))
                    {
                        retained[code] = r;
                    }
                }
            }

            int retainedSourceRow;
            if (!string.IsNullOrWhiteSpace(baseAiban) && retained.TryGetValue(baseAiban, out retainedSourceRow))
                sourceRow = retainedSourceRow;

            string sourceWeight = "";
            double sourceHeight = 0.0;
            if (sourceRow < initialRows)
            {
                sourceWeight = DisplayText(tbl, sourceRow, weightCol);
                try { sourceHeight = tbl.GetRowHeight(sourceRow); } catch { }
            }
            appliedWeightText = sourceWeight;

            bool needsUpdate = false;
            foreach (KeyValuePair<string, int> kv in retained)
            {
                keepRow[kv.Value] = true;
                DrawingAibanTableRowInput rIn = inputLookup[kv.Key];
                string expectedQty = (rIn.QuantityText ?? "").Trim();
                string expectedWeight = rIn.IsBaseRow
                    ? ""
                    : (!string.IsNullOrWhiteSpace(rIn.WeightText) ? rIn.WeightText.Trim() : sourceWeight);

                if (tbl.get_RowHidden(kv.Value) ||
                    !string.Equals(DisplayText(tbl, kv.Value, qtyCol), expectedQty, StringComparison.Ordinal) ||
                    (!rIn.IsBaseRow && !string.IsNullOrEmpty(expectedWeight) &&
                     !string.Equals(DisplayText(tbl, kv.Value, weightCol), expectedWeight, StringComparison.Ordinal)))
                {
                    needsUpdate = true;
                }
            }

            if (initialRows - (headerRow + 1) == retained.Count &&
                retained.Count == rowInputs.Count &&
                !needsUpdate)
            {
                if (!startedInsideSheet)
                {
                    tableRemainsOutsideSheet = true;
                    warnings?.Add("Bảng 合番 hiện đang nằm ngoài khung khổ giấy — hãy mở bản vẽ kéo bảng vào trong khung rồi lưu lại để CHECK DRAWING đọc được.");
                }
                return;
            }

            IModelDocExtension ext = drawingModel.Extension;
            bool recording = false;
            try
            {
                ext.StartRecordingUndoObject();
                recording = true;

                foreach (DrawingAibanTableRowInput rIn in rowInputs)
                {
                    string code = rIn.Goban.Trim();
                    string qty = (rIn.QuantityText ?? "").Trim();
                    string targetWeight = rIn.IsBaseRow
                        ? ""
                        : (!string.IsNullOrWhiteSpace(rIn.WeightText) ? rIn.WeightText.Trim() : sourceWeight);

                    int row;
                    if (retained.TryGetValue(code, out row))
                    {
                        if (tbl.get_RowHidden(row))
                        {
                            changed = true;
                            tbl.set_RowHidden(row, false);
                            if (tbl.get_RowHidden(row))
                                throw new InvalidOperationException("Không thể hiện lại dòng cho 合番 '" + code + "'.");
                        }

                        if (!string.Equals(DisplayText(tbl, row, qtyCol), qty, StringComparison.Ordinal))
                        {
                            changed = true;
                            SetTableValue(tbl, row, qtyCol, qty);
                        }

                        if (!rIn.IsBaseRow && !string.IsNullOrEmpty(targetWeight) &&
                            !string.Equals(DisplayText(tbl, row, weightCol), targetWeight, StringComparison.Ordinal))
                        {
                            changed = true;
                            SetTableValue(tbl, row, weightCol, targetWeight);
                        }
                    }
                    else
                    {
                        int before = tbl.TotalRowCount;
                        tbl.InsertRow((int)swTableItemInsertPosition_e.swTableItemInsertPosition_Last, 0);
                        if (tbl.TotalRowCount != before + 1)
                            throw new InvalidOperationException("Không thể chèn thêm dòng cho 合番 '" + code + "'.");

                        changed = true;
                        row = before;
                        tbl.set_RowHidden(row, false);
                        if (sourceRow < row)
                        {
                            for (int c = 0; c < tbl.ColumnCount; c++)
                                CopyCellFormat(tbl, sourceRow, c, row);

                            if (sourceHeight > 0.0)
                                tbl.SetRowHeight(row, sourceHeight, 0);
                        }

                        SetTableValue(tbl, row, aibanCol, code);
                        SetTableValue(tbl, row, qtyCol, qty);
                        string insertWeight = !string.IsNullOrEmpty(targetWeight) ? targetWeight : sourceWeight;
                        if (!string.IsNullOrEmpty(insertWeight))
                            SetTableValue(tbl, row, weightCol, insertWeight);
                    }
                }

                for (int r = initialRows - 1; r >= headerRow + 1; r--)
                {
                    if (!keepRow[r])
                    {
                        int before = tbl.TotalRowCount;
                        tbl.DeleteRow2(r, true);
                        if (tbl.TotalRowCount != before - 1)
                            throw new InvalidOperationException("Không thể xóa dòng dư cũ trong bảng 合番.");
                        changed = true;
                    }
                }

                if (changed)
                {
                    drawingModel.ForceRebuild3(false);
                    if (tbl.RowCount != initialVisible || !startedInsideSheet)
                    {
                        double afterHeight = GetTotalVisibleTableHeight(tbl);
                        double afterWidth = GetTotalVisibleTableWidth(tbl);
                        bool aligned = AlignTableToAsNote(drawing, tbl, 0.0015, sheetW, sheetH, allowAssemPrefix: !startedInsideSheet);
                        if (!aligned && startedInsideSheet && beforePos != null && beforePos.Length >= 2 && beforeHeight > 0.0)
                        {
                            double targetX, targetY;
                            if (ComputeSafeAnchoredTablePosition(
                                    beforePos[0],
                                    beforePos[1],
                                    beforeHeight,
                                    afterWidth,
                                    afterHeight,
                                    tbl.AnchorType,
                                    sheetW,
                                    sheetH,
                                    out targetX,
                                    out targetY))
                            {
                                Annotation ann = tbl.GetAnnotation() as Annotation;
                                if (ann != null)
                                    ann.SetPosition2(targetX, targetY, 0.0);
                            }
                        }
                        drawingModel.ForceRebuild3(false);
                    }
                    drawingModel.GraphicsRedraw2();
                }

                ext.FinishRecordingUndoObject2(UndoTitle, !changed);
                recording = false;

                double[] afterPos = TryGetTablePosition(tbl);
                double finalWidth = GetTotalVisibleTableWidth(tbl);
                double finalHeight = GetTotalVisibleTableHeight(tbl);
                if (afterPos != null && afterPos.Length >= 2 &&
                    !IsTableFootprintInsideSheet(afterPos[0], afterPos[1], finalWidth, finalHeight, tbl.AnchorType, sheetW, sheetH, requireFullContainment: false))
                {
                    tableRemainsOutsideSheet = true;
                    warnings?.Add("Bảng 合番 hiện đang nằm ngoài khung khổ giấy — hãy mở bản vẽ kéo bảng vào trong khung rồi lưu lại để CHECK DRAWING đọc được.");
                }
            }
            catch
            {
                bool undoReady = false;
                if (recording)
                {
                    try { undoReady = ext.FinishRecordingUndoObject2(UndoTitle, !changed); } catch { }
                }
                if (changed && undoReady)
                {
                    try { drawingModel.EditUndo2(1); } catch { }
                }
                throw;
            }
        }

        private static double GetTotalVisibleTableHeight(ITableAnnotation tbl)
        {
            double height = 0.0;
            try
            {
                for (int r = 0; r < tbl.RowCount; r++)
                    height += tbl.GetRowHeight(r);
            }
            catch { }
            return height;
        }

        private static double GetTotalVisibleTableWidth(ITableAnnotation tbl)
        {
            double width = 0.0;
            try
            {
                for (int c = 0; c < tbl.ColumnCount; c++)
                    width += tbl.GetColumnWidth(c);
            }
            catch { }
            return width;
        }

        private static double[] TryGetTablePosition(ITableAnnotation tbl)
        {
            try
            {
                Annotation ann = tbl.GetAnnotation() as Annotation;
                return ann != null ? ann.GetPosition() as double[] : null;
            }
            catch { return null; }
        }

        private static string DisplayText(ITableAnnotation tbl, int row, int col)
        {
            return StripLeadingFontTags(tbl.get_DisplayedText2(row, col, true));
        }

        private static void SetTableValue(ITableAnnotation tbl, int row, int col, string value)
        {
            string expected = (value ?? "").Trim();
            tbl.set_Text2(row, col, true, expected);
            if (!string.Equals(DisplayText(tbl, row, col), expected, StringComparison.Ordinal))
                throw new InvalidOperationException("SOLIDWORKS không giữ được giá trị bảng '" + expected + "'.");
        }

        private static void CopyCellFormat(ITableAnnotation tbl, int sourceRow, int col, int targetRow)
        {
            try
            {
                TextFormat fmt = tbl.GetCellTextFormat(sourceRow, col);
                if (fmt != null)
                    tbl.SetCellTextFormat(targetRow, col, tbl.GetCellUseDocTextFormat(sourceRow, col), fmt);
                tbl.set_CellTextHorizontalJustification(targetRow, col, tbl.get_CellTextHorizontalJustification(sourceRow, col));
                tbl.set_CellTextVerticalJustification(targetRow, col, tbl.get_CellTextVerticalJustification(sourceRow, col));
            }
            catch { }
        }

        private static bool AlignTableToAsNote(
            DrawingDoc drawing,
            ITableAnnotation tbl,
            double gapMeters,
            double sheetW,
            double sheetH,
            bool allowAssemPrefix)
        {
            try
            {
                SolidWorks.Interop.sldworks.View sheetView = drawing.GetFirstView() as SolidWorks.Interop.sldworks.View;
                if (sheetView == null)
                    return false;

                object[] notes = null;
                try { notes = sheetView.GetNotes() as object[]; } catch { }
                if (notes == null)
                    return false;

                double width = GetTotalVisibleTableWidth(tbl);
                double height = GetTotalVisibleTableHeight(tbl);
                int anchor = tbl.AnchorType;
                if (anchor < 1 || anchor > 4 || !(width > 0.0 && height > 0.0))
                    return false;

                foreach (object obj in notes)
                {
                    INote note = obj as INote;
                    if (note == null) continue;
                    string text = note.GetText() ?? "";
                    bool matches = text.IndexOf("As-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (allowAssemPrefix && text.IndexOf("Assem-", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!matches)
                        continue;

                    double[] extent = note.GetExtent() as double[];
                    if (!IsValidNoteExtent(extent))
                        continue;

                    double x = extent[3];
                    double y = extent[4] + gapMeters;
                    if (anchor == 1 || anchor == 3) x -= width;
                    if (anchor == 1 || anchor == 2) y += height;

                    if (!IsTableFootprintInsideSheet(x, y, width, height, anchor, sheetW, sheetH, requireFullContainment: true))
                        continue;

                    Annotation ann = tbl.GetAnnotation() as Annotation;
                    if (ann != null)
                    {
                        ann.SetPosition2(x, y, 0.0);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static DrawingCheckItemResult FindMatchingBatchItem(
            List<DrawingCheckItemResult> items,
            SharedUnitMergeMember member)
        {
            if (items == null || member == null)
                return null;

            if (member.BomRowIndex >= 0)
            {
                DrawingCheckItemResult byRow = items.FirstOrDefault(it => it != null && it.BomRowIndex == member.BomRowIndex);
                if (byRow != null)
                    return byRow;
            }

            if (!string.IsNullOrWhiteSpace(member.AssemblyPath))
            {
                DrawingCheckItemResult byPath = items.FirstOrDefault(it => it != null && PathsEqualSafe(it.PartPath, member.AssemblyPath));
                if (byPath != null)
                    return byPath;
            }

            if (!string.IsNullOrWhiteSpace(member.ComponentName))
            {
                return items.FirstOrDefault(it =>
                    it != null &&
                    string.Equals(it.Component, member.ComponentName, StringComparison.OrdinalIgnoreCase));
            }
            return null;
        }

        private static DrawingBomFieldResult CreateOutsideSheetWarningField(string expectedGoban)
        {
            return new DrawingBomFieldResult
            {
                FieldName = "ASM:合番表",
                BomValue = !string.IsNullOrWhiteSpace(expectedGoban) ? expectedGoban.Trim() : "(Trong khung bản vẽ)",
                DrawingValue = "(Nằm ngoài khung bản vẽ)",
                Source = "ASSEMBLY_TABLE_OUTSIDE_SHEET",
                Status = DrawingBomCheckStatus.Warning,
                Message = "Bảng 合番 đang nằm ngoài khung khổ giấy — hãy kéo bảng vào trong khung bản vẽ và lưu lại."
            };
        }

        private static void RemoveStaleSharedAuditFields(List<DrawingBomFieldResult> fields, bool clearOutsideSheetWarning = true)
        {
            if (fields == null)
                return;

            fields.RemoveAll(f =>
                f != null &&
                !string.IsNullOrWhiteSpace(f.FieldName) &&
                (f.FieldName.StartsWith("ASM:共通図・統合候補", StringComparison.OrdinalIgnoreCase) ||
                 f.FieldName.StartsWith("ASM:共通図・漏れ", StringComparison.OrdinalIgnoreCase) ||
                 f.FieldName.StartsWith("ASM:共通図・重複", StringComparison.OrdinalIgnoreCase) ||
                 f.FieldName.StartsWith("ASM:合番表・空行", StringComparison.OrdinalIgnoreCase) ||
                 f.FieldName.StartsWith("ASM:合番表・非表示行", StringComparison.OrdinalIgnoreCase) ||
                 f.FieldName.StartsWith("ASM:合番表・分割", StringComparison.OrdinalIgnoreCase) ||
                 f.FieldName.StartsWith("ASM:合番表・重なり", StringComparison.OrdinalIgnoreCase) ||
                 (clearOutsideSheetWarning &&
                  (string.Equals(f.FieldName, "ASM:合番表", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(f.FieldName, "ASM:合番表・枠外", StringComparison.OrdinalIgnoreCase)))));
        }

        private static void UpsertField(
            List<DrawingBomFieldResult> fields,
            DrawingBomFieldResult replacement,
            bool insertAtTop = false)
        {
            int idx = fields.FindIndex(f =>
                f != null && string.Equals(f.FieldName, replacement.FieldName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                fields[idx] = replacement;
            else if (insertAtTop)
                fields.Insert(0, replacement);
            else
                fields.Add(replacement);
        }

        private static void RecomputeItemStatus(DrawingCheckItemResult item)
        {
            if (item == null)
                return;

            if (item.Fields.Any(f => f != null && f.Status == DrawingBomCheckStatus.NG))
            {
                item.Status = DrawingBomCheckStatus.NG;
                item.Note = "NG · Sai lệch cần sửa";
            }
            else if (item.Fields.Any(f => f != null && f.Status == DrawingBomCheckStatus.Warning))
            {
                item.Status = DrawingBomCheckStatus.Warning;
                item.Note = "Cần xem lại";
            }
            else
            {
                item.Status = DrawingBomCheckStatus.OK;
                item.Note = "Khớp hoàn toàn (" + item.Fields.Count.ToString(CultureInfo.InvariantCulture) + " mục)";
            }
        }

        private static ModelDoc2 FindOpenDocumentByExactPath(ISldWorks swApp, string fullPath)
        {
            if (swApp == null || string.IsNullOrWhiteSpace(fullPath))
                return null;

            try
            {
                object[] docs = swApp.GetDocuments() as object[];
                if (docs == null)
                    return null;
                foreach (object obj in docs)
                {
                    ModelDoc2 doc = obj as ModelDoc2;
                    if (doc != null && PathsEqualSafe(doc.GetPathName(), fullPath))
                        return doc;
                }
            }
            catch { }
            return null;
        }

        private static void RestoreActiveDocument(ISldWorks swApp, string title)
        {
            if (swApp == null || string.IsNullOrWhiteSpace(title))
                return;
            try
            {
                int errors = 0;
                swApp.ActivateDoc3(
                    title,
                    false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                    ref errors);
            }
            catch { }
        }

        private static bool PathsEqualSafe(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;
            try
            {
                return string.Equals(
                    Path.GetFullPath(first.Trim()),
                    Path.GetFullPath(second.Trim()),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
