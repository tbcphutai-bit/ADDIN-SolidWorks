using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands
{
    internal sealed partial class CheckStudInterference
    {
        private sealed class ShaftOnFace
        {
            public Stud Shaft;
            public double[] Point;
        }

        private static double[] ReadStudTip(Face2 wall, Stud shaft)
        {
            double diskArea = Math.PI * shaft.Radius * shaft.Radius;
            bool startCap = false, endCap = false;
            foreach (var edge in Objects(wall.GetEdges()).OfType<Edge>())
            {
                var curve = edge.GetCurve() as Curve;
                if (curve == null || !curve.IsCircle()) continue;
                var circle = Doubles(curve.CircleParams, 7);
                if (circle == null || Math.Abs(circle[6] - shaft.Radius) > OpeningToleranceM) continue;
                bool atStart = Distance(circle, shaft.Start) <= OpeningToleranceM;
                bool atEnd = Distance(circle, shaft.End) <= OpeningToleranceM;
                if (!atStart && !atEnd) continue;
                bool atDisk = Objects(edge.GetTwoAdjacentFaces2()).OfType<Face2>().Any(face =>
                    (face.GetSurface() as Surface)?.IsPlane() == true && Math.Abs(face.GetArea() - diskArea) <= diskArea * .02);
                if (atDisk)
                {
                    startCap |= atStart;
                    endCap |= atEnd;
                }
            }
            if (startCap == endCap) return null;
            return startCap ? shaft.Start : shaft.End;
        }

        private static void MatchPhysicalStudSlots(List<Stud> studs, List<(Stud Shaft, Issue Issue)> collisions,
            List<SlottedFace> faces, Action checkpoint)
        {
            var selected = new Dictionary<Issue, double[]>();
            var ambiguous = new HashSet<Issue>();
            var recovered = new Dictionary<Issue, double[]>();
            var ambiguousRecovery = new HashSet<Issue>();
            foreach (var face in faces)
            {
                checkpoint?.Invoke();
                var plane = face.Openings[0].Center;
                var stations = studs.Select(shaft => ProjectShaft(shaft, plane, face.Normal)).Where(station => station != null).ToArray();
                if (stations.Length == 0) continue;
                var choices = new Dictionary<SlotOpening, ShaftOnFace>();
                foreach (var slot in face.Openings)
                {
                    checkpoint?.Invoke();
                    var nearest = UniqueNearest(stations, station => Distance(slot.Center, station.Point));
                    if (nearest != null) choices.Add(slot, nearest);
                }

                var pairs = new Dictionary<Stud, (SlotOpening Slot, double[] Point, double Clearance)>();
                foreach (var station in stations)
                {
                    checkpoint?.Invoke();
                    var slot = UniqueNearest(face.Openings, opening => Distance(opening.Center, station.Point));
                    if (slot == null || !choices.TryGetValue(slot, out var nearest) || nearest != station) continue;
                    pairs.Add(station.Shaft, (slot, station.Point, OpeningClearance(slot, station.Point)));
                }

                var projectedByStud = stations.ToDictionary(station => station.Shaft);
                var anchors = pairs.Where(pair => pair.Value.Clearance >= pair.Key.Radius - MinLength)
                    .ToDictionary(pair => projectedByStud[pair.Key], pair => pair.Value.Slot);
                var fittedCenters = anchors.Values.Select(slot => slot.Center).ToArray();
                var facing = collisions.Where(collision => projectedByStud.TryGetValue(collision.Shaft, out var projected)
                    && CanUseSlotFace(projected, collision.Issue, face.Normal)).ToArray();
                foreach (var collision in facing)
                {
                    checkpoint?.Invoke();
                    var shaft = collision.Shaft;
                    if (!pairs.TryGetValue(shaft, out var pair) || pair.Clearance >= shaft.Radius - MinLength) continue;
                    bool touchesOpening = pair.Clearance > -shaft.Radius + OpeningToleranceM;
                    if (!touchesOpening && !IsWithinAnchoredRow(pair.Point, pair.Slot.Center, fittedCenters, face.Normal)) continue;
                    if (Distance(shaft.Tip, pair.Slot.Center) <= MinLength) continue;
                    RecordSlot(collision.Issue, pair.Slot.Center, selected, ambiguous);
                    // Existing, geometry-confirmed links can establish the row's stride
                    // together with a fitted, centred shaft.
                    anchors[projectedByStud[shaft]] = pair.Slot;
                }

                if (anchors.Count < 2) continue;
                var pending = facing.Where(collision => !anchors.ContainsKey(projectedByStud[collision.Shaft]))
                    .ToLookup(collision => projectedByStud[collision.Shaft], collision => collision.Issue);
                if (pending.Count == 0) continue;
                var suggestions = MatchRemainingSlotRows(stations, face, anchors,
                    new HashSet<ShaftOnFace>(pending.Select(group => group.Key)), checkpoint);
                var byShaft = suggestions.ToLookup(pair => pair.Shaft);
                var bySlot = suggestions.ToLookup(pair => pair.Slot);
                foreach (var pair in suggestions)
                foreach (var issue in pending[pair.Shaft])
                {
                    if (byShaft[pair.Shaft].Count() != 1 || bySlot[pair.Slot].Count() != 1)
                        ambiguousRecovery.Add(issue);
                    else
                        RecordSlot(issue, pair.Slot.Center, recovered, ambiguousRecovery);
                }
            }
            foreach (var collision in collisions)
            {
                var issue = collision.Issue;
                if (ambiguous.Contains(issue)) continue;
                if (!selected.TryGetValue(issue, out var slot) &&
                    (ambiguousRecovery.Contains(issue) || !recovered.TryGetValue(issue, out slot))) continue;
                issue.StudTip = collision.Shaft.Tip;
                issue.SlotCenter = slot;
            }
        }

        private static bool CanUseSlotFace(ShaftOnFace projected, Issue issue, double[] normal) =>
            projected.Shaft.Tip != null &&
            Dot(Difference(projected.Shaft.Tip, projected.Point), normal) >= -OpeningToleranceM &&
            Dot(Difference(projected.Point, issue.Center), normal) >= -OpeningToleranceM;

        private static void RecordSlot(Issue issue, double[] center, Dictionary<Issue, double[]> slots, HashSet<Issue> ambiguous)
        {
            if (!slots.TryGetValue(issue, out var other)) slots.Add(issue, center);
            else if (Distance(other, center) > OpeningToleranceM) ambiguous.Add(issue);
        }

        private static double OpeningClearance(SlotOpening slot, double[] point)
        {
            var spine = Difference(slot.SecondEnd, slot.FirstEnd);
            double t = Math.Max(0, Math.Min(1, Dot(Difference(point, slot.FirstEnd), spine) / Dot(spine, spine)));
            return slot.Radius - Distance(point, MoveAlong(slot.FirstEnd, spine, t));
        }

        private static HashSet<(ShaftOnFace Shaft, SlotOpening Slot)> MatchRemainingSlotRows(ShaftOnFace[] stations, SlottedFace face,
            Dictionary<ShaftOnFace, SlotOpening> anchors, HashSet<ShaftOnFace> pending, Action checkpoint)
        {
            const double centerToleranceM = .0001;
            double parallelRowsCosine = Math.Cos(3 * Math.PI / 180.0);
            var result = new HashSet<(ShaftOnFace, SlotOpening)>();
            var usedSlots = new HashSet<SlotOpening>(anchors.Values);
            var tested = new HashSet<(ShaftOnFace, ShaftOnFace, SlotOpening, SlotOpening)>();
            foreach (var aligned in anchors.Where(pair => Distance(pair.Key.Point, pair.Value.Center) <= centerToleranceM &&
                pair.Key.Shaft.Radius <= pair.Value.Radius))
            foreach (var neighbor in anchors)
            {
                checkpoint?.Invoke();
                var direction = Unit(Difference(neighbor.Key.Point, aligned.Key.Point));
                var slotDirection = Unit(Difference(neighbor.Value.Center, aligned.Value.Center));
                if (direction == null || slotDirection == null || Math.Abs(Dot(direction, slotDirection)) < parallelRowsCosine) continue;
                var across = Cross(face.Normal, direction);
                var rounds = stations.Where(station => Math.Abs(station.Shaft.Radius - aligned.Key.Shaft.Radius) <= LayoutRowToleranceM
                    && Math.Abs(Dot(Difference(station.Point, aligned.Key.Point), across)) <= LayoutRowToleranceM)
                    .OrderBy(station => Dot(station.Point, direction)).ToList();
                double span = Distance(aligned.Value.FirstEnd, aligned.Value.SecondEnd);
                var slots = face.Openings.Where(slot => Math.Abs(slot.Radius - aligned.Value.Radius) <= LayoutRowToleranceM
                    && Math.Abs(Distance(slot.FirstEnd, slot.SecondEnd) - span) <= LayoutRowToleranceM
                    && Math.Abs(Dot(Difference(slot.Center, aligned.Value.Center), across)) <= LayoutRowToleranceM)
                    .OrderBy(slot => Dot(slot.Center, direction)).ToList();
                if (!rounds.Contains(neighbor.Key) || !slots.Contains(neighbor.Value) || !rounds.Any(pending.Contains) ||
                    !tested.Add((rounds[0], rounds[rounds.Count - 1], slots[0], slots[slots.Count - 1]))) continue;

                foreach (var item in CheckHoleRoundSlotRowMatcher.Match(
                    rounds.Select(station => Dot(station.Point, direction)).ToArray(),
                    slots.Select(slot => Dot(slot.Center, direction)).ToArray(),
                    anchors.Select(anchor => (rounds.IndexOf(anchor.Key), slots.IndexOf(anchor.Value)))))
                {
                    var station = rounds[item.Round];
                    var slot = slots[item.Slot];
                    if (!pending.Contains(station) || usedSlots.Contains(slot) ||
                        Math.Abs(Dot(Difference(slot.Center, station.Point), across)) > slot.Radius ||
                        OpeningClearance(slot, station.Point) >= station.Shaft.Radius - MinLength ||
                        Distance(station.Shaft.Tip, slot.Center) <= MinLength) continue;
                    result.Add((station, slot));
                }
            }
            return result;
        }

        private static ShaftOnFace ProjectShaft(Stud shaft, double[] plane, double[] normal)
        {
            double[] axis = Difference(shaft.End, shaft.Start);
            double depth = Dot(axis, normal);
            if (Math.Abs(depth) < Length(axis) * ParallelPlaneCosine) return null;
            double fraction = Dot(Difference(plane, shaft.Start), normal) / depth;
            double tolerance = OpeningToleranceM / Math.Abs(depth);
            if (fraction < -tolerance || fraction > 1 + tolerance) return null;
            return new ShaftOnFace { Shaft = shaft, Point = MoveAlong(shaft.Start, axis, fraction) };
        }

        private static T UniqueNearest<T>(IEnumerable<T> items, Func<T, double> distance) where T : class
        {
            T best = null;
            double first = double.PositiveInfinity, second = double.PositiveInfinity;
            foreach (var item in items)
            {
                double d = distance(item);
                if (d < first) { second = first; first = d; best = item; }
                else if (d < second) second = d;
            }
            return second - first > LayoutRowToleranceM ? best : null;
        }

        private static bool IsWithinAnchoredRow(double[] shaft, double[] slot, double[][] anchors, double[] normal)
        {
            var delta = Difference(slot, shaft);
            var axis = Unit(delta);
            if (axis == null) return false;
            var across = Cross(normal, axis);
            double reach = Length(delta);
            bool before = false, after = false;
            foreach (var anchor in anchors)
            {
                var offset = Difference(anchor, shaft);
                if (Math.Abs(Dot(offset, across)) > LayoutRowToleranceM) continue;
                double station = Dot(offset, axis);
                before |= station < -LayoutRowToleranceM;
                after |= station > reach + LayoutRowToleranceM;
            }
            return before && after;
        }
    }
}
