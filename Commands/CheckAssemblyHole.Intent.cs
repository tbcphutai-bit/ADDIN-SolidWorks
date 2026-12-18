using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        private MissingHoleRuleStore intentStore = MissingHoleRuleStore.ForUser();
        private bool intentAssemblyVersionTrusted;
        private bool intentRecoveryIdentity;

        // Legacy pattern heuristics are candidate sources only. Enrich all candidates
        // with the same BREP path, including the translated axis of a skipped instance.
        // Synthetic probes never enter the real hole list or Stack/Pattern calculations.
        private static Dictionary<int, PatternIssue> AddIntentPatternHints(List<HoleAxis> holes,
            List<PatternIssue> patterns, CheckHoleCg2Report report, out List<HoleAxis> probes)
        {
            probes = new List<HoleAxis>(holes);
            var hints = new Dictionary<int, PatternIssue>();
            foreach (var hint in patterns.Where(p => p.IsMissingHole && p.ExpectedHole != null && IsPoint(p.ExpectedCenter)))
            {
                int index = holes.IndexOf(hint.ExpectedHole);
                var row = index < 0 ? null : report.ExpectedHoleCandidates.FirstOrDefault(r =>
                    r.SourceHoleLabel == "Hole#" + (index + 1).ToString(CultureInfo.InvariantCulture)
                    && Cg32EqualOccurrence(r.TargetOccurrence, hint.SecondComponent));
                string reference = string.IsNullOrEmpty(hint.SkippedPatternName) ? "Hàng lỗ đối ứng"
                    : hint.SkippedPatternName + " · instance #" + (hint.SkippedInstanceIndex + 1).ToString(CultureInfo.InvariantCulture);
                if (row == null)
                {
                    report.CandidateCount++;
                    if (report.ExpectedHoleCandidates.Count >= Cg2MaxStoredCandidates) { report.IsPartial = true; continue; }
                    if (index < 0) { index = probes.Count; probes.Add(hint.ExpectedHole); }
                    row = new CheckHoleCg2ExpectedHoleRow { Id = report.ExpectedHoleCandidates.Count + 1,
                        SourceOccurrence = hint.FirstComponent, TargetOccurrence = hint.SecondComponent,
                        SourceHoleLabel = "Hole#" + (index + 1).ToString(CultureInfo.InvariantCulture),
                        Classification = "CHECK_ONLY", Reason = "Pattern location to verify; not design intent." };
                    report.ExpectedHoleCandidates.Add(row);
                }
                row.IntentHint = reference;
                hints[row.Id] = hint;
            }
            return hints;
        }

        private bool IsTrustedIntentInput(ModelDoc2 model)
        {
            // Do not scope a rule to unsaved edits. The only exception is our own
            // legacy Assembly marker transaction, whose post-state was captured.
            try
            {
                string path = model.GetPathName();
                bool saved = !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) && File.Exists(path);
                string name = saved ? Path.GetFileNameWithoutExtension(path) : "";
                string title = model.GetTitle() ?? "";
                bool dirty = model.GetSaveFlag();
                bool recoveryTitle = title.StartsWith("AutoRecover -", StringComparison.OrdinalIgnoreCase);
                bool recoveryPath = saved && (name.StartsWith("AutoRecover -", StringComparison.OrdinalIgnoreCase)
                    || Path.GetDirectoryName(path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Any(folder => folder.Equals("AutoRecover", StringComparison.OrdinalIgnoreCase)));
                intentRecoveryIdentity = recoveryPath || recoveryTitle && (!saved || dirty
                    || !string.Equals(title, name, StringComparison.OrdinalIgnoreCase));
                return saved && !intentRecoveryIdentity && (!dirty || (intentAssemblyVersionTrusted && reportModel != null
                    && model.Equals(reportModel) && reportState != null && reportState == CaptureModelState(model)));
            }
            catch { return false; }
        }

        private MissingHoleSnapshot BuildIntentSnapshot(ModelDoc2 model, List<HoleAxis> holes, List<HoleAxis> probes,
            List<HoleStackResult> stacks, List<PatternIssue> patterns, CheckHoleCg2Report relations,
            Dictionary<int, PatternIssue> hints, Dictionary<string, List<PatternAnchorPair>> matchedPairs)
        {
            Stopwatch timer = Stopwatch.StartNew();
            var evidence = new List<MissingHoleEvidence>();
            int supportedRows = 0;
            var scope = new IntentScopeReader(this, model, intentAssemblyVersionTrusted);
            foreach (var row in relations.ExpectedHoleCandidates)
            {
                ThrowIfCanceled();
                PatternIssue hint;
                hints.TryGetValue(row.Id, out hint);
                int i;
                var probe = Cg2TryGetSourceIndex(row.SourceHoleLabel, probes.Count, out i) ? probes[i] : null;
                var observed = probe == null ? null : i < holes.Count ? probe : hint?.ObservedSeed;
                bool slab = row.MaterialEvidence == "BREP_SOLID_ON_AXIS" && IsPoint(row.Cg23EntryWorldM)
                    && IsPoint(row.Cg23ExitWorldM) && Distance(row.Cg23EntryWorldM, row.Cg23ExitWorldM) >= Cg2MinMaterialSpanM;
                double? gap = slab ? IntentSlabGapM(probe, row.Cg23EntryWorldM, row.Cg23ExitWorldM) : null;
                bool supported = slab && IntentMatchesOverlap(row, probe, matchedPairs);
                if (supported) supportedRows++;
                if (gap.HasValue)
                    WriteDetail(string.Format(CultureInfo.InvariantCulture,
                        "[CH_INTENT_ROW] id={0} supported={1} gapMm={2:F3} source={3} target={4}",
                        row.Id, supported, gap.Value * 1000, row.SourceOccurrence, row.TargetOccurrence));
                double[] center = slab ? Scale(Add(row.Cg23EntryWorldM, row.Cg23ExitWorldM), 0.5) : hint?.ExpectedCenter ?? probe?.Center;
                string existingReference;
                MissingHoleExisting existing = MatchIntentToExistingNg(row, observed, stacks, patterns, out existingReference);
                bool solidLayer = gap.HasValue && gap.Value <= AdjacentFaceGapM + PositionToleranceM
                    && IntentHasSolidMatingLayer(row, observed, probe);
                // Stored decisions still require the same solid and topology evidence.
                bool verified = solidLayer && row.Cg24State == "NO_NEAR_LOOP_DETECTED_NOT_PROOF_OF_MISSING"
                    && (hint == null || IsPoint(hint.ExpectedCenter) &&
                        Math.Min(Distance(hint.ExpectedCenter, row.Cg23EntryWorldM),
                            Distance(hint.ExpectedCenter, row.Cg23ExitWorldM)) <= PositionToleranceM);
                var matingPath = verified && existing == MissingHoleExisting.None && ObstructionIsOnMatedFace(row)
                    ? row.MatingPath : null;
                string contactGroup = verified && !supported && hint == null && matingPath == null
                    && existing == MissingHoleExisting.None && gap <= SameHolePositionToleranceM
                    ? ContactArrayGroup(row, probe, holes, matchedPairs) : null;
                bool adjacentOpening = solidLayer && hint == null &&
                    (row.Cg24State == "NEAR_CIRCULAR_INNER_LOOP_REVIEW"
                        || row.Cg24State == "NEAR_COMPLEX_INNER_LOOP_REVIEW"
                        || row.Cg24State == "NEAR_MIXED_INNER_LOOPS_REVIEW");
                if (RecordReviewTrace) TraceReviewCandidate(row, probe, holes, center, gap, supported, solidLayer, adjacentOpening, existing, matchedPairs);
                if (adjacentOpening)
                {
                    if (bossRings.Contains(row.Id)) MeasureLocalInterference(row, probe);
                    if (localInterferenceById.TryGetValue(row.Id, out double localVolume) && localVolume > 1e-6)
                        center = probe.Center;
                    bool linked = FindRelatedLayer(row, probe, holes, patterns, out bool covered, out double? offset);
                    adjacentReviewPoints.Add(new AdjacentReviewPoint { Candidate = row, Source = probe, Supported = supported || linked,
                        Covered = covered || existing == MissingHoleExisting.Covered, OffsetMm = offset });
                    if (covered)
                    {
                        existing = MissingHoleExisting.Covered;
                        if (string.IsNullOrWhiteSpace(existingReference)) existingReference = "NG hàng lỗ trên cùng lớp";
                    }
                }
                MissingHoleGeometry geometry = verified ? MissingHoleGeometry.VerifiedBlocked
                    : gap.HasValue || (hint != null && IsPoint(hint.ExpectedCenter)) ? MissingHoleGeometry.Ambiguous : MissingHoleGeometry.Unverified;
                string reference = row.MaterialEvidence == "BREP_LOCAL_CORE_AT_OUTER_EDGE"
                    ? "Mặt cắt xác nhận có vật liệu tại tâm, sát biên ngoài. Chưa xác định yêu cầu xuyên lớp."
                    : matingPath != null
                    ? "Hàng lỗ đã khớp " + matingPath.Upstream + " → " + row.SourceOccurrence + ", vật liệu cản tại mặt lắp kế tiếp"
                    : contactGroup != null ? "Cụm lỗ cùng đường kính trên hai tấm tiếp xúc, đã ghép theo nhiều hướng"
                    : row.IntentHint ?? "Trục lỗ nguồn → BREP Part đích";
                string coverage = string.Join(" / ", new[] { row.MaterialEvidence, row.Cg22GeometryStatus, row.Cg22ProbeStatus,
                    row.Cg23State, row.Cg24State, "AdjacentSlab=" + row.IntentUniqueAdjacentSlab,
                    "SameSlabProbes=" + row.IntentSameSlabProbes.ToString(CultureInfo.InvariantCulture),
                    "MatchedRowOverlap=" + supported, matingPath == null ? null : "MatingPathStations=" + matingPath.StationCount,
                    contactGroup == null ? null : "MatchedContactArray=True"
                    }.Where(x => !string.IsNullOrEmpty(x)));
                double[] targetLocal = null;
                MissingHoleScope key = verified && existing == MissingHoleExisting.None
                    ? scope.ForPosition(row, observed, probe, center, out targetLocal) : null;
                evidence.Add(new MissingHoleEvidence(row.Id, row.SourceOccurrence, row.TargetOccurrence,
                    probe == null ? 0 : probe.RadiusM * 2000.0, center, targetLocal, row.Cg23EntryWorldM, row.Cg23ExitWorldM,
                    probe?.Direction, geometry, row.Cg31ReviewPriority, coverage, reference, existing, existingReference, key,
                    IntentReviewRejection(row, supported || matingPath != null || contactGroup != null || adjacentOpening, solidLayer))
                { MatingPathGroupKey = matingPath?.GroupKey, ContactGroupKey = contactGroup, AdjacentOpeningDetected = adjacentOpening });
            }
            ResolveAdjacentReviews(evidence, scope);
            // A memory must address exactly one measured point, even for nested occurrences.
            foreach (var duplicates in evidence.Where(e => e.ReviewScope != null)
                .GroupBy(e => e.ReviewScope.Key).Where(g => g.Count() > 1))
                foreach (var item in duplicates) item.ReviewScope = null;
            MissingHoleRuleBook book = null;
            string error = null;
            if (evidence.Any(x => x.Scope != null))
            {
                try { book = intentStore.Read(scope.AssemblyKey); }
                catch (Exception ex) { error = ex.Message; }
            }
            // Keep diagnostic candidates separate from verified obstructions and supported rows.
            var snapshot = MissingHolePolicy.Evaluate(evidence.OrderBy(e => e.ReviewPriority == 1 ? 0 : e.ReviewPriority == 2 ? 1 : 2)
                .ThenBy(e => e.Source, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Target, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Id), book, error, relations.CandidateCount - relations.ExpectedHoleCandidates.Count, DateTime.UtcNow);
            snapshot = ApplyReviewMemory(snapshot);
            UpdateRuleNotice(snapshot, scope.AssemblyKey);
            Debug.WriteLine("[CH_INTENT_ROW] supported=" + supportedRows + " candidates=" + evidence.Count);
            WriteIntentSummary(snapshot, timer.ElapsedMilliseconds);
            return snapshot;
        }

        private static string IntentReviewRejection(CheckHoleCg2ExpectedHoleRow row, bool supported, bool solidLayer)
        {
            if (!supported) return "Chưa có hai cặp lỗ đã khớp bao quanh vị trí trên đúng hai mặt có khe tương ứng.";
            if (!solidLayer) return "Chưa xác nhận được vật liệu chặn trục và các điểm xung quanh trên cùng lớp lắp.";
            switch (row.Cg24State)
            {
                case "NO_NEAR_LOOP_DETECTED_NOT_PROOF_OF_MISSING":
                case "NEAR_CIRCULAR_INNER_LOOP_REVIEW":
                case "NEAR_COMPLEX_INNER_LOOP_REVIEW":
                case "NEAR_MIXED_INNER_LOOPS_REVIEW":
                    return null;
                case "NEAR_OUTER_EDGE_ONLY_REVIEW":
                    return "Dấu hiệu tại vùng đối ứng chỉ nằm ở biên ngoài chi tiết.";
                default:
                    return "Chưa xác minh được biên lỗ hoặc rãnh trên lớp đối ứng.";
            }
        }

        private static bool IntentHasSolidMatingLayer(CheckHoleCg2ExpectedHoleRow row, HoleAxis actual, HoleAxis probe)
        {
            if (actual == null || probe == null || actual.Source != HoleSource.AnalyticCylinder || actual.IsSlot || actual.IsSlotEnd
                || !IsPoint(actual.Center) || !IsDirection(probe.Direction) || !MissingHolePoint.Finite(probe.RadiusM)
                || probe.RadiusM <= 0 || probe.RadiusM > 0.014 || !row.IntentUniqueAdjacentSlab || row.IntentSameSlabProbes != 4
                || string.IsNullOrEmpty(row.IntentHitBody)
                || row.Cg22GeometryStatus != "VALID_ENTRY_EXIT_DIAGNOSTIC_ONLY" || row.Cg22ProbeSolidCount != 4
                || row.Cg22ProbeUnknownCount != 0 || row.Cg22ProbeVoidCount != 0
                || !row.Cg22IncidenceDeg.HasValue || row.Cg22IncidenceDeg.Value > SearchAngleToleranceDeg
                || row.Cg23State != "SOLID_NO_DETECTED_LOCAL_TARGET_AXIS") return false;
            return true;
        }

        private static double? IntentSlabGapM(HoleAxis probe, double[] entry, double[] exit)
        {
            if (probe == null || !IsPoint(probe.Center) || !IsDirection(probe.Direction)
                || !MissingHolePoint.Finite(probe.AxialLength) || probe.AxialLength <= 0) return null;
            // Use the distance between the source opening interval and the material
            // interval on its axis; center-to-center distance includes the sheet thickness.
            double[] axis = Normalize(probe.Direction);
            double a = Dot(entry, axis), b = Dot(exit, axis);
            double center = Dot(probe.Center, axis), half = probe.AxialLength * 0.5;
            double gap = Math.Max(Math.Min(a, b) - (center + half), (center - half) - Math.Max(a, b));
            return Math.Max(0, gap);
        }

        private static bool IntentMatchesOverlap(CheckHoleCg2ExpectedHoleRow row, HoleAxis probe,
            Dictionary<string, List<PatternAnchorPair>> matchedPairs)
        {
            if (probe == null || !IsPoint(probe.Point) || !IsPoint(probe.Center) || !IsDirection(probe.Direction)
                || probe.AxialLength <= 0 || string.IsNullOrEmpty(probe.BodyName) || string.IsNullOrEmpty(row.IntentHitBody))
                return false;
            bool forward = string.Compare(row.SourceOccurrence, row.TargetOccurrence, StringComparison.OrdinalIgnoreCase) < 0;
            string key = forward ? row.SourceOccurrence + " <-> " + row.TargetOccurrence
                : row.TargetOccurrence + " <-> " + row.SourceOccurrence;
            if (!matchedPairs.TryGetValue(key, out var anchors) || anchors.Count < 2) return false;
            double[] axis = Normalize(probe.Direction);
            double[] targetMidpoint = Scale(Add(row.Cg23EntryWorldM, row.Cg23ExitWorldM), .5);
            bool positive = Dot(Subtract(targetMidpoint, probe.Center), axis) >= 0;
            double[] source = Add(probe.Point, Scale(probe.Direction, positive ? probe.MaxProjection : probe.MinProjection));
            bool entryIsNear = Math.Abs(Dot(Subtract(row.Cg23EntryWorldM, source), axis))
                <= Math.Abs(Dot(Subtract(row.Cg23ExitWorldM, source), axis));
            double[] target = entryIsNear ? row.Cg23EntryWorldM : row.Cg23ExitWorldM;
            double[] normal = entryIsNear ? row.OverlayEntryNormalWorld : row.OverlayExitNormalWorld;
            if (!IsDirection(normal) || AxisAngleDeg(normal, axis) > SearchAngleToleranceDeg) return false;

            var mouths = new List<(double[] Source, double[] Target)>();
            foreach (var anchor in anchors)
            {
                HoleAxis first = forward ? anchor.First : anchor.Second;
                HoleAxis second = forward ? anchor.Second : anchor.First;
                if (!string.Equals(first.BodyName, probe.BodyName, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(second.BodyName, row.IntentHitBody, StringComparison.OrdinalIgnoreCase)
                    || AxisAngleDeg(first.Direction, axis) > AngleToleranceDeg
                    || AxisAngleDeg(second.Direction, axis) > AngleToleranceDeg
                    || TransverseCenterDistance(first, second) > PositionToleranceM
                    || !TryGetClosestMouthPair(first, second, out double[] a, out double[] b)) continue;
                mouths.Add((a, b));
            }
            for (int i = 0; i < mouths.Count; i++)
            {
                for (int j = i + 1; j < mouths.Count; j++)
                {
                    var first = mouths[i];
                    var last = mouths[j];
                    // Interpolate both actual mouth faces between the same matched pairs.
                    // The two local face positions establish the gap and reject other layers.
                    if (IntentMouthWithinSpan(source, first.Source, last.Source, axis)
                        && IntentMouthWithinSpan(target, first.Target, last.Target, axis)) return true;
                }
            }
            return false;
        }

        private static bool IntentMouthWithinSpan(double[] point, double[] first, double[] last, double[] axis)
        {
            double[] delta = Subtract(last, first);
            double[] along = Subtract(delta, Scale(axis, Dot(delta, axis)));
            double lengthSquared = Dot(along, along);
            if (lengthSquared < PatternMinimumStepM * PatternMinimumStepM) return false;
            double fraction = Dot(Subtract(point, first), along) / lengthSquared;
            return fraction > 0 && fraction < 1
                && Distance(point, Add(first, Scale(delta, fraction))) <= PositionToleranceM;
        }

        private static MissingHoleExisting MatchIntentToExistingNg(CheckHoleCg2ExpectedHoleRow row, HoleAxis source,
            List<HoleStackResult> stacks, List<PatternIssue> patterns, out string link)
        {
            link = null;
            if (source == null) return MissingHoleExisting.None;
            for (int i = 0; i < patterns.Count; i++)
            {
                var pattern = patterns[i];
                if (!pattern.IsMissingHole && (IntentSameNgPair(row, source, pattern.ExpectedHole, pattern.ActualHole)
                    || IsUnverifiedRepeatedRowCounterpart(row, source, pattern)))
                { link = "Pattern NG #" + (i + 1).ToString(CultureInfo.InvariantCulture); return MissingHoleExisting.Covered; }
            }
            for (int i = 0; i < stacks.Count; i++)
            {
                var stack = stacks[i];
                if (stack.IsNg && stack.Outliers.Any(h => IntentSameNgPair(row, source, stack.Reference, h)))
                { link = "Stack NG #" + (i + 1).ToString(CultureInfo.InvariantCulture); return MissingHoleExisting.Covered; }
            }
            if ((row.Cg32State ?? "").StartsWith("POSSIBLY_LINKED_", StringComparison.Ordinal) || row.Cg32State == "EXPECTED_POSITION_ONLY_REVIEW")
            { link = row.Cg32LinkedNgLabel; return MissingHoleExisting.Possible; }
            return MissingHoleExisting.None;
        }

        private static bool IntentSameNgPair(CheckHoleCg2ExpectedHoleRow row, HoleAxis source, HoleAxis a, HoleAxis b)
        {
            HoleAxis other = ReferenceEquals(source, a) ? b : ReferenceEquals(source, b) ? a : null;
            if (other == null || !Cg32EqualOccurrence(other.ComponentOccurrence, row.TargetOccurrence)
                || !Cg32EqualOccurrence(other.BodyName, row.IntentHitBody) || !IsPoint(other.Center)
                || !IsPoint(row.Cg23EntryWorldM) || !IsPoint(row.Cg23ExitWorldM)) return false;
            double[] axis = Normalize(Subtract(row.Cg23ExitWorldM, row.Cg23EntryWorldM));
            if (!IsDirection(axis)) return false;
            double along = Dot(Subtract(other.Center, row.Cg23EntryWorldM), axis);
            double thickness = Distance(row.Cg23EntryWorldM, row.Cg23ExitWorldM);
            // Identity of the actual source hole + the same target body/layer. The
            // old 8 mm diagnostic proximity alone never proves identity.
            return along >= -SlotPairToleranceM - other.AxialLength * 0.5
                && along <= thickness + SlotPairToleranceM + other.AxialLength * 0.5;
        }

        private static void WriteIntentSummary(MissingHoleSnapshot snapshot, long milliseconds)
        {
            Debug.WriteLine("[CHECK HOLE INTENT] candidates=" + snapshot.Rows.Count
                + ", verifiedBlocked=" + snapshot.Rows.Count(r => r.Evidence.Geometry == MissingHoleGeometry.VerifiedBlocked)
                + ", review=" + snapshot.Review + ", unverified=" + snapshot.Unverified + ", notEnumerated=" + snapshot.NotEnumerated
                + ", missingNG=" + snapshot.Confirmed + ", oneSidedOK=" + snapshot.OneSided + ", existingNG=" + snapshot.Existing
                + ", ruleRevision=" + snapshot.RuleBookRevision + ", elapsedMs=" + milliseconds);
            foreach (var result in snapshot.Rows.Where(row => row.Verdict == MissingHoleVerdict.REVIEW_REQUIRED))
            {
                var evidence = result.Evidence;
                Debug.WriteLine("[CHECK HOLE REVIEW] source=" + evidence.Source + " target=" + evidence.Target
                    + " positionMm=" + evidence.Position.Mm + " code=" + result.ReasonCode);
            }
        }

        private void UpdateRuleNotice(MissingHoleSnapshot snapshot, string key)
        {
            string reason = "NoRule", notice = null;
            int matched = snapshot.Confirmed + snapshot.OneSided + snapshot.Accepted;
            if (intentRecoveryIdentity)
            {
                reason = "RecoveryIdentityUnverified";
                notice = "Bản phục hồi/chưa xác minh quy tắc cũ. Hãy đối chiếu với Assembly gốc.";
            }
            else if (!string.IsNullOrEmpty(snapshot.StoreError))
            {
                reason = "StoreUnavailable";
                notice = "Chưa đọc được kho quy tắc. Các vị trí chưa xác nhận vẫn cần xem.";
            }
            else if (snapshot.Rows.Any(r => r.ReasonCode == "RULE_STALE"))
            {
                reason = "ModelChanged";
                notice = "Model đã đổi kể từ khi duyệt. Kiểm tra lại các quy tắc cần xem.";
            }
            else if (snapshot.Review > 0 && key == null)
            {
                reason = "IdentityUnverified";
                notice = "Chưa xác minh được danh tính Assembly để áp quy tắc cũ.";
            }
            else if (snapshot.Review > 0 && snapshot.RuleBookRevision == 0)
            {
                reason = "NoRuleForIdentity";
                notice = "Chưa có quy tắc cho Assembly và cấu hình hiện tại.";
            }
            else if (matched > 0) reason = "Matched";
            if (lastReport != null) lastReport.IntentRuleNotice = notice;
            Debug.WriteLine("[CH_RULE] matched=" + matched + " reason=" + reason
                + " identity=" + (key == null ? "unverified" : key.Substring(0, 12))
                + " revision=" + snapshot.RuleBookRevision);
        }

        private MissingHoleSnapshot ApplyReviewMemory(MissingHoleSnapshot original, MissingHoleRuleBook book = null)
        {
            var first = original.Rows.FirstOrDefault(r => r.Verdict == MissingHoleVerdict.REVIEW_REQUIRED
                && r.Evidence.ReviewScope != null);
            if (first == null) return original;
            string assemblyKey = first.Evidence.ReviewScope.AssemblyKey;
            try
            {
                book = book ?? intentStore.Read(assemblyKey);
                if (book.AssemblyKey != assemblyKey) return original;
                var byKey = book.Rules.ToLookup(rule => rule.Key, StringComparer.Ordinal);
                var now = DateTime.UtcNow;
                var rows = new List<MissingHoleResult>(original.Rows.Count);
                foreach (var row in original.Rows)
                {
                    var scope = row.Evidence.ReviewScope;
                    var value = row;
                    if (row.Verdict == MissingHoleVerdict.REVIEW_REQUIRED && scope != null
                        && scope.AssemblyKey == assemblyKey && byKey[scope.Key].Count() == 1)
                    {
                        var rule = byKey[scope.Key].First();
                        if (rule.Active && rule.Decision == MissingHoleDecision.AcceptReview
                            && rule.Fingerprint == scope.Fingerprint
                            && MissingHoleRuleBook.TryDates(rule, out DateTime start, out DateTime end)
                            && start <= now && now < end)
                            value = new MissingHoleResult(row.Evidence, MissingHoleVerdict.REVIEW_ACCEPTED,
                                "REVIEW_ACCEPTED", "Đã xác nhận hợp lệ. " + row.Reason, rule);
                    }
                    rows.Add(value);
                }
                return new MissingHoleSnapshot(original, rows, book.Revision);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CH_REVIEW] Cannot read approved positions: " + ex.Message);
                return original;
            }
        }

        private string ChangeReviewMemory(CheckHoleReportRow row)
        {
            if (running || closeRequested) return "Đợi kiểm tra xong trước khi xác nhận.";
            try
            {
                ValidateReportState();
                var snapshot = lastReport.MissingIntent;
                var current = row?.MissingIntent;
                var scope = current?.Evidence.ReviewScope;
                if (scope == null || snapshot?.BeforeReviewMemory == null || !lastReport.Rows.Contains(row)
                    || !snapshot.Rows.Contains(current) || !row.CanChangeReviewMemory)
                    return "Vị trí chưa đủ dữ liệu để ghi nhớ. Hãy kiểm tra lại.";
                bool undo = current.Verdict == MissingHoleVerdict.REVIEW_ACCEPTED;
                var book = intentStore.Apply(scope.AssemblyKey, snapshot.ReviewRevision, new[] { scope },
                    undo ? MissingHoleDecision.Revoke : MissingHoleDecision.AcceptReview,
                    "Check Hole", undo ? "Bỏ xác nhận tại vị trí này" : "Đã kiểm tra và chấp nhận vị trí này",
                    System.Environment.UserName, DateTime.UtcNow);
                var updated = ApplyReviewMemory(snapshot.BeforeReviewMemory, book);
                lastReport.SetMissingIntent(updated);
                previewFocus = null;
                HideReviewMarker();
                PrepareReviewRegions(preserveViewed: true);
                resultsForm.SetReport(lastReport);
                PublishResultText(lastReport.Summary);
                return undo ? "Đã đưa vị trí trở lại Cần xem." : "Đã ghi nhớ. Chọn Đã duyệt để bỏ ghi nhớ.";
            }
            catch (Exception ex) { return "Hãy kiểm tra lại vị trí. " + ex.Message; }
        }

        private string ApplyIntentDecisions(IList<int> ids, MissingHoleDecision decision, string reference, string reason)
        {
            try
            {
                if (decision == MissingHoleDecision.AcceptReview) return "Chọn đúng dòng Cần xem để ghi nhớ.";
                if (running) return "Đợi kiểm tra xong trước khi duyệt quy tắc.";
                ValidateReportState();
                var snapshot = lastReport.MissingIntent;
                if (snapshot == null || ids == null || ids.Count == 0) return "Chưa chọn vị trí đủ bằng chứng.";
                var selected = ids.Distinct().Select(id => lastReport.Rows.FirstOrDefault(r => r.Id == id)?.MissingIntent?.Evidence).ToArray();
                if (selected.Any(e => e == null || !e.CanApprove)) return "Chỉ duyệt vị trí đã xác minh BREP và có phạm vi model ổn định.";
                DateTime now = DateTime.UtcNow;
                var book = intentStore.Apply(selected[0].Scope.AssemblyKey, snapshot.RuleBookRevision, selected.Select(e => e.Scope), decision,
                    (reference ?? "").Trim(), (reason ?? "").Trim(), System.Environment.UserName, now);
                lastReport.SetMissingIntent(ApplyReviewMemory(MissingHolePolicy.Evaluate(snapshot.Rows.Select(r => r.Evidence), book, null, snapshot.NotEnumerated, now)));
                UpdateRuleNotice(lastReport.MissingIntent, selected[0].Scope.AssemblyKey);
                previewFocus = null;
                PrepareReviewRegions(preserveViewed: true);
                resultsForm.SetReport(lastReport);
                if (HasNativeSketchReport)
                {
                    try { SetNativeSketchVisibility(false); }
                    catch (Exception markerError)
                    {
                        Debug.WriteLine("[CH_SKETCH] hide after rule change: " + markerError.Message);
                    }
                    nativeSketchReport = null;
                    lastReport.MarkerStatus = "Quy tắc đã lưu. Bấm Kiểm tra lại để cập nhật sketch.";
                    resultsForm.SetReport(lastReport);
                }
                RefreshProductionPreview();
                PublishResultText(lastReport.Summary);
                WriteIntentSummary(lastReport.MissingIntent, 0);
                return decision == MissingHoleDecision.Revoke ? "Đã hủy quy tắc và cập nhật báo cáo." : "Đã lưu quy tắc và cập nhật báo cáo.";
            }
            catch (Exception ex) { return "Chưa cập nhật được quy tắc: " + ex.Message; }
        }

        // A rule never depends on a display title, candidate number, debug label or
        // transient COM pointer. Record real paths, referenced configs, occurrence
        // placement, saved file versions (including nested containers) and local geometry.
        private sealed class IntentScopeReader
        {
            private readonly CheckAssemblyHole owner;
            private readonly string configuration, rootVersion;
            private readonly Stopwatch timer = Stopwatch.StartNew();
            private readonly Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, IntentPart> parts = new Dictionary<string, IntentPart>(StringComparer.OrdinalIgnoreCase);
            public readonly string AssemblyKey;
            private long bytes;

            private sealed class IntentPart
            {
                public string Identity, Version, Placement;
                public MathTransform Inverse;
            }

            public IntentScopeReader(CheckAssemblyHole owner, ModelDoc2 model, bool trusted)
            {
                this.owner = owner;
                if (!trusted) return;
                try
                {
                    string path = NativePath(model.GetPathName(), ".SLDASM");
                    configuration = SafeConfigurationName(model);
                    if (path == null || string.IsNullOrWhiteSpace(configuration)) return;
                    rootVersion = FileVersion(path);
                    if (rootVersion != null) AssemblyKey = MissingHoleRuleStore.Hash("check-hole-intent-v1", path.ToUpperInvariant());
                }
                catch { }
            }

            public MissingHoleScope ForPosition(CheckHoleCg2ExpectedHoleRow row, HoleAxis observed, HoleAxis probe, double[] center, out double[] local)
            {
                local = null;
                if (AssemblyKey == null || observed == null || !IsPoint(center)) return null;
                try
                {
                    var a = Part(row.SourceOccurrence);
                    var b = Part(row.TargetOccurrence);
                    if (a == null || b == null) return null;
                    double[] source = owner.TransformPoint(observed.Center, a.Inverse);
                    local = owner.TransformPoint(center, b.Inverse);
                    double[] axis = owner.TransformVector(probe.Direction, b.Inverse);
                    double[] entry = owner.TransformPoint(row.Cg23EntryWorldM, b.Inverse);
                    double[] exit = owner.TransformPoint(row.Cg23ExitWorldM, b.Inverse);
                    if (!IsPoint(source) || !IsPoint(local) || !IsDirection(axis) || !IsPoint(entry) || !IsPoint(exit)) return null;
                    CanonicalizeDirection(axis);
                    string key = MissingHoleRuleStore.Hash(AssemblyKey, configuration, a.Identity, b.Identity,
                        QuantizePoint(source, 0.000002), QuantizePoint(local, 0.000002), row.IntentHitBody);
                    string first = QuantizePoint(entry, 0.000002), second = QuantizePoint(exit, 0.000002);
                    if (string.CompareOrdinal(first, second) > 0) { string temp = first; first = second; second = temp; }
                    string fingerprint = MissingHoleRuleStore.Hash(key, rootVersion, a.Version, b.Version, a.Placement, b.Placement,
                        first, second, QuantizePoint(axis, 0.000001), Math.Round(probe.RadiusM / 0.000002).ToString(CultureInfo.InvariantCulture),
                        Math.Round(observed.AxialLength / 0.000002).ToString(CultureInfo.InvariantCulture));
                    return new MissingHoleScope(AssemblyKey, key, fingerprint);
                }
                catch { local = null; return null; }
            }

            private IntentPart Part(string occurrence)
            {
                IntentPart result;
                if (string.IsNullOrEmpty(occurrence)) return null;
                if (parts.TryGetValue(occurrence, out result)) return result;
                parts[occurrence] = null;
                Component2 component;
                if (!owner.reportComponents.TryGetValue(occurrence, out component) || !IsUsableComponent(component)) return null;
                var doc = component.GetModelDoc2() as ModelDoc2;
                if (doc == null || !(doc is PartDoc) || doc.GetSaveFlag()) return null;
                string config = SafeReferencedConfiguration(component);
                if (string.IsNullOrEmpty(config)) return null;
                bool isVirtual = component.IsVirtual;
                string path = isVirtual ? "embedded" : NativePath(doc.GetPathName(), ".SLDPRT");
                string version = isVirtual ? rootVersion : FileVersion(path);
                if (version == null) return null;
                var chain = new List<string> { version };
                Component2 parent = component.GetParent();
                while (parent != null)
                {
                    if (chain.Count > 32) return null;
                    var container = parent.GetModelDoc2() as ModelDoc2;
                    if (container == null || container.GetSaveFlag()) return null;
                    string containerPath = NativePath(container.GetPathName(), ".SLDASM");
                    string containerVersion = FileVersion(containerPath);
                    if (containerVersion == null) return null;
                    chain.Add(MissingHoleRuleStore.Hash(containerPath.ToUpperInvariant(), containerVersion, SafeReferencedConfiguration(parent)));
                    parent = parent.GetParent();
                }
                MathTransform placement = component.Transform2;
                if (placement == null) return null;
                double[] matrix = ToDoubleArray(placement.ArrayData);
                if (matrix.Length < 13 || matrix.Any(x => !MissingHolePoint.Finite(x)) || Math.Abs(Math.Abs(matrix[12]) - 1) > 1e-8) return null;
                result = new IntentPart { Identity = MissingHoleRuleStore.Hash(occurrence.ToUpperInvariant(), config, path.ToUpperInvariant()),
                    Version = MissingHoleRuleStore.Hash(chain.ToArray()),
                    Placement = string.Join(",", matrix.Take(13).Select(x => Math.Round(x, 9).ToString("R", CultureInfo.InvariantCulture))),
                    Inverse = placement.Inverse() as MathTransform };
                if (result.Inverse == null) return null;
                parts[occurrence] = result;
                return result;
            }

            private static string NativePath(string path, string extension)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
                    || !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)) return null;
                return Path.GetFullPath(path);
            }

            private string FileVersion(string path)
            {
                if (path == null) return null;
                string known;
                if (files.TryGetValue(path, out known)) return known;
                files[path] = null;
                if (timer.ElapsedMilliseconds > 2500 || bytes > 128L * 1024 * 1024) return null;
                try
                {
                    using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sha = SHA256.Create())
                    {
                        long length = input.Length;
                        if (length <= 0 || length + bytes > 128L * 1024 * 1024) return null;
                        DateTime before = File.GetLastWriteTimeUtc(path);
                        string hash = MissingHoleRuleStore.Hex(sha.ComputeHash(input));
                        bytes += length;
                        if (input.Length != length || File.GetLastWriteTimeUtc(path) != before) return null;
                        files[path] = hash;
                        return hash;
                    }
                }
                catch { return null; }
            }
        }
    }
}
