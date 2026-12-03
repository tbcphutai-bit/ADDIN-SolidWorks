using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    internal sealed partial class CheckStudInterference
    {
        private const string LayoutSketchName = "M5x15 STUD";
        private const double LayoutStudRadiusM = 0.0025;
        private const double LayoutStudReachM = 0.015;
        private const double LayoutRowToleranceM = 0.0005;
        private const double OpeningToleranceM = 0.00002;
        private const double ParallelPlaneCosine = 0.99985;

        private sealed class LayoutDefinition
        {
            public double[][] Points;
            public double[] Normal;
        }

        private sealed class StudLayout
        {
            public string Label;
            public string Owner;
            public string Scope;
            public double[][] Points;
            public double[] Normal;
        }

        private sealed class SlotOpening
        {
            public double[] FirstEnd;
            public double[] SecondEnd;
            public double[] Center;
            public double Radius;
        }

        private sealed class SlottedFace
        {
            public double[] Normal;
            public List<SlotOpening> Openings;
        }

        private sealed class SlotRowMatch
        {
            public Occurrence Target;
            public double[] Normal;
            public SlotOpening[] Openings;
            public double StationShift;
            public double PlaneDistance;
        }

        private void CollectLayout(ModelDoc2 document, string configuration, Component2 component, string occurrence,
            List<StudLayout> layouts, Dictionary<(ModelDoc2, string), LayoutDefinition> cache, Result result)
        {
            string label = (occurrence ?? document.GetTitle()) + " / " + LayoutSketchName;
            try
            {
                var key = (document, configuration);
                if (!cache.TryGetValue(key, out LayoutDefinition definition))
                {
                    definition = ReadLayoutDefinition(document, configuration);
                    cache.Add(key, definition);
                }
                if (definition == null) return;

                var placement = component?.Transform2;
                if (component != null && placement == null) throw new InvalidOperationException("Không đọc được vị trí của Sketch.");
                var normal = placement == null ? definition.Normal : TransformDirection(definition.Normal, placement);
                var points = placement == null ? definition.Points : definition.Points.Select(p => Transform(p, placement)).ToArray();
                if (normal == null || points.Any(p => p == null)) throw new InvalidOperationException("Không chuyển được Sketch sang hệ tọa độ Assembly.");
                string scope = occurrence ?? "";
                if (document is PartDoc)
                {
                    int separator = scope.LastIndexOf('/');
                    scope = separator < 0 ? "" : scope.Substring(0, separator);
                }
                layouts.Add(new StudLayout { Label = label, Owner = occurrence, Scope = scope, Points = points, Normal = normal });
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidOperationException)
            {
                result.Incomplete++;
                Debug.WriteLine("[CHECK STUD LAYOUT] " + label + ": " + ex.Message);
            }
        }

        private LayoutDefinition ReadLayoutDefinition(ModelDoc2 document, string configuration)
        {
            var feature = (document is AssemblyDoc assembly ? assembly.FeatureByName(LayoutSketchName)
                : (document as PartDoc)?.FeatureByName(LayoutSketchName)) as Feature;
            if (feature == null || !string.Equals(feature.Name, LayoutSketchName, StringComparison.OrdinalIgnoreCase)) return null;

            var suppressed = feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration, new[] { configuration }) as bool[];
            if (suppressed?.FirstOrDefault() == true) return null;
            if (!string.Equals(document.ConfigurationManager.ActiveConfiguration?.Name, configuration, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Cấu hình đang tải của Sketch khác cấu hình dùng trong Assembly.");

            var sketch = feature.GetSpecificFeature2() as Sketch;
            var sketchToModel = sketch?.ModelToSketchTransform?.Inverse() as MathTransform;
            if (sketch == null || sketch.Is3D() || sketchToModel == null)
                throw new InvalidOperationException("Cần Sketch bố trí phẳng để chiếu điểm lên rãnh.");
            var normal = TransformDirection(new[] { 0.0, 0.0, 1.0 }, sketchToModel);
            var points = new List<double[]>();
            foreach (var point in Objects(sketch.GetSketchPoints2()).OfType<SketchPoint>())
            {
                var position = Transform(new[] { point.X, point.Y, point.Z }, sketchToModel);
                if (position == null) throw new InvalidOperationException("Không đọc được tọa độ điểm Sketch.");
                if (!points.Any(existing => Distance(existing, position) <= OpeningToleranceM)) points.Add(position);
            }
            if (points.Count == 0 || normal == null) throw new InvalidOperationException("Sketch không có điểm bố trí hợp lệ.");
            return new LayoutDefinition { Points = points.ToArray(), Normal = normal };
        }

        private void CheckLayouts(List<StudLayout> layouts, List<Occurrence> occurrences,
            Dictionary<Occurrence, List<SlottedFace>> openingCache, Result result, Action checkpoint)
        {
            foreach (var layout in layouts)
            {
                checkpoint?.Invoke();
                var origin = layout.Points[0];
                var longest = layout.Points.OrderByDescending(point => Distance(origin, point)).First();
                var rowAxis = Unit(Difference(longest, origin));
                var acrossAxis = rowAxis == null ? null : Unit(Cross(layout.Normal, rowAxis));
                if (acrossAxis == null || layout.Points.Any(point => Math.Abs(Dot(Difference(point, origin), acrossAxis)) > LayoutRowToleranceM))
                {
                    MarkLayoutUnverified(layout, result, "Sketch cần ít nhất hai điểm theo một hàng thẳng.");
                    continue;
                }

                var row = layout.Points.OrderBy(point => Dot(point, rowAxis)).ToArray();
                var stations = row.Select(point => Dot(point, rowAxis)).ToArray();
                double maxStationShift = stations.Skip(1).Zip(stations, (next, previous) => next - previous).Min() * 0.5;
                double plane = Dot(origin, layout.Normal);
                var matches = new List<SlotRowMatch>();
                string scopePrefix = layout.Scope.Length == 0 ? "" : layout.Scope + "/";
                foreach (var target in occurrences)
                {
                    if (target.Name == layout.Owner || !target.Name.StartsWith(scopePrefix, StringComparison.OrdinalIgnoreCase) ||
                        !CanReachLayout(target.Bounds, layout.Normal, rowAxis, plane, stations, maxStationShift)) continue;
                    checkpoint?.Invoke();
                    var faces = GetSlottedFaces(target, openingCache, result, checkpoint);
                    foreach (var face in faces)
                    {
                        double cosine = Dot(face.Normal, layout.Normal);
                        if (Math.Abs(cosine) < ParallelPlaneCosine) continue;
                        var facePoint = face.Openings[0].Center;
                        double depth = row.Max(point => Math.Abs(Dot(Difference(facePoint, point), face.Normal) / cosine));
                        if (depth > LayoutStudReachM + OpeningToleranceM) continue;
                        var openings = face.Openings.OrderBy(opening => Dot(opening.Center, acrossAxis)).ToArray();
                        for (int start = 0; start < openings.Length;)
                        {
                            int end = start + 1;
                            double across = Dot(openings[start].Center, acrossAxis);
                            while (end < openings.Length && Dot(openings[end].Center, acrossAxis) - across <= LayoutRowToleranceM) end++;
                            if (end - start >= stations.Length)
                                MatchSlotStations(target, face.Normal, depth, openings.Skip(start).Take(end - start), rowAxis,
                                    stations, maxStationShift, matches);
                            start = end;
                        }
                    }
                }

                var match = ChooseSlotRow(matches, layout.Normal);
                if (match == null)
                {
                    MarkLayoutUnverified(layout, result, matches.Count == 0 ? "Không ghép được đủ vị trí dọc hàng rãnh."
                        : "Có nhiều hàng rãnh cùng khớp vị trí dọc hàng.");
                    continue;
                }

                Debug.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "[CHECK STUD LAYOUT] source={0} target={1} points={2} stationShiftMm={3:F3} faceGapMm={4:F3}",
                    layout.Label, match.Target.Name, row.Length, match.StationShift * 1000.0, match.PlaneDistance * 1000.0));
                for (int i = 0; i < row.Length; i++) CheckLayoutPoint(layout, row[i], match, i, result);
            }
        }

        private static bool CanReachLayout(double[] bounds, double[] normal, double[] rowAxis, double plane, double[] stations, double maxShift)
        {
            if (bounds == null) return true;
            ProjectionRange(bounds, normal, out double near, out double far);
            if (plane < near - LayoutStudReachM - BoundsPad || plane > far + LayoutStudReachM + BoundsPad) return false;
            ProjectionRange(bounds, rowAxis, out near, out far);
            return far - near + LayoutRowToleranceM >= stations[stations.Length - 1] - stations[0] &&
                near <= stations[0] + maxShift + BoundsPad && far >= stations[stations.Length - 1] - maxShift - BoundsPad;
        }

        private static void ProjectionRange(double[] bounds, double[] direction, out double min, out double max)
        {
            min = max = 0;
            for (int i = 0; i < 3; i++)
            {
                double first = bounds[i] * direction[i], second = bounds[i + 3] * direction[i];
                min += Math.Min(first, second);
                max += Math.Max(first, second);
            }
        }

        private List<SlottedFace> GetSlottedFaces(Occurrence target, Dictionary<Occurrence, List<SlottedFace>> cache,
            Result result, Action checkpoint)
        {
            if (cache.TryGetValue(target, out var faces)) return faces;
            try { faces = ReadSlottedFaces(target, checkpoint); }
            catch (COMException ex)
            {
                Debug.WriteLine("[CHECK STUD] Không đọc được biên rãnh: " + target.Name + " " + ex.Message);
                faces = new List<SlottedFace>();
                result.Incomplete++;
            }
            cache.Add(target, faces);
            return faces;
        }

        private List<SlottedFace> ReadSlottedFaces(Occurrence target, Action checkpoint)
        {
            object bodyInfo;
            var result = new List<SlottedFace>();
            foreach (var body in Objects(target.Component.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo)).OfType<Body2>())
            foreach (var face in Objects(body.GetFaces()).OfType<Face2>())
            {
                checkpoint?.Invoke();
                if (!((face.GetSurface() as Surface)?.IsPlane() ?? false)) continue;
                var openings = new List<SlotOpening>();
                foreach (var loop in Objects(face.GetLoops()).OfType<Loop2>())
                {
                    var opening = ReadSlotOpening(loop, target.Placement);
                    if (opening != null) openings.Add(opening);
                }
                if (openings.Count == 0) continue;
                var normal = TransformDirection(Doubles(face.Normal, 3), target.Placement);
                if (normal != null) result.Add(new SlottedFace { Normal = normal, Openings = openings });
            }
            return result;
        }

        private SlotOpening ReadSlotOpening(Loop2 loop, MathTransform placement)
        {
            // A straight slot is a closed inner loop of two parallel sides and two equal semicircles.
            if (loop.IsOuter() || loop.GetEdgeCount() != 4) return null;
            var arcs = new List<double[]>(2);
            var lines = new List<double>(2);
            foreach (var edge in Objects(loop.GetEdges()).OfType<Edge>())
            {
                var curve = edge.GetCurve() as Curve;
                var limits = edge.GetCurveParams3();
                if (curve == null || limits == null) return null;
                double length = Math.Abs(curve.GetLength3(limits.UMinValue, limits.UMaxValue));
                if (curve.IsLine()) lines.Add(length);
                else if (curve.IsCircle())
                {
                    var circle = Doubles(curve.CircleParams, 7);
                    if (circle == null || circle[6] <= MinLength || !(Math.Abs(length - Math.PI * circle[6]) <= OpeningToleranceM)) return null;
                    arcs.Add(circle);
                }
            }
            if (arcs.Count != 2 || lines.Count != 2 || Math.Abs(arcs[0][6] - arcs[1][6]) > OpeningToleranceM) return null;
            var a = arcs[0].Take(3).ToArray();
            var b = arcs[1].Take(3).ToArray();
            double span = Distance(a, b);
            if (span <= MinLength || lines.Any(length => !(Math.Abs(length - span) <= OpeningToleranceM))) return null;
            a = Transform(a, placement);
            b = Transform(b, placement);
            if (a == null || b == null) return null;
            return new SlotOpening { FirstEnd = a, SecondEnd = b, Center = MoveAlong(a, Difference(b, a), 0.5), Radius = arcs[0][6] };
        }

        private static void MatchSlotStations(Occurrence target, double[] normal, double depth, IEnumerable<SlotOpening> openings,
            double[] axis, double[] stations, double maxShift, List<SlotRowMatch> matches)
        {
            var ordered = openings.Select(slot => new { Slot = slot, Station = Dot(slot.Center, axis) })
                .OrderBy(item => item.Station).ToArray();
            for (int start = 0; start <= ordered.Length - stations.Length; start++)
            {
                double shift = ordered[start].Station - stations[0];
                // Pair stations by spacing along the row. A common phase shift is allowed, and is retained for the fit measurement.
                if (Math.Abs(shift) > maxShift + LayoutRowToleranceM) continue;
                var selected = new SlotOpening[stations.Length];
                selected[0] = ordered[start].Slot;
                int current = start + 1;
                int point = 1;
                for (; point < stations.Length; point++)
                {
                    double expected = stations[point] + shift;
                    while (current < ordered.Length && ordered[current].Station < expected - LayoutRowToleranceM) current++;
                    if (current == ordered.Length || ordered[current].Station > expected + LayoutRowToleranceM) break;
                    selected[point] = ordered[current++].Slot;
                }
                if (point == stations.Length)
                    matches.Add(new SlotRowMatch { Target = target, Normal = normal, Openings = selected, StationShift = shift, PlaneDistance = depth });
            }
        }

        private static SlotRowMatch ChooseSlotRow(List<SlotRowMatch> matches, double[] normal)
        {
            if (matches.Count == 0) return null;
            double bestShift = matches.Min(match => Math.Abs(match.StationShift));
            var best = matches.Where(match => Math.Abs(match.StationShift) <= bestShift + LayoutRowToleranceM)
                .OrderBy(match => match.PlaneDistance).ToArray();
            // Two mouths of the same through-slot give the same footprint. Prefer the nearer mouth.
            return best.Skip(1).All(other => SameSlotFootprint(best[0], other, normal)) ? best[0] : null;
        }

        private static bool SameSlotFootprint(SlotRowMatch first, SlotRowMatch other, double[] normal)
        {
            if (first.Target != other.Target) return false;
            return first.Openings.Zip(other.Openings, (a, b) =>
            {
                var delta = Difference(a.Center, b.Center);
                var firstSpine = Difference(a.SecondEnd, a.FirstEnd);
                var otherSpine = Difference(b.SecondEnd, b.FirstEnd);
                return Math.Abs(a.Radius - b.Radius) <= OpeningToleranceM &&
                    Length(MoveAlong(delta, normal, -Dot(delta, normal))) <= OpeningToleranceM &&
                    Math.Min(Length(Difference(firstSpine, otherSpine)), Length(MoveAlong(firstSpine, otherSpine, 1))) <= OpeningToleranceM;
            }).All(equal => equal);
        }

        private static void CheckLayoutPoint(StudLayout layout, double[] point, SlotRowMatch match, int index, Result result)
        {
            var slot = match.Openings[index];
            double depth = Dot(Difference(slot.Center, point), match.Normal) / Dot(layout.Normal, match.Normal);
            var projected = MoveAlong(point, layout.Normal, depth);
            var spine = Difference(slot.SecondEnd, slot.FirstEnd);
            double along = Math.Max(0, Math.Min(1, Dot(Difference(projected, slot.FirstEnd), spine) / Dot(spine, spine)));
            var nearest = MoveAlong(slot.FirstEnd, spine, along);
            var offset = Difference(projected, nearest);
            double distance = Length(offset);
            // The capsule opening is the spine widened by the end radius. The stud uses 2.5 mm of that width.
            double outside = distance + LayoutStudRadiusM - slot.Radius;
            result.LayoutPointsChecked++;
            Debug.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "[CHECK STUD LAYOUT POINT] target={0} index={1} projectedMm=({2:F3},{3:F3},{4:F3}) distanceToSpineMm={5:F3} outsideSlotMm={6:F3}",
                match.Target.Name, index + 1, projected[0] * 1000.0, projected[1] * 1000.0, projected[2] * 1000.0,
                distance * 1000.0, outside * 1000.0));
            if (outside <= MinLength) return;

            var edgeDirection = Unit(offset) ?? Unit(Cross(match.Normal, spine));
            result.Issues.Add(new Issue
            {
                Source = "Điểm " + (index + 1),
                Target = ShortName(match.Target.Component),
                Detail = layout.Label + " → " + match.Target.Name,
                Radius = LayoutStudRadiusM,
                OutsideSlotMm = outside * 1000.0,
                Center = MoveAlong(nearest, edgeDirection, slot.Radius),
                ProjectedLayoutPoint = projected
            });
        }

        private static void MarkLayoutUnverified(StudLayout layout, Result result, string reason)
        {
            result.LayoutPointsUnverified += layout.Points.Length;
            Debug.WriteLine("[CHECK STUD LAYOUT] Chưa xác minh " + layout.Label + ": " + reason);
        }

        private double[] TransformDirection(double[] direction, MathTransform transform)
        {
            if (direction == null) return null;
            var vector = math.CreateVector(direction) as MathVector;
            return Unit(Doubles((vector?.MultiplyTransform(transform) as MathVector)?.ArrayData, 3));
        }

        private static double[] Difference(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        private static double[] MoveAlong(double[] point, double[] direction, double distance) =>
            new[] { point[0] + direction[0] * distance, point[1] + direction[1] * distance, point[2] + direction[2] * distance };
        private static double Distance(double[] a, double[] b) => Length(Difference(a, b));
        private static double Length(double[] vector) => Math.Sqrt(Dot(vector, vector));
        private static double[] Unit(double[] vector)
        {
            if (vector == null) return null;
            double length = Length(vector);
            return length > MinLength ? new[] { vector[0] / length, vector[1] / length, vector[2] / length } : null;
        }

        private static double[] Cross(double[] a, double[] b) =>
            new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
    }
}
