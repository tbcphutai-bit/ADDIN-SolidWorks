using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands
{
    internal sealed partial class CheckStudInterference
    {
        internal sealed class Result
        {
            public int Studs;
            public int Incomplete;
            public int LayoutPointsChecked;
            public int LayoutPointsUnverified;
            public readonly List<Issue> Issues = new List<Issue>();
        }

        internal sealed class Issue
        {
            public string Source;
            public string Target;
            public double VolumeMm3;
            public double? OutsideSlotMm;
            public string Detail;
            public double[] Center;
            public double[] ProjectedLayoutPoint;
            public double[] StudTip;
            public double[] SlotCenter;
            public double Radius;
        }

        private sealed class Stud
        {
            public string Name;
            public double[] Start;
            public double[] End;
            public double[] Tip;
            public double Radius;
        }

        private sealed class Occurrence
        {
            public Component2 Component;
            public string Name;
            public string Configuration;
            public MathTransform Placement;
            public double[] Bounds;
        }

        private const double BoundsPad = 0.0001;
        private const double MinLength = 0.000001;
        private const double MinVolume = 1e-15;
        internal const string StudFeatureName = "スタッド";
        private readonly IModeler modeler;
        private readonly MathUtility math;

        public CheckStudInterference(ISldWorks app)
        {
            modeler = app.GetModeler() as IModeler;
            math = app.GetMathUtility() as MathUtility;
            if (modeler == null || math == null) throw new InvalidOperationException("Không lấy được bộ kiểm tra hình học SOLIDWORKS.");
        }

        public Result Scan(AssemblyDoc assembly, Action checkpoint = null)
        {
            var result = new Result();
            if (assembly.GetLightWeightComponentCount() > 0) assembly.ResolveAllLightWeightComponents(false);
            var occurrences = new List<Occurrence>();
            var layouts = new List<StudLayout>();
            var layoutCache = new Dictionary<(ModelDoc2, string), LayoutDefinition>();
            var studCache = new Dictionary<string, List<Stud>>(StringComparer.OrdinalIgnoreCase);
            var openingCache = new Dictionary<Occurrence, List<SlottedFace>>();
            var root = (ModelDoc2)assembly;
            CollectLayout(root, root.ConfigurationManager.ActiveConfiguration.Name, null, null, layouts, layoutCache, result);
            foreach (var component in Objects(assembly.GetComponents(false)).OfType<Component2>())
            {
                checkpoint?.Invoke();
                if (component.IsSuppressed() || component.IsEnvelope()) continue;
                var document = component.GetModelDoc2() as ModelDoc2;
                if (document == null) { result.Incomplete++; continue; }
                string occurrence = component.Name2;
                string configuration = component.ReferencedConfiguration;
                CollectLayout(document, configuration, component, occurrence, layouts, layoutCache, result);
                if (document is PartDoc)
                {
                    var placement = component.Transform2;
                    if (placement == null) { result.Incomplete++; continue; }
                    occurrences.Add(new Occurrence { Component = component, Name = occurrence, Configuration = configuration, Placement = placement,
                        Bounds = Doubles(component.GetBox(false, false), 6) });
                }
            }

            foreach (var source in occurrences)
            {
                checkpoint?.Invoke();
                string path = source.Component.GetPathName();
                string key = (string.IsNullOrEmpty(path) ? source.Name : path) + "|" + source.Configuration;
                if (!studCache.TryGetValue(key, out var studs))
                {
                    studs = ReadStuds(source.Component, result, checkpoint);
                    studCache.Add(key, studs);
                }
                var placed = new List<Stud>();
                var collisions = new Dictionary<Occurrence, List<(Stud Shaft, Issue Issue)>>();
                foreach (var stud in studs)
                {
                    var start = Transform(stud.Start, source.Placement);
                    var end = Transform(stud.End, source.Placement);
                    if (start == null || end == null) { result.Incomplete++; continue; }
                    double[] direction = end.Zip(start, (b, a) => b - a).ToArray();
                    double length = Math.Sqrt(Dot(direction, direction));
                    if (length <= MinLength) { result.Incomplete++; continue; }
                    var placedStud = new Stud { Start = start, End = end, Radius = stud.Radius,
                        Tip = stud.Tip == null ? null : Transform(stud.Tip, source.Placement) };
                    placed.Add(placedStud);
                    for (int i = 0; i < 3; i++) direction[i] /= length;
                    var bounds = Enumerable.Range(0, 3).Select(i => Math.Min(start[i], end[i]) - stud.Radius)
                        .Concat(Enumerable.Range(0, 3).Select(i => Math.Max(start[i], end[i]) + stud.Radius)).ToArray();
                    var targets = occurrences.Where(target => target != source && Nearby(bounds, target.Bounds)).ToArray();
                    result.Studs++;
                    if (targets.Length == 0) continue;
                    var shaft = modeler.CreateBodyFromCyl(start.Concat(direction).Concat(new[] { stud.Radius, length }).ToArray()) as Body2;
                    if (shaft == null) { result.Incomplete++; continue; }
                    Body2[] actualSource = null;
                    foreach (var target in targets)
                    {
                        checkpoint?.Invoke();
                        try
                        {
                            var targetBodies = CopyAssemblyBodies(target);
                            var potential = GetOverlap(targetBodies, new[] { shaft });
                            if (potential.Length == 0) continue;
                            // Verify that the interference is also occupied by the original solid.
                            // Cuts and other later features can remove material from the trial cylinder.
                            if (actualSource == null) actualSource = CopyAssemblyBodies(source);
                            var confirmed = GetOverlap(actualSource, potential);
                            var overlaps = confirmed.Select(body => new { Body = body, Volume = Volume(body) })
                                .Where(x => x.Volume > MinVolume).OrderByDescending(x => x.Volume).ToArray();
                            if (overlaps.Length == 0) continue;
                            var box = Doubles(overlaps[0].Body.GetBodyBox(), 6);
                            if (box == null) { result.Incomplete++; continue; }
                            var issue = new Issue { Source = ShortName(source.Component) + " · " + stud.Name,
                                Target = ShortName(target.Component), Radius = stud.Radius,
                                Center = Enumerable.Range(0, 3).Select(i => (box[i] + box[i + 3]) * 0.5).ToArray(),
                                VolumeMm3 = overlaps.Sum(x => x.Volume) * 1e9 };
                            result.Issues.Add(issue);
                            if (!collisions.TryGetValue(target, out var targetIssues))
                                collisions.Add(target, targetIssues = new List<(Stud, Issue)>());
                            targetIssues.Add((placedStud, issue));
                        }
                        catch (System.Runtime.InteropServices.COMException ex)
                        {
                            result.Incomplete++;
                            System.Diagnostics.Debug.WriteLine("[CHECK STUD] " + ex.Message);
                        }
                        catch (InvalidOperationException ex)
                        {
                            result.Incomplete++;
                            System.Diagnostics.Debug.WriteLine("[CHECK STUD] " + ex.Message);
                        }
                    }
                }
                foreach (var target in collisions)
                    MatchPhysicalStudSlots(placed, target.Value, GetSlottedFaces(target.Key, openingCache, result, checkpoint), checkpoint);
            }
            CheckLayouts(layouts, occurrences, openingCache, result, checkpoint);
            return result;
        }

        private static List<Stud> ReadStuds(Component2 component, Result result, Action checkpoint)
        {
            var studs = new List<Stud>();
            var knownSeeds = new HashSet<int>();
            for (var feature = component.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
            {
                checkpoint?.Invoke();
                string name = feature.Name ?? string.Empty;
                bool namedBoss = IsStudName(name) && IsBossExtrusion(feature);
                if (!namedBoss && (knownSeeds.Count == 0 || !IsStudPattern(feature))) continue;
                var suppressed = feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,
                    new[] { component.ReferencedConfiguration }) as bool[];
                if (suppressed != null && suppressed.Length > 0 && suppressed[0]) continue;
                var found = namedBoss ? ReadFeatureShafts(feature, name, findTip: true).ToArray() : ReadPatternShafts(feature, knownSeeds, result);
                if (namedBoss)
                {
                    if (found.Length == 0) result.Incomplete++;
                    else knownSeeds.Add(feature.GetID());
                }
                foreach (var stud in found)
                {
                    // Several topological faces can describe the same trimmed cylindrical shaft.
                    var existing = studs.FirstOrDefault(shaft => SameShaft(shaft, stud));
                    if (existing == null) studs.Add(stud);
                    else if (existing.Tip == null) existing.Tip = stud.Tip;
                }
            }
            return studs;
        }

        private static Stud[] ReadPatternShafts(Feature feature, HashSet<int> knownSeeds, Result result)
        {
            try
            {
                if (HasStudPatternParent(feature, knownSeeds))
                    return ReadFeatureShafts(feature, feature.Name, knownSeeds, findTip: true).ToArray();
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                result.Incomplete++;
                System.Diagnostics.Debug.WriteLine("[CHECK STUD] Không đọc được seed của " + feature.Name + ": " + ex.Message);
            }
            return Array.Empty<Stud>();
        }

        internal static bool IsStudName(string name)
        {
            var normalized = (name ?? "").Trim().Normalize(NormalizationForm.FormKC);
            if (!normalized.StartsWith(StudFeatureName, StringComparison.Ordinal)) return false;
            return normalized.Substring(StudFeatureName.Length).TrimStart(' ', '-', '_').All(char.IsDigit);
        }

        internal static bool IsBossExtrusion(Feature feature)
        {
            string type = feature.GetTypeName2();
            if (type == "ICE") type = feature.GetTypeName();
            return type == "Boss" || type == "BaseBody" || type == "Extrusion";
        }

        internal static bool HasStudShaft(Feature feature) => ReadFeatureShafts(feature, feature.Name).Any();

        internal static bool IsStudPattern(Feature feature)
        {
            string type = feature.GetTypeName2();
            return type == "CurvePattern" || type == "LPattern" || type == "CirPattern" || type == "SketchPattern"
                || type == "TablePattern" || type == "FillPattern";
        }

        private static bool HasStudPatternParent(Feature feature, HashSet<int> seeds) =>
            Objects(feature.GetParents()).OfType<Feature>().Any(parent => seeds.Contains(parent.GetID()));

        private static IEnumerable<Face2> PatternOwnedFaces(Feature feature)
        {
            int id = feature.GetID();
            return Objects(feature.GetFaces()).OfType<Face2>().Where(face => (face.GetFeature() as Feature)?.GetID() == id);
        }

        internal static bool IsPatternOfStuds(Feature feature, HashSet<int> seeds)
        {
            if (!HasStudPatternParent(feature, seeds)) return false;
            bool foundShaft = false;
            foreach (var face in PatternOwnedFaces(feature))
            {
                var seed = face.GetPatternSeedFeature() as Feature;
                if (seed != null && !seeds.Contains(seed.GetID())) return false;
                if (ReadShaft(face, "") == null) continue;
                if (seed == null) return false;
                foundShaft = true;
            }
            return foundShaft;
        }

        private static IEnumerable<Stud> ReadFeatureShafts(Feature feature, string name, HashSet<int> patternSeeds = null, bool findTip = false)
        {
            var faces = patternSeeds == null ? Objects(feature.GetFaces()).OfType<Face2>() :
                PatternOwnedFaces(feature).Where(face => face.GetPatternSeedFeature() is Feature seed && patternSeeds.Contains(seed.GetID()));
            foreach (var face in faces)
            {
                var shaft = ReadShaft(face, name);
                if (shaft == null) continue;
                if (findTip)
                {
                    try { shaft.Tip = ReadStudTip(face, shaft); }
                    catch (System.Runtime.InteropServices.COMException ex)
                    { System.Diagnostics.Debug.WriteLine("[CHECK STUD] Không đọc được đầu stud: " + ex.Message); }
                }
                yield return shaft;
            }
        }

        private static Stud ReadShaft(Face2 face, string name)
        {
            var surface = face.GetSurface() as Surface;
            if (surface == null || !surface.IsCylinder() || face.FaceInSurfaceSense()) return null;
            var data = Doubles(surface.CylinderParams, 7);
            var uv = Doubles(face.GetUVBounds(), 4);
            if (data == null || uv == null || data[6] <= MinLength) return null;
            var origin = new[] { data[0], data[1], data[2] };
            var axis = new[] { data[3], data[4], data[5] };
            if (axis.FirstOrDefault(value => Math.Abs(value) > 1e-8) < 0)
                for (int i = 0; i < 3; i++) axis[i] = -axis[i];
            var first = Doubles(surface.Evaluate(uv[0], uv[2], 0, 0), 3);
            var second = Doubles(surface.Evaluate(uv[0], uv[3], 0, 0), 3);
            if (first == null || second == null) return null;
            double t1 = Dot(first, axis) - Dot(origin, axis), t2 = Dot(second, axis) - Dot(origin, axis);
            if (Math.Abs(t1 - t2) <= MinLength) return null;
            return new Stud { Name = name, Radius = data[6],
                Start = origin.Zip(axis, (o, d) => o + d * Math.Min(t1, t2)).ToArray(),
                End = origin.Zip(axis, (o, d) => o + d * Math.Max(t1, t2)).ToArray() };
        }

        private static bool SameShaft(Stud a, Stud b)
        {
            return Math.Abs(a.Radius - b.Radius) < MinLength &&
                a.Start.Zip(b.Start, (x, y) => Math.Abs(x - y)).All(d => d < MinLength) &&
                a.End.Zip(b.End, (x, y) => Math.Abs(x - y)).All(d => d < MinLength);
        }

        private Body2[] CopyAssemblyBodies(Occurrence occurrence)
        {
            object bodyInfo;
            var result = new List<Body2>();
            foreach (var body in Objects(occurrence.Component.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo)).OfType<Body2>())
            {
                var copy = body.Copy() as Body2;
                if (copy == null || !copy.ApplyTransform(occurrence.Placement))
                    throw new InvalidOperationException("Không chuyển được solid của " + occurrence.Component.Name2);
                result.Add(copy);
            }
            if (result.Count == 0) throw new InvalidOperationException("Không đọc được solid của " + occurrence.Component.Name2);
            return result.ToArray();
        }

        private Body2[] GetOverlap(Body2[] targets, Body2[] tools)
        {
            var overlaps = new List<Body2>();
            foreach (var target in targets)
            foreach (var tool in tools)
            {
                object faces1 = null, faces2 = null, interfering = null;
                if (!modeler.CheckInterference3(new[] { target }, new[] { tool },
                    (int)swCheckInterferenceOption_e.swBodyInterference_OptionDefault,
                    ref faces1, ref faces2, ref interfering)) continue;

                // CheckInterference3 can return participating solids. Use the Boolean result
                // for the collision location and volume, passing copies that it can consume.
                var targetCopy = target.Copy() as Body2;
                var toolCopy = tool.Copy() as Body2;
                if (targetCopy == null || toolCopy == null) throw new InvalidOperationException("Không tạo được khối tạm.");
                object common = targetCopy.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, toolCopy, out int error);
                if (error == (int)swBodyOperationError_e.swBodyOperationNoIntersect ||
                    error == (int)swBodyOperationError_e.swBodyOperationDisjointBodies) continue;
                var bodies = Objects(common).OfType<Body2>().ToArray();
                if (error != (int)swBodyOperationError_e.swBodyOperationNoError || bodies.Length == 0)
                    throw new InvalidOperationException("Không lấy được khối giao nhau (" + error + ").");
                overlaps.AddRange(bodies);
            }
            return overlaps.ToArray();
        }

        private static double Volume(Body2 body)
        {
            var props = Doubles(body.GetMassProperties(1), 4);
            if (props == null) throw new InvalidOperationException("Không đo được thể tích giao nhau.");
            return props[3];
        }

        private double[] Transform(double[] point, MathTransform transform)
        {
            var source = math.CreatePoint(point) as MathPoint;
            return Doubles((source?.MultiplyTransform(transform) as MathPoint)?.ArrayData, 3);
        }

        private static bool Nearby(double[] a, double[] b)
        {
            return b == null || Enumerable.Range(0, 3).All(i => a[i] <= b[i + 3] + BoundsPad && b[i] <= a[i + 3] + BoundsPad);
        }

        private static string ShortName(Component2 component)
        {
            string name = component.Name2;
            return name.Substring(name.LastIndexOf('/') + 1);
        }

        private static double Dot(double[] a, double[] b) { return a.Zip(b, (x, y) => x * y).Sum(); }
        private static IEnumerable<object> Objects(object raw) { return (raw as Array)?.Cast<object>() ?? Enumerable.Empty<object>(); }
        private static double[] Doubles(object raw, int count)
        {
            return raw is double[] values && values.Length >= count && values.Take(count).All(x => !double.IsNaN(x) && !double.IsInfinity(x)) ? values : null;
        }
    }
}
