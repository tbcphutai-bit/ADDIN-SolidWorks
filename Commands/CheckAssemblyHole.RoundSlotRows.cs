using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        private sealed class OpeningProfile
        {
            public readonly double[] First;
            public readonly double[] Last;
            public readonly double Radius;
            public readonly bool IsSlot;

            public OpeningProfile(double[] first, double[] last, double radius)
            {
                First = first;
                Last = last;
                Radius = radius;
                IsSlot = IsPoint(first) && IsPoint(last) && Distance(first, last) > SameHolePositionToleranceM;
            }
        }

        private static OpeningProfile ReadExactOpening(List<DeformedEdgeSegment> edges)
        {
            if (edges.Count != 1 && edges.Count != 2 && edges.Count != 4) return null;
            try
            {
                var arcs = new List<(double[] Center, double Radius, double Length)>();
                var sides = new List<double>();
                foreach (var edge in edges)
                {
                    if (edge.Curve.IsCircle())
                    {
                        var circle = ToDoubleArray(edge.Curve.CircleParams);
                        if (circle == null || circle.Length < 7 || !(circle[6] > 0) || double.IsInfinity(circle[6])) return null;
                        arcs.Add((new[] { circle[0], circle[1], circle[2] }, circle[6], edge.LengthM));
                    }
                    else if (edge.Curve.IsLine()) sides.Add(edge.LengthM);
                    else return null;
                }

                if (arcs.Count == 0) return null;
                var first = arcs[0];
                if (sides.Count == 0 && arcs.Count <= 2 &&
                    arcs.All(arc => Distance(first.Center, arc.Center) <= SameHolePositionToleranceM
                        && Math.Abs(first.Radius - arc.Radius) <= SameHolePositionToleranceM) &&
                    Math.Abs(arcs.Sum(arc => arc.Length) - 2 * Math.PI * first.Radius) <= SameHolePositionToleranceM)
                    return new OpeningProfile(first.Center, first.Center, first.Radius);

                if (arcs.Count != 2 || sides.Count != 2) return null;
                var last = arcs[1];
                double span = Distance(first.Center, last.Center);
                if (span <= SameHolePositionToleranceM ||
                    Math.Abs(first.Radius - last.Radius) > SameHolePositionToleranceM ||
                    arcs.Any(arc => Math.Abs(arc.Length - Math.PI * arc.Radius) > SameHolePositionToleranceM) ||
                    sides.Any(length => Math.Abs(length - span) > SameHolePositionToleranceM))
                    return null;
                return new OpeningProfile(first.Center, last.Center, first.Radius);
            }
            catch (COMException)
            {
                return null;
            }
        }

        private static OpeningProfile MatchOpeningMouths(OpeningProfile first, OpeningProfile second, double[] direction)
        {
            if (first == null || second == null || first.IsSlot != second.IsSlot ||
                !IsPoint(first.First) || !IsPoint(first.Last) || !IsPoint(second.First) || !IsPoint(second.Last) ||
                Math.Abs(first.Radius - second.Radius) > SameHolePositionToleranceM) return null;
            bool reversed = Length(InPlane(Subtract(first.First, second.Last), direction)) <
                Length(InPlane(Subtract(first.First, second.First), direction));
            double[] a = reversed ? second.Last : second.First;
            double[] b = reversed ? second.First : second.Last;
            if (Length(InPlane(Subtract(first.First, a), direction)) > SameHolePositionToleranceM ||
                Length(InPlane(Subtract(first.Last, b), direction)) > SameHolePositionToleranceM) return null;
            double[] start = Scale(Add(first.First, a), .5);
            return new OpeningProfile(start, first.IsSlot ? Scale(Add(first.Last, b), .5) : start, Math.Min(first.Radius, second.Radius));
        }

        private static double[] InPlane(double[] vector, double[] normal) => Subtract(vector, Scale(normal, Dot(vector, normal)));

        private HashSet<HoleAxis> RecoverRoundSlotRows(List<HoleAxis> holes, List<HoleStack> stacks)
        {
            var byPart = holes.Where(hole => hole.Profile != null).ToLookup(hole => hole.ComponentOccurrence, StringComparer.OrdinalIgnoreCase);
            var occupied = new HashSet<HoleAxis>(stacks.SelectMany(stack => stack.Holes));
            var anchors = from stack in stacks
                          from round in stack.Holes
                          where round.Profile != null && !round.Profile.IsSlot
                          from slot in stack.Holes
                          where slot.Profile?.IsSlot == true && AreHoleLayersAdjacent(round, slot, out _)
                          select (Round: round, Slot: slot);
            var proposals = new HashSet<(HoleAxis Round, HoleAxis Slot)>();
            var checkedRows = new HashSet<(HoleAxis, HoleAxis, HoleAxis, HoleAxis)>();
            foreach (var partPair in anchors.GroupBy(pair => (pair.Round.ComponentOccurrence, pair.Slot.ComponentOccurrence)))
            {
                var known = partPair.ToArray();
                if (known.Length < 2) continue;
                foreach (var aligned in known.Where(pair => TransverseCenterDistance(pair.Round, pair.Slot) <= PositionToleranceM &&
                    pair.Round.Profile.Radius <= pair.Slot.Profile.Radius))
                foreach (var neighbor in known)
                {
                    ThrowIfCanceled();
                    var direction = Normalize(InPlane(Subtract(neighbor.Round.Center, aligned.Round.Center), aligned.Round.Direction));
                    var slotDirection = Normalize(Subtract(neighbor.Slot.Center, aligned.Slot.Center));
                    if (!IsDirection(direction) || !IsDirection(slotDirection) || OrientedAxisAngleDeg(slotDirection, direction)
                        > PatternDirectionToleranceDeg) continue;
                    CanonicalizeDirection(direction);
                    var rounds = ReadOpeningRow(byPart[aligned.Round.ComponentOccurrence], aligned.Round, direction);
                    var slots = ReadOpeningRow(byPart[aligned.Slot.ComponentOccurrence], aligned.Slot, direction);
                    if (rounds.Count < WholeRowMinimumHoleCount || slots.Count < WholeRowMinimumHoleCount ||
                        !rounds.Contains(neighbor.Round) || !slots.Contains(neighbor.Slot) ||
                        !checkedRows.Add((rounds[0], rounds[rounds.Count - 1], slots[0], slots[slots.Count - 1]))) continue;
                    CollectRowPairs(rounds, slots, known, aligned, direction, occupied, proposals);
                }
            }

            var roundChoices = proposals.ToLookup(pair => pair.Round);
            var slotChoices = proposals.ToLookup(pair => pair.Slot);
            var review = new HashSet<HoleAxis>();
            int recovered = 0;
            foreach (var pair in proposals)
            {
                double outsideSlot = OutsideSlot(pair.Round, pair.Slot);
                if (roundChoices[pair.Round].Count() != 1 || slotChoices[pair.Slot].Count() != 1)
                {
                    bool reliableAngle = pair.Round.Source != HoleSource.RecoveredDeformed
                        && pair.Slot.Source != HoleSource.RecoveredDeformed;
                    if (outsideSlot > PositionToleranceM || reliableAngle
                        && AxisAngleDeg(pair.Round.Direction, pair.Slot.Direction) > AngleToleranceDeg)
                        review.Add(pair.Round);
                    continue;
                }
                var stack = new HoleStack { OutsideSlotM = outsideSlot };
                stack.Holes.Add(pair.Round);
                stack.Holes.Add(pair.Slot);
                stacks.Add(stack);
                recovered++;
                Debug.WriteLine("[CHECK HOLE ASSY] ROUND_SLOT_ROW " + pair.Round.ComponentOccurrence + " " +
                    FormatPointMm(pair.Round.Center) + " -> " + pair.Slot.ComponentOccurrence + " " + FormatPointMm(pair.Slot.Center) +
                    ", offset=" + FormatMm(TransverseCenterDistance(pair.Round, pair.Slot)) + "mm, outsideSlot=" + FormatMm(stack.OutsideSlotM.Value) + "mm");
            }
            Debug.WriteLine("[CHECK HOLE ASSY] ROUND_SLOT_ROW SUMMARY matched=" + recovered + ", review=" + review.Count);
            return review;
        }

        private static List<HoleAxis> ReadOpeningRow(IEnumerable<HoleAxis> holes, HoleAxis seed, double[] direction)
        {
            double[] across = Normalize(Cross(seed.Direction, direction));
            double seedSpan = Distance(seed.Profile.First, seed.Profile.Last);
            return holes.Where(hole => hole.Profile.IsSlot == seed.Profile.IsSlot &&
                    string.Equals(hole.BodyName, seed.BodyName, StringComparison.OrdinalIgnoreCase) &&
                    AxisAngleDeg(hole.Direction, seed.Direction) <= SearchAngleToleranceDeg &&
                    Math.Abs(Dot(Subtract(hole.Center, seed.Center), seed.Direction)) <= SlotPairToleranceM &&
                    Math.Abs(hole.AxialLength - seed.AxialLength) <= SlotPairToleranceM &&
                    Math.Abs(Dot(Subtract(hole.Center, seed.Center), across)) <= SlotPairToleranceM &&
                    Math.Abs(hole.Profile.Radius - seed.Profile.Radius) <= SlotPairToleranceM &&
                    Math.Abs(Distance(hole.Profile.First, hole.Profile.Last) - seedSpan) <= SlotPairToleranceM)
                .OrderBy(hole => Dot(hole.Center, direction)).ToList();
        }

        private static void CollectRowPairs(List<HoleAxis> rounds, List<HoleAxis> slots, (HoleAxis Round, HoleAxis Slot)[] anchors,
            (HoleAxis Round, HoleAxis Slot) aligned, double[] direction,
            HashSet<HoleAxis> occupied, HashSet<(HoleAxis Round, HoleAxis Slot)> proposals)
        {
            double gap = AxialGap(aligned.Round, aligned.Slot);
            double[] across = Normalize(Cross(aligned.Round.Direction, direction));
            foreach (var pair in CheckHoleRoundSlotRowMatcher.Match(
                rounds.Select(hole => Dot(hole.Center, direction)).ToArray(),
                slots.Select(hole => Dot(hole.Center, direction)).ToArray(),
                anchors.Select(anchor => (rounds.IndexOf(anchor.Round), slots.IndexOf(anchor.Slot)))))
            {
                var round = rounds[pair.Round];
                var slot = slots[pair.Slot];
                if (occupied.Contains(round) || occupied.Contains(slot) ||
                    !AreHoleLayersAdjacent(round, slot, out double faceGap) || Math.Abs(faceGap - gap) > SlotPairToleranceM ||
                    AxisAngleDeg(round.Direction, slot.Direction) > SearchAngleToleranceDeg ||
                    round.Profile.Radius > slot.Profile.Radius + SameHolePositionToleranceM) continue;
                if (Math.Abs(Dot(Subtract(slot.Center, round.Center), across)) > slot.Profile.Radius) continue;
                proposals.Add((round, slot));
            }
        }

        private static double OutsideSlot(HoleAxis round, HoleAxis slot)
        {
            double[] start = slot.Profile.First;
            double[] spine = InPlane(Subtract(slot.Profile.Last, start), slot.Direction);
            double[] delta = InPlane(Subtract(round.Profile.First, start), slot.Direction);
            double fraction = Math.Max(0, Math.Min(1, Dot(delta, spine) / Dot(spine, spine)));
            return Length(Subtract(delta, Scale(spine, fraction))) + round.Profile.Radius - slot.Profile.Radius;
        }
    }
}
