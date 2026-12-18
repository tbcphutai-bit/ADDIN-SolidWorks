using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    internal sealed class CheckHoleMatingPath
    {
        public string GroupKey;
        public string Upstream;
        public int StationCount;
        public double[] Mouth;
        public double[] Direction;
        public double[] TargetFacePoint;
        public double[] TargetFaceNormal;
        public string TargetBody;
    }

    public sealed partial class CheckAssemblyHole
    {
        private sealed class MatingFace
        {
            public double[] Point;
            public double[] Normal;
            public string Body;
        }

        private sealed class MatingFaces
        {
            public string Target;
            public MatingFace SourceFace;
            public MatingFace TargetFace;
        }

        private Dictionary<(int HoleNumber, string Target), CheckHoleMatingPath> BuildMatingPathSeeds(
            List<HoleAxis> holes, Dictionary<string, List<PatternAnchorPair>> pairs)
        {
            var seeds = new Dictionary<(int HoleNumber, string Target), CheckHoleMatingPath>();
            var indexes = holes.Select((hole, index) => (Hole: hole, Number: index + 1))
                .ToDictionary(x => x.Hole, x => x.Number);
            var faceCache = new Dictionary<string, List<MatingFaces>>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in pairs.Values.Where(value => value.Count >= WholeRowMinimumHoleCount))
            {
                ThrowIfCanceled();
                AddMatingPathSeeds(pair.Select(anchor => (Upstream: anchor.First, Exit: anchor.Second)), indexes, faceCache, seeds);
                AddMatingPathSeeds(pair.Select(anchor => (Upstream: anchor.Second, Exit: anchor.First)), indexes, faceCache, seeds);
            }
            Debug.WriteLine("[CHECK HOLE ASSY] MATING_PATH seeds=" + seeds.Count);
            return seeds;
        }

        private void AddMatingPathSeeds(IEnumerable<(HoleAxis Upstream, HoleAxis Exit)> pairs,
            Dictionary<HoleAxis, int> indexes, Dictionary<string, List<MatingFaces>> cache,
            Dictionary<(int HoleNumber, string Target), CheckHoleMatingPath> seeds)
        {
            var stations = pairs.Where(pair => pair.Exit.Source == HoleSource.AnalyticCylinder
                && pair.Upstream.Source == HoleSource.AnalyticCylinder
                && pair.Exit.AxialLength > 0 && pair.Upstream.AxialLength > 0
                && AxisAngleDeg(pair.Upstream.Direction, pair.Exit.Direction) <= AngleToleranceDeg
                && TransverseCenterDistance(pair.Upstream, pair.Exit) <= PositionToleranceM
                && AreHoleLayersAdjacent(pair.Upstream, pair.Exit, out _))
                .GroupBy(pair => pair.Exit).Select(group => group.First()).ToArray();
            if (stations.Length < WholeRowMinimumHoleCount) return;
            string occurrence = stations[0].Exit.ComponentOccurrence;
            if (!cache.TryGetValue(occurrence, out var mates))
            {
                mates = ReadMatingFaces(occurrence);
                cache.Add(occurrence, mates);
            }
            foreach (var mate in mates)
            {
                var mouths = new Dictionary<HoleAxis, (double[] Point, double[] Axis)>();
                foreach (var station in stations)
                {
                    var exit = station.Exit;
                    if (string.Equals(mate.Target, station.Upstream.ComponentOccurrence, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(exit.BodyName, mate.SourceFace.Body, StringComparison.OrdinalIgnoreCase)
                        || AxisAngleDeg(exit.Direction, mate.SourceFace.Normal) > AngleToleranceDeg) continue;
                    double spacing = Dot(Subtract(exit.Center, station.Upstream.Center), exit.Direction);
                    if (Math.Abs(spacing) < PositionToleranceM) continue;
                    double[] axis = Scale(exit.Direction, Math.Sign(spacing));
                    double[] point = Add(exit.Center, Scale(axis, exit.AxialLength * .5));
                    if (Math.Abs(Dot(Subtract(point, mate.SourceFace.Point), mate.SourceFace.Normal)) > PositionToleranceM
                        || Math.Abs(Dot(Subtract(point, mate.TargetFace.Point), mate.TargetFace.Normal)) > PositionToleranceM) continue;
                    mouths.Add(exit, (point, axis));
                }
                if (mouths.Count < WholeRowMinimumHoleCount) continue;
                foreach (var row in BuildIndependentPatternRows(mouths.Keys.ToList()))
                {
                    var first = row.Holes[0];
                    var last = row.Holes[row.Holes.Count - 1];
                    double pitch = Dot(Subtract(last.Center, first.Center), row.Direction) / (row.Holes.Count - 1);
                    if (pitch < PatternMinimumStepM || !row.Holes.Select((hole, i) =>
                        DistanceFromPatternRow(hole.Center, first.Center, first.Direction, row.Direction) <= PositionToleranceM
                        && Math.Abs(Dot(Subtract(hole.Center, first.Center), row.Direction) - pitch * i) <= SlotPairToleranceM
                        && Dot(mouths[hole].Axis, mouths[first].Axis) >= .99).All(ok => ok)) continue;
                    string group = occurrence + "|" + mate.Target + "|" + mate.TargetFace.Body + "|"
                        + QuantizePoint(mouths[first].Point, PositionToleranceM) + "|" + QuantizePoint(mouths[last].Point, PositionToleranceM);
                    foreach (var hole in row.Holes)
                    {
                        var key = (indexes[hole], mate.Target);
                        if (seeds.TryGetValue(key, out var previous) && (previous.StationCount > row.Holes.Count
                            || previous.StationCount == row.Holes.Count && string.CompareOrdinal(previous.GroupKey, group) <= 0)) continue;
                        seeds[key] = new CheckHoleMatingPath
                        {
                            GroupKey = group,
                            Upstream = stations[0].Upstream.ComponentOccurrence,
                            StationCount = row.Holes.Count,
                            Mouth = mouths[hole].Point,
                            Direction = mouths[hole].Axis,
                            TargetFacePoint = mate.TargetFace.Point,
                            TargetFaceNormal = mate.TargetFace.Normal,
                            TargetBody = mate.TargetFace.Body
                        };
                    }
                }
            }
        }

        private CheckHoleReportRow ReviewOnePitchShift(List<HoleAxis> first, List<HoleAxis> second,
            double[] direction, Dictionary<string, List<MatingFaces>> cache)
        {
            int n = first.Count;
            double shift = Dot(Subtract(second[0].Center, first[0].Center), direction);
            double pitch = Math.Abs(shift);
            if (pitch <= PatternMinimumStepM) return null;
            int firstStart = shift > 0 ? 1 : 0, secondStart = 1 - firstStart;
            for (int i = 0; i < n - 1; i++)
            {
                var a = first[i + firstStart];
                var b = second[i + secondStart];
                if (Math.Abs(Dot(Subtract(first[i + 1].Center, first[i].Center), direction) - pitch) > PositionToleranceM
                    || Math.Abs(Dot(Subtract(second[i + 1].Center, second[i].Center), direction) - pitch) > PositionToleranceM
                    || AxisAngleDeg(a.Direction, b.Direction) > AngleToleranceDeg
                    || TransverseCenterDistance(a, b) > PositionToleranceM
                    || !AreHoleLayersAdjacent(a, b, out _)) return null;
            }
            if (first.Zip(second, (a, b) => Math.Abs(a.RadiusM - b.RadiusM)).Any(delta => delta > SlotPairToleranceM))
                return null;
            string source = first[0].ComponentOccurrence, target = second[0].ComponentOccurrence;
            if (!cache.TryGetValue(source, out var mates)) cache[source] = mates = ReadMatingFaces(source);
            bool mated = mates.Any(mate => string.Equals(mate.Target, target, StringComparison.OrdinalIgnoreCase)
                && first.All(h => RoundHoleEndsOn(h, mate.SourceFace))
                && second.All(h => RoundHoleEndsOn(h, mate.TargetFace))
                && Dot(Subtract(first[0].Center, mate.SourceFace.Point), mate.SourceFace.Normal)
                 * Dot(Subtract(second[0].Center, mate.SourceFace.Point), mate.SourceFace.Normal) < 0);
            if (!mated) return null;
            var start = first[firstStart == 1 ? 0 : n - 1];
            var end = second[secondStart == 1 ? 0 : n - 1];
            return new CheckHoleReportRow
            {
                Status = "Xem lại", Kind = "Nghi dịch một bước lỗ",
                ReferenceComponent = source, ActualComponent = target,
                ReferenceCenter = ClonePoint(start.Center), ActualCenter = ClonePoint(end.Center),
                ViewAxis = ClonePoint(end.Direction), ViewRadiusM = end.RadiusM,
                Reason = (n - 1) + "/" + n + " vị trí trùng tâm với lỗ kế bên trên hai mặt có mate. "
                    + "Bước lỗ " + FormatMm(pitch) + " mm. Kiểm tra hai đầu hàng để xác định vị trí thiết kế."
            };
        }

        private static bool RoundHoleEndsOn(HoleAxis hole, MatingFace face)
        {
            if (hole.Source != HoleSource.AnalyticCylinder || hole.IsSlot || hole.AxialLength <= 0
                || !string.Equals(hole.BodyName, face.Body, StringComparison.OrdinalIgnoreCase)
                || AxisAngleDeg(hole.Direction, face.Normal) > AngleToleranceDeg) return false;
            double depth = Math.Abs(Dot(Subtract(hole.Center, face.Point), face.Normal));
            return Math.Abs(depth - hole.AxialLength * 0.5) <= PositionToleranceM;
        }

        private List<MatingFaces> ReadMatingFaces(string occurrence)
        {
            var result = new List<MatingFaces>();
            if (!reportComponents.TryGetValue(occurrence, out var owner)) return result;
            try
            {
                foreach (var mate in ToObjectArray(owner.GetMates()).OfType<Mate2>())
                {
                    if (mate.Type != (int)swMateType_e.swMateCOINCIDENT || mate.GetMateEntityCount() != 2
                        || !(mate is Feature feature) || feature.IsSuppressed() || feature.GetErrorCode2(out _) != 0) continue;
                    var first = mate.MateEntity(0);
                    var second = mate.MateEntity(1);
                    if (!string.Equals(SafeComponentName(first?.ReferenceComponent), occurrence, StringComparison.OrdinalIgnoreCase))
                    {
                        var swap = first;
                        first = second;
                        second = swap;
                    }
                    if (!string.Equals(SafeComponentName(first?.ReferenceComponent), occurrence, StringComparison.OrdinalIgnoreCase)) continue;
                    string target = SafeComponentName(second?.ReferenceComponent);
                    if (string.IsNullOrEmpty(target) || !reportComponents.ContainsKey(target)) continue;
                    var sourceFace = ReadMatingFace(first);
                    var targetFace = ReadMatingFace(second);
                    if (sourceFace == null || targetFace == null || AxisAngleDeg(sourceFace.Normal, targetFace.Normal) > AngleToleranceDeg
                        || Math.Abs(Dot(Subtract(targetFace.Point, sourceFace.Point), sourceFace.Normal)) > PositionToleranceM) continue;
                    result.Add(new MatingFaces { Target = target, SourceFace = sourceFace, TargetFace = targetFace });
                }
            }
            catch (COMException error)
            {
                WriteDetail("[CHECK HOLE ASSY] MATING_PATH mate unavailable for " + occurrence + " " + error.GetType().Name);
            }
            return result;
        }

        private MatingFace ReadMatingFace(MateEntity2 entity)
        {
            var face = entity?.Reference as Face2;
            var surface = face?.GetSurface() as Surface;
            var placement = entity?.ReferenceComponent?.Transform2;
            if (surface == null || !surface.IsPlane() || placement == null) return null;
            var values = ToDoubleArray(surface.PlaneParams);
            if (values.Length < 6) return null;
            var point = TransformPoint(values.Skip(3).Take(3).ToArray(), placement);
            var normal = Normalize(TransformVector(values.Take(3).ToArray(), placement));
            string body = SafeBodyName(face.GetBody() as Body2);
            return IsPoint(point) && IsDirection(normal) && !string.IsNullOrEmpty(body)
                ? new MatingFace { Point = point, Normal = normal, Body = body } : null;
        }

        private static bool ObstructionIsOnMatedFace(CheckHoleCg2ExpectedHoleRow row)
        {
            var path = row.MatingPath;
            if (path == null || !string.Equals(path.TargetBody, row.IntentHitBody, StringComparison.OrdinalIgnoreCase)) return false;
            double entryDepth = Dot(Subtract(row.Cg23EntryWorldM, path.Mouth), path.Direction);
            double exitDepth = Dot(Subtract(row.Cg23ExitWorldM, path.Mouth), path.Direction);
            bool first = entryDepth <= exitDepth;
            double[] face = first ? row.Cg23EntryWorldM : row.Cg23ExitWorldM;
            double[] normal = first ? row.OverlayEntryNormalWorld : row.OverlayExitNormalWorld;
            return Math.Abs(Math.Min(entryDepth, exitDepth)) <= PositionToleranceM && IsDirection(normal)
                && AxisAngleDeg(normal, path.TargetFaceNormal) <= SearchAngleToleranceDeg
                && Math.Abs(Dot(Subtract(face, path.TargetFacePoint), path.TargetFaceNormal)) <= PositionToleranceM;
        }
    }
}
