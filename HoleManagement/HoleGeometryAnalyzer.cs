using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.HoleManagement
{
    internal sealed class HoleGeometry
    {
        public int Count;
        public double? DiameterMm;
        public double? SlotLengthMm;
    }

    internal static class HoleGeometryAnalyzer
    {
        public static HoleGeometry Analyze(Feature feature, HoleFeatureKind kind)
        {
            if (kind == HoleFeatureKind.Simple)
            {
                try
                {
                    var data = feature.GetDefinition() as SimpleHoleFeatureData2;
                    double? liveFaceDia = TryGetSmallestFullCylinderDiameterMm(feature);
                    double? dataDia = data != null ? ToPositiveMm(SafeReadPositiveMeters(() => data.Diameter)) : null;
                    double? diameterMm = liveFaceDia ?? dataDia;
                    if (diameterMm.HasValue)
                    {
                        int count = ResolveFeaturePhysicalCount(feature, 1, diameterMm, null);
                        return new HoleGeometry { Count = count, DiameterMm = diameterMm };
                    }
                }
                catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Simple hole data failed: " + ex.Message); }
            }
            if (kind == HoleFeatureKind.Wizard)
            {
                try
                {
                    var data = feature.GetDefinition() as WizardHoleFeatureData2;
                    if (data != null)
                    {
                        int points = 1;
                        try { points = data.GetSketchPointCount(); }
                        catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Wizard sketch point count failed: " + ex.Message); }
                        string wizardType = "";
                        try { wizardType = Enum.GetName(typeof(swWzdHoleTypes_e), data.Type) ?? ""; }
                        catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Wizard type unavailable: " + ex.Message); }
                        bool isSlotWizard = wizardType.IndexOf("Slot", StringComparison.OrdinalIgnoreCase) >= 0;

                        double? liveFaceDia = isSlotWizard ? null : TryGetSmallestFullCylinderDiameterMm(feature);
                        double? dataDia = TryReadWizardDiameterMm(data, wizardType);
                        double? diameterMm = liveFaceDia ?? dataDia;
                        double? slotLengthMm = null;

                        if (isSlotWizard)
                        {
                            double slotLength = SafeReadPositiveMeters(() => data.Length);
                            if (diameterMm.HasValue && slotLength > 0 && slotLength * 1000.0 > diameterMm.Value)
                                slotLengthMm = slotLength * 1000.0;
                            if (!diameterMm.HasValue || !slotLengthMm.HasValue)
                            {
                                HoleGeometry faceGeometry = AnalyzeFacesAndSketchSlots(feature);
                                if (faceGeometry != null)
                                {
                                    if (!diameterMm.HasValue) diameterMm = faceGeometry.DiameterMm;
                                    if (!slotLengthMm.HasValue && faceGeometry.SlotLengthMm.HasValue)
                                        slotLengthMm = faceGeometry.SlotLengthMm;
                                }
                            }
                        }

                        int count = ResolveFeaturePhysicalCount(feature, Math.Max(1, points), diameterMm, slotLengthMm);
                        Debug.WriteLine("[HOLE FAMILY] Wizard=" + feature.Name + ", WzdType=" + wizardType +
                            ", FaceDia=" + liveFaceDia + ", DataDia=" + dataDia +
                            ", SlotLength=" + slotLengthMm + ", Points=" + points + ", Count=" + count);
                        return new HoleGeometry
                        {
                            Count = count,
                            DiameterMm = diameterMm,
                            SlotLengthMm = slotLengthMm
                        };
                    }
                }
                catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Wizard geometry failed: " + ex.Message); }
            }

            if (kind != HoleFeatureKind.CutCandidate && kind != HoleFeatureKind.Simple &&
                kind != HoleFeatureKind.Wizard) return null;
            return AnalyzeFacesAndSketchSlots(feature);
        }

        private static HoleGeometry AnalyzeFacesAndSketchSlots(Feature feature)
        {
            var spans = new Dictionary<string, double>(StringComparer.Ordinal);
            var radii = new Dictionary<string, double>(StringComparer.Ordinal);
            var cylinders = new Dictionary<string, double[]>(StringComparer.Ordinal);
            try
            {
                var faces = feature.GetFaces() as Array;
                if (faces != null)
                    foreach (object item in faces)
                    {
                        var face = item as Face2;
                        var surface = face == null ? null : face.GetSurface() as Surface;
                        if (surface == null || !surface.IsCylinder()) continue;
                        var cylinder = surface.CylinderParams as double[];
                        var uv = face.GetUVBounds() as double[];
                        if (cylinder == null || cylinder.Length < 7 || uv == null || uv.Length < 4) continue;
                        double angle = Math.Abs(uv[1] - uv[0]);
                        if (angle < 0.01) continue;
                        double x = cylinder[0], y = cylinder[1], z = cylinder[2];
                        double dx = cylinder[3], dy = cylinder[4], dz = cylinder[5];
                        double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (length < 1e-9 || cylinder[6] <= 0) continue;
                        dx /= length; dy /= length; dz /= length;
                        if (dx < -1e-9 || (Math.Abs(dx) < 1e-9 && dy < -1e-9) ||
                            (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9 && dz < 0))
                        { dx = -dx; dy = -dy; dz = -dz; }
                        double along = x * dx + y * dy + z * dz;
                        string key = Round(dx) + "/" + Round(dy) + "/" + Round(dz) + "/" +
                            Round(x - along * dx) + "/" + Round(y - along * dy) + "/" + Round(z - along * dz);
                        double diameterMm = 2000.0 * cylinder[6];
                        string circleKey = key + "/" + Round(cylinder[6]);
                        double old;
                        spans.TryGetValue(circleKey, out old);
                        spans[circleKey] = old + angle;
                        radii[circleKey] = diameterMm;
                        cylinders[circleKey] = new[] { x - along * dx, y - along * dy,
                            z - along * dz, dx, dy, dz, cylinder[6] };
                    }
            }
            catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Cylinder analysis failed: " + ex.Message); }
            var axes = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var entry in spans)
            {
                // A split circular wall may have several faces; slot ends remain partial circles.
                if (entry.Value < 5.9) continue;
                int lastSlash = entry.Key.LastIndexOf('/');
                string axisKey = entry.Key.Substring(0, lastSlash);
                double old;
                double diameter = radii[entry.Key];
                if (!axes.TryGetValue(axisKey, out old) || diameter < old) axes[axisKey] = diameter;
            }
            // SketchSlot keeps the original pairing when several slots are close together.
            // Pair cylindrical ends only for slots drawn from ordinary arcs and lines.
            var slots = ReadSketchSlots(feature);
            var partial = new List<string>();
            foreach (var entry in spans)
                if (entry.Value >= 2.7 && entry.Value <= 3.6) partial.Add(entry.Key);
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (slots.Count == 0) foreach (string firstKey in partial)
            {
                if (used.Contains(firstKey)) continue;
                double[] firstCylinder = cylinders[firstKey];
                string bestKey = null;
                double bestDistance = double.MaxValue;
                foreach (string secondKey in partial)
                {
                    if (secondKey == firstKey || used.Contains(secondKey)) continue;
                    double[] secondCylinder = cylinders[secondKey];
                    if (Math.Abs(firstCylinder[6] - secondCylinder[6]) > 0.00005 ||
                        firstCylinder[3] * secondCylinder[3] + firstCylinder[4] * secondCylinder[4] +
                        firstCylinder[5] * secondCylinder[5] < 0.999) continue;
                    double distance = Math.Sqrt(Math.Pow(firstCylinder[0] - secondCylinder[0], 2) +
                        Math.Pow(firstCylinder[1] - secondCylinder[1], 2) +
                        Math.Pow(firstCylinder[2] - secondCylinder[2], 2));
                    if (distance < 0.00001 || distance >= bestDistance) continue;
                    bestDistance = distance;
                    bestKey = secondKey;
                }
                if (bestKey == null) continue;
                used.Add(firstKey);
                used.Add(bestKey);
                slots.Add(new HoleGeometry { Count = 1, DiameterMm = 2000.0 * firstCylinder[6],
                    SlotLengthMm = 1000.0 * (bestDistance + 2.0 * firstCylinder[6]) });
            }
            if (slots.Count > 0)
            {
                if (axes.Count > 0 || slots.Exists(slot =>
                    Math.Abs(slot.DiameterMm.Value - slots[0].DiameterMm.Value) > 0.05 ||
                    Math.Abs(slot.SlotLengthMm.Value - slots[0].SlotLengthMm.Value) > 0.05))
                {
                    Debug.WriteLine("[HOLE FAMILY] Mixed hole/slot sizes in one feature: " + feature.Name);
                    return null;
                }
                return new HoleGeometry { Count = slots.Count, DiameterMm = slots[0].DiameterMm,
                    SlotLengthMm = slots[0].SlotLengthMm };
            }
            if (axes.Count == 0) return null;
            double first = double.MaxValue;
            foreach (double value in axes.Values) first = Math.Min(first, value);
            return new HoleGeometry { Count = axes.Count, DiameterMm = first };
        }

        private static double? TryGetSmallestFullCylinderDiameterMm(Feature feature)
        {
            if (feature == null) return null;
            try
            {
                Array rawFaces = feature.GetFaces() as Array;
                if (rawFaces == null || rawFaces.Length == 0) return null;

                var clusters = new List<AxisCluster>();
                foreach (object item in rawFaces)
                {
                    Face2 face = item as Face2;
                    if (face == null) continue;
                    try
                    {
                        Surface surface = face.GetSurface() as Surface;
                        if (surface == null || !surface.IsCylinder()) continue;
                        double[] cylinder = surface.CylinderParams as double[];
                        double[] uv = face.GetUVBounds() as double[];
                        if (cylinder == null || cylinder.Length < 7 || uv == null || uv.Length < 4 ||
                            cylinder[6] <= 0)
                            continue;
                        double angle = Math.Abs(uv[1] - uv[0]);
                        if (angle < 0.01) continue;
                        double dx, dy, dz;
                        if (!TryNormalizeDirection(cylinder[3], cylinder[4], cylinder[5], out dx, out dy, out dz))
                            continue;
                        AxisCluster cluster = FindOrAddAxisCluster(clusters,
                            cylinder[0], cylinder[1], cylinder[2], dx, dy, dz);
                        cluster.AddCylinderSpan(cylinder[6], angle);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[HOLE FAMILY] Live face diameter skipped: " + ex.Message);
                    }
                }

                double minDiameterMm = double.MaxValue;
                foreach (AxisCluster cluster in clusters)
                {
                    double axisMin = double.MaxValue;
                    foreach (SpanLayer layer in cluster.CylinderSpans)
                    {
                        if (layer.Span >= 5.9)
                            axisMin = Math.Min(axisMin, 2000.0 * layer.KeyValue);
                    }
                    if (axisMin < minDiameterMm)
                        minDiameterMm = axisMin;
                }
                return minDiameterMm < double.MaxValue ? (double?)minDiameterMm : null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE FAMILY] Live face diameter failed: " + ex.Message);
                return null;
            }
        }

        private static double? TryReadWizardDiameterMm(WizardHoleFeatureData2 data, string wizardType)
        {
            if (data == null) return null;
            bool isTap = wizardType.IndexOf("Tap", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isThru = wizardType.IndexOf("Thru", StringComparison.OrdinalIgnoreCase) >= 0;
            double meters;
            if (isTap)
            {
                meters = FirstPositiveMeters(
                    isThru ? (Func<double>)(() => data.ThruTapDrillDiameter) : () => data.TapDrillDiameter,
                    isThru ? (Func<double>)(() => data.TapDrillDiameter) : () => data.ThruTapDrillDiameter,
                    () => data.MinorDiameter,
                    () => data.HoleDiameter,
                    () => data.ThruHoleDiameter,
                    () => data.Diameter,
                    () => data.ThreadDiameter);
            }
            else
            {
                meters = FirstPositiveMeters(
                    () => data.HoleDiameter,
                    () => data.ThruHoleDiameter,
                    () => data.Diameter,
                    () => data.TapDrillDiameter,
                    () => data.ThruTapDrillDiameter);
            }
            return ToPositiveMm(meters);
        }

        private static double FirstPositiveMeters(params Func<double>[] getters)
        {
            foreach (Func<double> getter in getters)
            {
                double value = SafeReadPositiveMeters(getter);
                if (value > 0) return value;
            }
            return 0;
        }

        private static double SafeReadPositiveMeters(Func<double> getter)
        {
            try
            {
                double value = getter();
                return !double.IsNaN(value) && !double.IsInfinity(value) && value > 0 ? value : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static double? ToPositiveMm(double meters)
        {
            return meters > 0 ? (double?)(meters * 1000.0) : null;
        }

        private static List<HoleGeometry> ReadSketchSlots(Feature feature)
        {
            var result = new List<HoleGeometry>();
            try
            {
                for (Feature sub = feature.GetFirstSubFeature() as Feature; sub != null;
                    sub = sub.GetNextSubFeature() as Feature)
                {
                    Sketch sketch = sub.GetSpecificFeature2() as Sketch;
                    if (sketch == null) continue;
                    Array items = sketch.GetSketchSlots() as Array;
                    if (items == null) continue;
                    foreach (object item in items)
                    {
                        SketchSlot slot = item as SketchSlot;
                        if (slot == null || slot.CreationType !=
                            (int)swSketchSlotCreationType_e.swSketchSlotCreationType_line || slot.Width <= 0)
                            continue;
                        double length = slot.Length + (slot.LengthType ==
                            (int)swSketchSlotLengthType_e.swSketchSlotLengthType_CenterCenter ? slot.Width : 0);
                        if (length <= slot.Width) continue;
                        result.Add(new HoleGeometry { Count = 1, DiameterMm = slot.Width * 1000.0,
                            SlotLengthMm = length * 1000.0 });
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Sketch slot analysis failed: " + ex.Message); }
            return result;
        }

        // A face pattern can select only one hole from a Cut-Extrude that created
        // several holes. Count the selected cylindrical walls, not every hole in
        // the owning feature.
        public static int CountSelectedFaces(IEnumerable<Face2> faces, HoleGeometry root)
        {
            if (root == null) return 0;
            var spans = new Dictionary<string, double>(StringComparer.Ordinal);
            var cylinders = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (Face2 face in faces)
            {
                try
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface == null || !surface.IsCylinder()) continue;
                    double[] cylinder = surface.CylinderParams as double[];
                    double[] uv = face.GetUVBounds() as double[];
                    if (cylinder == null || cylinder.Length < 7 || uv == null || uv.Length < 4 ||
                        cylinder[6] <= 0) continue;
                    double dx = cylinder[3], dy = cylinder[4], dz = cylinder[5];
                    double norm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (norm < 1e-9) continue;
                    dx /= norm; dy /= norm; dz /= norm;
                    if (dx < -1e-9 || (Math.Abs(dx) < 1e-9 && dy < -1e-9) ||
                        (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9 && dz < 0))
                    { dx = -dx; dy = -dy; dz = -dz; }
                    double along = cylinder[0] * dx + cylinder[1] * dy + cylinder[2] * dz;
                    double x = cylinder[0] - along * dx;
                    double y = cylinder[1] - along * dy;
                    double z = cylinder[2] - along * dz;
                    string key = Round(dx) + "/" + Round(dy) + "/" + Round(dz) + "/" +
                        Round(x) + "/" + Round(y) + "/" + Round(z) + "/" + Round(cylinder[6]);
                    double old;
                    spans.TryGetValue(key, out old);
                    spans[key] = old + Math.Abs(uv[1] - uv[0]);
                    cylinders[key] = new[] { x, y, z, dx, dy, dz, cylinder[6] };
                }
                catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Selected face skipped: " + ex.Message); }
            }
            if (!root.SlotLengthMm.HasValue)
            {
                var fullAxes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in spans)
                    if (entry.Value >= 5.9)
                        fullAxes.Add(entry.Key.Substring(0, entry.Key.LastIndexOf('/')));
                return Math.Min(root.Count, fullAxes.Count);
            }
            double expected = (root.SlotLengthMm.Value - root.DiameterMm.GetValueOrDefault()) / 1000.0;
            if (expected <= 0) return 0;
            var partial = new List<string>();
            foreach (var entry in spans)
                if (entry.Value >= 2.7 && entry.Value <= 3.6) partial.Add(entry.Key);
            var used = new HashSet<string>(StringComparer.Ordinal);
            int count = 0;
            foreach (string firstKey in partial)
            {
                if (used.Contains(firstKey)) continue;
                double[] first = cylinders[firstKey];
                foreach (string secondKey in partial)
                {
                    if (secondKey == firstKey || used.Contains(secondKey)) continue;
                    double[] second = cylinders[secondKey];
                    if (Math.Abs(first[6] - second[6]) > 0.00005 ||
                        first[3] * second[3] + first[4] * second[4] + first[5] * second[5] < 0.999)
                        continue;
                    double distance = Math.Sqrt(Math.Pow(first[0] - second[0], 2) +
                        Math.Pow(first[1] - second[1], 2) + Math.Pow(first[2] - second[2], 2));
                    if (Math.Abs(distance - expected) > 0.00005) continue;
                    used.Add(firstKey);
                    used.Add(secondKey);
                    count++;
                    break;
                }
            }
            return Math.Min(root.Count, count);
        }

        private static int ResolveFeaturePhysicalCount(Feature feature, int fallbackCount,
            double? expectedDiameterMm, double? expectedSlotLengthMm)
        {
            if (feature == null) return fallbackCount;
            try
            {
                Array rawFaces = feature.GetFaces() as Array;
                if (rawFaces == null || rawFaces.Length == 0)
                {
                    try
                    {
                        if (feature.GetFaceCount() == 0) return 0;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[HOLE FAMILY] GetFaceCount failed: " + ex.Message);
                    }
                    return fallbackCount;
                }

                var faces = new List<Face2>(rawFaces.Length);
                foreach (object item in rawFaces)
                {
                    Face2 face = item as Face2;
                    if (face != null) faces.Add(face);
                }
                if (faces.Count == 0) return fallbackCount;

                int physical = CountPhysicalHolesFromFaces(faces, expectedDiameterMm, expectedSlotLengthMm,
                    true, false, false);
                return physical > 0 ? physical : fallbackCount;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE FAMILY] Feature face count failed: " + ex.Message);
                return fallbackCount;
            }
        }

        public static int CountPhysicalHolesFromFaces(IEnumerable<Face2> faces,
            double? expectedDiameterMm, double? expectedSlotLengthMm,
            bool includeCones, bool requireConcaveCylinder, bool filterByExpectedDiameter)
        {
            if (faces == null) return 0;
            bool isSlot = expectedSlotLengthMm.HasValue && expectedDiameterMm.HasValue &&
                expectedSlotLengthMm.Value > expectedDiameterMm.Value;
            var clusters = new List<AxisCluster>();

            foreach (Face2 face in faces)
            {
                if (face == null) continue;
                try
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface == null) continue;
                    double[] uv = face.GetUVBounds() as double[];
                    if (uv == null || uv.Length < 4) continue;
                    double angle = Math.Abs(uv[1] - uv[0]);
                    if (angle < 0.01) continue;

                    if (surface.IsCylinder())
                    {
                        if (requireConcaveCylinder && !SafeFaceInSurfaceSense(face)) continue;
                        double[] cylinder = surface.CylinderParams as double[];
                        if (cylinder == null || cylinder.Length < 7 || cylinder[6] <= 0) continue;
                        double diameterMm = 2000.0 * cylinder[6];
                        if (filterByExpectedDiameter && expectedDiameterMm.HasValue &&
                            Math.Abs(diameterMm - expectedDiameterMm.Value) > 0.15)
                            continue;

                        double dx, dy, dz;
                        if (!TryNormalizeDirection(cylinder[3], cylinder[4], cylinder[5], out dx, out dy, out dz))
                            continue;
                        AxisCluster cluster = FindOrAddAxisCluster(clusters,
                            cylinder[0], cylinder[1], cylinder[2], dx, dy, dz);
                        cluster.AddCylinderSpan(cylinder[6], angle);
                        if (isSlot && angle <= 3.6)
                            AccumulateOutward(cluster, surface, uv, angle);
                    }
                    else if (includeCones && surface.IsCone())
                    {
                        double[] cone = SafeConeParams(surface);
                        if (cone == null || cone.Length < 8) continue;
                        double dx, dy, dz;
                        if (!TryNormalizeDirection(cone[3], cone[4], cone[5], out dx, out dy, out dz))
                            continue;
                        AxisCluster cluster = FindOrAddAxisCluster(clusters,
                            cone[0], cone[1], cone[2], dx, dy, dz);
                        cluster.AddConeSpan(Math.Abs(cone[7]), angle);
                        if (isSlot && angle <= 3.6)
                            AccumulateOutward(cluster, surface, uv, angle);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[HOLE FAMILY] Physical hole face skipped: " + ex.Message);
                }
            }

            if (!isSlot)
            {
                int fullCount = 0;
                foreach (AxisCluster cluster in clusters)
                {
                    bool hasFullCylinder = cluster.HasCylinderSpan(5.9, null, 0);
                    bool hasFullCone = includeCones && !filterByExpectedDiameter && cluster.HasConeSpan(5.9);
                    if (hasFullCylinder || hasFullCone) fullCount++;
                }
                return fullCount;
            }

            var endCandidates = new List<AxisCluster>();
            foreach (AxisCluster cluster in clusters)
            {
                bool matchesCylinder = cluster.HasCylinderSpan(2.7, expectedDiameterMm.Value, 0.2);
                bool matchesCone = includeCones && !filterByExpectedDiameter && cluster.HasConeSpan(2.7);
                if (matchesCylinder || matchesCone)
                    endCandidates.Add(cluster);
            }

            double expectedCenterDistM = (expectedSlotLengthMm.Value - expectedDiameterMm.Value) / 1000.0;
            int slotCount = CountSlotPairs(endCandidates, expectedCenterDistM, false);
            if (slotCount == 0 && expectedSlotLengthMm.Value > expectedDiameterMm.Value)
                slotCount = CountSlotPairs(endCandidates, expectedSlotLengthMm.Value / 1000.0, true);
            return slotCount;
        }

        private sealed class SpanLayer
        {
            public double KeyValue;
            public double Span;
        }

        private sealed class AxisCluster
        {
            public double AnchorX, AnchorY, AnchorZ;
            public double DirX, DirY, DirZ;
            public readonly List<SpanLayer> CylinderSpans = new List<SpanLayer>();
            public readonly List<SpanLayer> ConeSpans = new List<SpanLayer>();
            public double OutwardX, OutwardY, OutwardZ;

            public void AddCylinderSpan(double radiusM, double angle)
            {
                foreach (SpanLayer layer in CylinderSpans)
                {
                    if (Math.Abs(layer.KeyValue - radiusM) <= 0.00005)
                    {
                        layer.Span += angle;
                        return;
                    }
                }
                CylinderSpans.Add(new SpanLayer { KeyValue = radiusM, Span = angle });
            }

            public void AddConeSpan(double halfAngleRad, double angle)
            {
                foreach (SpanLayer layer in ConeSpans)
                {
                    if (Math.Abs(layer.KeyValue - halfAngleRad) <= 0.02)
                    {
                        layer.Span += angle;
                        return;
                    }
                }
                ConeSpans.Add(new SpanLayer { KeyValue = halfAngleRad, Span = angle });
            }

            public bool HasCylinderSpan(double minSpan, double? expectedDiameterMm, double diameterToleranceMm)
            {
                foreach (SpanLayer layer in CylinderSpans)
                {
                    if (layer.Span < minSpan) continue;
                    if (!expectedDiameterMm.HasValue ||
                        Math.Abs(2000.0 * layer.KeyValue - expectedDiameterMm.Value) <= diameterToleranceMm)
                        return true;
                }
                return false;
            }

            public bool HasConeSpan(double minSpan)
            {
                foreach (SpanLayer layer in ConeSpans)
                    if (layer.Span >= minSpan) return true;
                return false;
            }

            public bool TryGetOutwardUnit(out double ux, out double uy, out double uz)
            {
                double length = Math.Sqrt(OutwardX * OutwardX + OutwardY * OutwardY + OutwardZ * OutwardZ);
                if (length < 0.1)
                {
                    ux = uy = uz = 0;
                    return false;
                }
                ux = OutwardX / length;
                uy = OutwardY / length;
                uz = OutwardZ / length;
                return true;
            }
        }

        private sealed class SlotPairCandidate
        {
            public int First;
            public int Second;
            public double Error;
        }

        private static int CountSlotPairs(List<AxisCluster> candidates, double expectedDistM,
            bool requireOpposingOutward)
        {
            if (candidates.Count < 2 || expectedDistM <= 0.00001) return 0;
            var pairs = new List<SlotPairCandidate>();
            for (int i = 0; i < candidates.Count; i++)
            {
                AxisCluster first = candidates[i];
                double fOx, fOy, fOz;
                bool firstHasOut = first.TryGetOutwardUnit(out fOx, out fOy, out fOz);
                for (int j = i + 1; j < candidates.Count; j++)
                {
                    AxisCluster second = candidates[j];
                    double dotDir = Math.Abs(first.DirX * second.DirX +
                        first.DirY * second.DirY + first.DirZ * second.DirZ);
                    if (dotDir < 0.999) continue;

                    double vx = second.AnchorX - first.AnchorX;
                    double vy = second.AnchorY - first.AnchorY;
                    double vz = second.AnchorZ - first.AnchorZ;
                    double proj = vx * first.DirX + vy * first.DirY + vz * first.DirZ;
                    double px = vx - proj * first.DirX;
                    double py = vy - proj * first.DirY;
                    double pz = vz - proj * first.DirZ;
                    double dist = Math.Sqrt(px * px + py * py + pz * pz);
                    double error = Math.Abs(dist - expectedDistM);
                    if (dist < 0.00001 || error > 0.00015) continue;

                    double sOx, sOy, sOz;
                    bool secondHasOut = second.TryGetOutwardUnit(out sOx, out sOy, out sOz);
                    if (firstHasOut && secondHasOut)
                    {
                        double toBx = px / dist, toBy = py / dist, toBz = pz / dist;
                        double dotA = fOx * toBx + fOy * toBy + fOz * toBz;
                        double dotB = sOx * (-toBx) + sOy * (-toBy) + sOz * (-toBz);
                        if (dotA > -0.5 || dotB > -0.5) continue;
                    }
                    else if (requireOpposingOutward)
                    {
                        continue;
                    }

                    pairs.Add(new SlotPairCandidate { First = i, Second = j, Error = error });
                }
            }

            pairs.Sort((a, b) => a.Error.CompareTo(b.Error));
            var used = new HashSet<int>();
            int count = 0;
            foreach (SlotPairCandidate pair in pairs)
            {
                if (used.Contains(pair.First) || used.Contains(pair.Second)) continue;
                used.Add(pair.First);
                used.Add(pair.Second);
                count++;
            }
            return count;
        }

        private static AxisCluster FindOrAddAxisCluster(List<AxisCluster> clusters,
            double x, double y, double z, double dx, double dy, double dz)
        {
            foreach (AxisCluster existing in clusters)
            {
                double dot = Math.Abs(existing.DirX * dx + existing.DirY * dy + existing.DirZ * dz);
                if (dot < 0.9999) continue;
                double vx = x - existing.AnchorX;
                double vy = y - existing.AnchorY;
                double vz = z - existing.AnchorZ;
                double proj = vx * existing.DirX + vy * existing.DirY + vz * existing.DirZ;
                double px = vx - proj * existing.DirX;
                double py = vy - proj * existing.DirY;
                double pz = vz - proj * existing.DirZ;
                if (px * px + py * py + pz * pz <= 0.00005 * 0.00005)
                    return existing;
            }
            var created = new AxisCluster
            {
                AnchorX = x, AnchorY = y, AnchorZ = z,
                DirX = dx, DirY = dy, DirZ = dz
            };
            clusters.Add(created);
            return created;
        }

        private static void AccumulateOutward(AxisCluster cluster, Surface surface, double[] uv, double weight)
        {
            try
            {
                double[] eval = surface.Evaluate((uv[0] + uv[1]) * 0.5, (uv[2] + uv[3]) * 0.5, 0, 0) as double[];
                if (eval == null || eval.Length < 3) return;
                double vx = eval[0] - cluster.AnchorX;
                double vy = eval[1] - cluster.AnchorY;
                double vz = eval[2] - cluster.AnchorZ;
                double proj = vx * cluster.DirX + vy * cluster.DirY + vz * cluster.DirZ;
                double rx = vx - proj * cluster.DirX;
                double ry = vy - proj * cluster.DirY;
                double rz = vz - proj * cluster.DirZ;
                double length = Math.Sqrt(rx * rx + ry * ry + rz * rz);
                if (length < 1e-9) return;
                cluster.OutwardX += (rx / length) * weight;
                cluster.OutwardY += (ry / length) * weight;
                cluster.OutwardZ += (rz / length) * weight;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE FAMILY] Slot outward evaluate skipped: " + ex.Message);
            }
        }

        private static bool TryNormalizeDirection(double dx, double dy, double dz,
            out double nx, out double ny, out double nz)
        {
            double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (length < 1e-9)
            {
                nx = ny = nz = 0;
                return false;
            }
            nx = dx / length;
            ny = dy / length;
            nz = dz / length;
            if (nx < -1e-9 || (Math.Abs(nx) < 1e-9 && ny < -1e-9) ||
                (Math.Abs(nx) < 1e-9 && Math.Abs(ny) < 1e-9 && nz < 0))
            {
                nx = -nx;
                ny = -ny;
                nz = -nz;
            }
            return true;
        }

        private static bool SafeFaceInSurfaceSense(Face2 face)
        {
            try { return face.FaceInSurfaceSense(); }
            catch { return true; }
        }

        private static double[] SafeConeParams(Surface surface)
        {
            try
            {
                double[] cone2 = surface.ConeParams2 as double[];
                if (cone2 != null && cone2.Length >= 8) return cone2;
            }
            catch
            {
            }
            try
            {
                double[] cone = surface.ConeParams as double[];
                if (cone != null && cone.Length >= 8) return cone;
            }
            catch
            {
            }
            return null;
        }

        public static List<Face2> FilterFacesByDiameter(IEnumerable<Face2> faces,
            double? expectedDiameterMm, bool requireConcaveCylinder)
        {
            var result = new List<Face2>();
            if (faces == null || !expectedDiameterMm.HasValue) return result;
            foreach (Face2 face in faces)
            {
                if (face == null) continue;
                try
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface == null || !surface.IsCylinder()) continue;
                    if (requireConcaveCylinder && !SafeFaceInSurfaceSense(face)) continue;
                    double[] cylinder = surface.CylinderParams as double[];
                    if (cylinder == null || cylinder.Length < 7 || cylinder[6] <= 0) continue;
                    if (Math.Abs(2000.0 * cylinder[6] - expectedDiameterMm.Value) <= 0.15)
                        result.Add(face);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[HOLE FAMILY] Face diameter filter skipped: " + ex.Message);
                }
            }
            return result;
        }

        private static string Round(double value)
        {
            double rounded = Math.Round(value, 4);
            if (Math.Abs(rounded) < 1e-9) rounded = 0;
            return rounded.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }
}
