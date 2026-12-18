using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        private const string RepeatedHoleRowKind = "Lệch lỗ theo hàng chi tiết lặp";

        private static string BuildRepeatedRoundKey(string path, string configuration, string body,
            double[] localOrigin, double[] localAxis, double radius)
        {
            // Cylinder data is in part coordinates, so pattern instances share this key.
            return string.Join("|", path, configuration, body, QuantizePoint(localOrigin, 1e-6),
                QuantizePoint(localAxis, 1e-6), Math.Round(radius * 1e6).ToString(CultureInfo.InvariantCulture));
        }

        private static string ParentOccurrence(HoleAxis hole)
        {
            int split = hole.ComponentOccurrence.LastIndexOf('/');
            return split < 0 ? "" : hole.ComponentOccurrence.Substring(0, split);
        }

        private static (string Parent, string Key) RepeatedHoleGroup(HoleAxis hole)
            => (ParentOccurrence(hole), hole.RepeatedRoundKey);

        private void AppendRepeatedHoleRowIssues(List<HoleAxis> holes, List<HoleStackResult> results,
            List<PatternIssue> issues)
        {
            var repeated = holes.Where(hole => hole.RepeatedRoundKey != null).ToLookup(RepeatedHoleGroup);
            var byPart = holes.ToLookup(hole => (hole.ComponentOccurrence, hole.BodyName));
            var stackByHole = new Dictionary<HoleAxis, HoleStack>();
            var anchors = new List<(HoleAxis Source, HoleAxis Target)>();
            foreach (var result in results)
                foreach (var source in result.Stack.Holes)
                {
                    stackByHole[source] = result.Stack;
                    if (source.RepeatedRoundKey == null) continue;
                    foreach (var target in result.Stack.Holes)
                        if ((target.Source == HoleSource.AnalyticCylinder || target.IsSlot)
                            && !string.Equals(source.ComponentPath, target.ComponentPath, StringComparison.OrdinalIgnoreCase)
                            && AreFarHoleSizesCompatible(source, target)
                            && AxisAngleDeg(source.Direction, target.Direction) <= SearchAngleToleranceDeg
                            && TransverseCenterDistance(source, target) <= PositionToleranceM
                            && AreHoleLayersAdjacent(source, target, out _))
                            anchors.Add((source, target));
                }

            var proposals = new HashSet<(HoleAxis Source, HoleAxis Target)>();
            foreach (var layer in anchors.GroupBy(pair =>
                (ParentOccurrence(pair.Source), pair.Target.ComponentOccurrence, pair.Target.BodyName)))
            {
                ThrowIfCanceled();
                var receivers = byPart[(layer.Key.ComponentOccurrence, layer.Key.BodyName)]
                    .Where(hole => hole.Source == HoleSource.AnalyticCylinder).ToList();
                foreach (var group in layer.GroupBy(pair => RepeatedHoleGroup(pair.Source)))
                {
                    var sources = repeated[group.Key];
                    var supports = group.ToList();
                    if (supports.Count < 2) continue;
                    var aligned = new HashSet<HoleAxis>(supports.Select(pair => pair.Source));
                    foreach (var source in sources)
                    {
                        if (aligned.Contains(source)) continue;
                        var nearby = new List<(HoleAxis Target, double Gap)>();
                        foreach (var target in receivers)
                        {
                            if (!AreFarHoleSizesCompatible(source, target)
                                || AxisAngleDeg(source.Direction, target.Direction) > SearchAngleToleranceDeg
                                || !AreHoleLayersAdjacent(source, target, out double gap)) continue;
                            double offset = TransverseCenterDistance(source, target);
                            if (offset <= PositionToleranceM || offset > FarMisalignmentSearchM
                                || HasAlignedHoleOnLayer(stackByHole, source, target)
                                || HasAlignedHoleOnLayer(stackByHole, target, source)) continue;
                            nearby.Add((target, gap));
                        }
                        if (nearby.Count == 0) continue;
                        var checkedRows = new HashSet<(string Direction, double SourceSide, double TargetSide, double Depth)>();
                        for (int i = 0; i < supports.Count; i++)
                            for (int j = i + 1; j < supports.Count; j++)
                            {
                                var first = supports[i];
                                var second = supports[j];
                                double[] along = InPlane(Subtract(second.Source.Center, first.Source.Center), first.Source.Direction);
                                if (Length(along) < PatternMinimumStepM
                                    || !RepeatedRowLayerMatches(first.Source, source)
                                    || !RepeatedRowLayerMatches(first.Source, second.Source)
                                    || !RepeatedRowLayerMatches(first.Target, second.Target)) continue;

                                double[] direction = Normalize(along);
                                CanonicalizeDirection(direction);
                                double[] across = Normalize(Cross(direction, first.Source.Direction));
                                if (!IsDirection(across)
                                    || !IsNearRepeatedRow(source, first.Source, across, PatternRowToleranceM)) continue;
                                if (!checkedRows.Add((QuantizePoint(direction, 0.001),
                                    Math.Round(Dot(Subtract(first.Source.Center, source.Center), across) / SlotPairToleranceM),
                                    Math.Round(Dot(Subtract(first.Target.Center, source.Center), across) / SlotPairToleranceM),
                                    Math.Round(Dot(Subtract(first.Target.Center, source.Center), source.Direction) / SlotPairToleranceM)))) continue;

                                // Two fits of the same local hole identify the connection. Other
                                // real fits in that same layer can bound the row (e.g. a handed end part).
                                var stops = layer.Where(pair => RepeatedRowLayerMatches(first.Source, pair.Source)
                                    && RepeatedRowLayerMatches(first.Target, pair.Target)
                                    && AreFarHoleSizesCompatible(first.Source, pair.Source)
                                    && IsNearRepeatedRow(pair.Source, first.Source, across, SlotPairToleranceM)
                                    && IsNearRepeatedRow(pair.Target, first.Target, across, SlotPairToleranceM))
                                    .Select(pair => Dot(pair.Target.Center, direction)).ToArray();
                                double station = Dot(source.Center, direction);
                                if (stops.Length < 2) continue;
                                double start = stops.Min();
                                double end = stops.Max();
                                if (station < start || station > end) continue;

                                double matchedGap = AxialGap(first.Source, first.Target);
                                foreach (var candidate in nearby)
                                {
                                    var target = candidate.Target;
                                    if (!RepeatedRowLayerMatches(first.Target, target)
                                        || !IsNearRepeatedRow(target, first.Target, across, PatternRowToleranceM)
                                        || Math.Abs(candidate.Gap - matchedGap) > SlotPairToleranceM) continue;
                                    double targetStation = Dot(target.Center, direction);
                                    if (targetStation < start || targetStation > end) continue;
                                    proposals.Add((source, target));
                                }
                            }
                    }
                }
            }

            // Co-located copies and coaxial receiving layers can describe one assembly joint.
            // Require a single target axis per source and a single source axis per target.
            var bySource = proposals.ToLookup(pair => RepeatedPhysicalHoleKey(pair.Source));
            var byTarget = proposals.ToLookup(pair => QuantizePoint(pair.Target.Center, SlotPairToleranceM));
            var knownNg = results.Where(result => result.IsNg)
                .SelectMany(result => result.Outliers.Select(outlier => (result.Reference.Center, outlier.Center)))
                .Concat(issues.Where(issue => !issue.IsMissingHole).Select(issue => (issue.ExpectedCenter, issue.ActualCenter)))
                .ToList();
            int before = issues.Count;
            foreach (var choices in bySource)
            {
                var nearestLayer = choices.OrderBy(pair => AxialGap(pair.Source, pair.Target))
                    .ThenBy(pair => pair.Source.ComponentOccurrence.Count(c => c == '/'))
                    .ThenBy(pair => pair.Source.ComponentOccurrence, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(pair => pair.Target.ComponentOccurrence, StringComparer.OrdinalIgnoreCase).First();
                var source = nearestLayer.Source;
                var target = nearestLayer.Target;
                if (choices.Any(pair => TransverseCenterDistance(target, pair.Target) > PositionToleranceM)
                    || byTarget[QuantizePoint(target.Center, SlotPairToleranceM)]
                        .Any(pair => RepeatedPhysicalHoleKey(pair.Source) != choices.Key)) continue;
                if (knownNg.Any(pair => SameNgEndpoints(pair.Item1, pair.Item2, source.Center, target.Center))) continue;

                issues.Add(new PatternIssue
                {
                    Kind = RepeatedHoleRowKind,
                    FirstComponent = target.ComponentOccurrence,
                    SecondComponent = source.ComponentOccurrence,
                    ExpectedHole = target,
                    ActualHole = source,
                    RepeatedActualHoles = choices.Select(pair => pair.Source).Distinct().ToArray(),
                    ExpectedCenter = ClonePoint(target.Center),
                    ActualCenter = ClonePoint(source.Center),
                    PositionErrorM = TransverseCenterDistance(source, target)
                });
                knownNg.Add((source.Center, target.Center));
                Debug.WriteLine("[CHECK HOLE ASSY] REPEATED_HOLE_ROW NG "
                    + source.ComponentOccurrence + " " + FormatPointMm(source.Center) + " -> "
                    + target.ComponentOccurrence + " " + FormatPointMm(target.Center)
                    + ", offset=" + FormatMm(TransverseCenterDistance(source, target)) + "mm");
            }
            Debug.WriteLine("[CHECK HOLE ASSY] REPEATED_HOLE_ROW added=" + (issues.Count - before));
        }

        private static bool IsUnverifiedRepeatedRowCounterpart(CheckHoleCg2ExpectedHoleRow row, HoleAxis observed,
            PatternIssue issue)
        {
            if (issue.RepeatedActualHoles == null || (IsPoint(row.Cg23EntryWorldM) && IsPoint(row.Cg23ExitWorldM))) return false;
            // The openings at both ends of this NG were read from the model.
            // A separate probe without a located layer should refer to that same finding.
            return ReferenceEquals(observed, issue.ExpectedHole)
                ? issue.RepeatedActualHoles.Any(hole => MatchesCounterpartOccurrence(row, hole))
                : issue.RepeatedActualHoles.Contains(observed) && MatchesCounterpartOccurrence(row, issue.ExpectedHole);
        }

        private static bool MatchesCounterpartOccurrence(CheckHoleCg2ExpectedHoleRow row, HoleAxis hole)
            => Cg32EqualOccurrence(row.TargetOccurrence, hole.ComponentOccurrence)
                && (string.IsNullOrEmpty(row.IntentHitBody) || Cg32EqualOccurrence(row.IntentHitBody, hole.BodyName));

        private static bool RepeatedRowLayerMatches(HoleAxis first, HoleAxis second)
            => AxisAngleDeg(first.Direction, second.Direction) <= SearchAngleToleranceDeg
                && Math.Abs(Dot(Subtract(second.Center, first.Center), first.Direction)) <= SlotPairToleranceM
                && Math.Abs(first.AxialLength - second.AxialLength) <= SlotPairToleranceM;

        private static bool IsNearRepeatedRow(HoleAxis hole, HoleAxis origin, double[] across, double tolerance)
            => Math.Abs(Dot(Subtract(hole.Center, origin.Center), across)) <= tolerance;

        private static bool HasAlignedHoleOnLayer(Dictionary<HoleAxis, HoleStack> stacks, HoleAxis hole, HoleAxis layer)
            => stacks.TryGetValue(hole, out var stack) && stack.Holes.Any(mate =>
                !ReferenceEquals(mate, hole) && RepeatedRowLayerMatches(layer, mate)
                && TransverseCenterDistance(hole, mate) <= PositionToleranceM);

        private static (string Key, string Center, string Axis) RepeatedPhysicalHoleKey(HoleAxis hole)
            => (hole.RepeatedRoundKey, QuantizePoint(hole.Center, SameHolePositionToleranceM),
                QuantizePoint(hole.Direction, 0.001));

        private static bool SameNgEndpoints(double[] a, double[] b, double[] source, double[] target)
            => IsPoint(a) && IsPoint(b) &&
                (Distance(a, source) <= SlotPairToleranceM && Distance(b, target) <= SlotPairToleranceM
                || Distance(a, target) <= SlotPairToleranceM && Distance(b, source) <= SlotPairToleranceM);
    }
}
