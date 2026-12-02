using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.HoleManagement
{
    internal sealed class HoleHighlightTarget
    {
        public string ComponentName;
        public string Configuration;
        public string Source;
        public double? DiameterMm;
        public double? SlotLengthMm;
        public string FallbackFeatureName;
        public IList<string> RootFeatureNames;
        public IList<string> PatternFeatureNames;
        public IList<string> SharedPatternNames;
        public IList<string> BodyPatternNames;
    }

    internal sealed class HoleHighlightResult
    {
        public int HighlightedFaces;
        public int HighlightedEdges;
        public int MatchedComponents;
        public int FlatPatternOnlyCount;
        public bool Zoomed;
        public bool Truncated;
    }

    // Highlights scanned hole walls and edges directly on the active Assembly or Part
    // without touching SelectionManager, feature colors, or the document's saved state.
    internal sealed class HoleHighlightPreview : IDisposable
    {
        private const int EdgeWidth = 4;
        private const double EdgeRed = 1.0;
        private const double EdgeGreen = 0.35;
        private const double EdgeBlue = 0.0;
        private const int MaxHighlightedFaces = 2500;
        private const int MaxHighlightedEdges = 5000;

        private readonly ISldWorks app;
        private readonly ModelDoc2 model;
        private readonly List<Face2> highlightedFaces = new List<Face2>();
        private readonly List<Edge> displayedEdges = new List<Edge>();
        private Dictionary<string, Component2> componentsByName;
        private readonly Dictionary<long, Dictionary<string, Feature>> featureMaps =
            new Dictionary<long, Dictionary<string, Feature>>();

        public HoleHighlightPreview(ISldWorks app, ModelDoc2 model)
        {
            this.app = app;
            this.model = model;
        }

        public HoleHighlightResult Show(IEnumerable<HoleHighlightTarget> targets, bool zoomToSelection = false)
        {
            var result = new HoleHighlightResult();
            Clear(false);
            if (model == null || targets == null)
            {
                Redraw();
                return result;
            }

            int docType;
            try { docType = model.GetType(); }
            catch { return result; }
            bool isAssembly = docType == (int)swDocumentTypes_e.swDocASSEMBLY;
            bool isPart = docType == (int)swDocumentTypes_e.swDocPART;
            if (!isAssembly && !isPart) return result;

            string activeConfig = SafeActiveConfigurationName(model);
            var seenFaces = new HashSet<long>();
            var seenEdges = new HashSet<long>();
            var matchedComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var zoomEntries = zoomToSelection ? new List<KeyValuePair<Component2, Face2>>() : null;

            foreach (HoleHighlightTarget target in targets)
            {
                if (target == null) continue;
                if (highlightedFaces.Count >= MaxHighlightedFaces || displayedEdges.Count >= MaxHighlightedEdges)
                {
                    result.Truncated = true;
                    break;
                }

                if (string.Equals(target.Source, "FlatPatternOnly", StringComparison.OrdinalIgnoreCase))
                {
                    if (isAssembly || (!string.IsNullOrWhiteSpace(target.Configuration) &&
                        !string.Equals(activeConfig, target.Configuration, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.FlatPatternOnlyCount++;
                        continue;
                    }
                }

                Component2 component = null;
                if (isAssembly)
                {
                    component = FindComponent(target.ComponentName);
                    if (component == null || !IsComponentVisible(component)) continue;
                }

                List<Face2> targetFaces = CollectTargetFaces(target, component);
                if (targetFaces.Count == 0) continue;

                bool componentAddedFace = false;
                foreach (Face2 face in targetFaces)
                {
                    if (face == null) continue;
                    if (highlightedFaces.Count >= MaxHighlightedFaces)
                    {
                        result.Truncated = true;
                        break;
                    }
                    long faceId = EntityIdentity(face);
                    if (faceId != 0 && !seenFaces.Add(faceId)) continue;

                    bool faceApplied = false;
                    try
                    {
                        face.Highlight(true);
                        highlightedFaces.Add(face);
                        faceApplied = true;
                    }
                    catch (COMException) { }
                    catch (InvalidComObjectException) { }

                    if (faceApplied)
                    {
                        componentAddedFace = true;
                        if (zoomEntries != null)
                            zoomEntries.Add(new KeyValuePair<Component2, Face2>(component, face));
                    }

                    HighlightFaceEdges(face, component, seenEdges, result);
                }

                if (componentAddedFace)
                {
                    string compKey = isAssembly ? (target.ComponentName ?? "") : "__PART__";
                    matchedComponents.Add(compKey);
                }
            }

            result.HighlightedFaces = highlightedFaces.Count;
            result.HighlightedEdges = displayedEdges.Count;
            result.MatchedComponents = matchedComponents.Count;

            if (zoomEntries != null && zoomEntries.Count > 0)
                result.Zoomed = TryZoomToFaces(zoomEntries);

            Redraw();
            return result;
        }

        public void Clear(bool redraw = true)
        {
            bool hadAny = displayedEdges.Count > 0 || highlightedFaces.Count > 0;
            foreach (Edge edge in displayedEdges)
            {
                try { edge.Display(EdgeWidth, EdgeRed, EdgeGreen, EdgeBlue, false); }
                catch (COMException) { }
                catch (InvalidComObjectException) { }
            }
            displayedEdges.Clear();

            foreach (Face2 face in highlightedFaces)
            {
                try { face.Highlight(false); }
                catch (COMException) { }
                catch (InvalidComObjectException) { }
            }
            highlightedFaces.Clear();

            if (redraw && hadAny) Redraw();
        }

        public void Dispose()
        {
            Clear(true);
            componentsByName = null;
            featureMaps.Clear();
        }

        private void HighlightFaceEdges(Face2 face, Component2 component, HashSet<long> seenEdges,
            HoleHighlightResult result)
        {
            Array rawEdges = null;
            try { rawEdges = face.GetEdges() as Array; }
            catch (COMException) { return; }
            catch (InvalidComObjectException) { return; }
            if (rawEdges == null) return;

            foreach (object item in rawEdges)
            {
                if (displayedEdges.Count >= MaxHighlightedEdges)
                {
                    result.Truncated = true;
                    break;
                }
                Edge edge = item as Edge;
                if (edge == null) continue;
                edge = ToAssemblyEdge(component, edge);
                if (edge == null) continue;

                long edgeId = EntityIdentity(edge);
                if (edgeId != 0 && !seenEdges.Add(edgeId)) continue;

                try
                {
                    edge.Display(EdgeWidth, EdgeRed, EdgeGreen, EdgeBlue, true);
                    displayedEdges.Add(edge);
                }
                catch (COMException) { }
                catch (InvalidComObjectException) { }
            }
        }

        private List<Face2> CollectTargetFaces(HoleHighlightTarget target, Component2 component)
        {
            var result = new List<Face2>();
            bool isSlot = target.SlotLengthMm.HasValue && target.DiameterMm.HasValue &&
                target.SlotLengthMm.Value > target.DiameterMm.Value;

            var allowedSeedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IList<string> rootNames = target.RootFeatureNames;
            if ((rootNames == null || rootNames.Count == 0) && !string.IsNullOrWhiteSpace(target.FallbackFeatureName))
                rootNames = new[] { target.FallbackFeatureName };

            if (rootNames != null)
            {
                foreach (string name in rootNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    allowedSeedNames.Add(name);
                    List<Face2> faces = ResolveFeatureFaces(component, name, isSlot, FaceFilterMode.Root, null, target.DiameterMm);
                    result.AddRange(faces);
                }
            }

            if (target.PatternFeatureNames != null)
            {
                foreach (string name in target.PatternFeatureNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    allowedSeedNames.Add(name);
                    List<Face2> faces = ResolveFeatureFaces(component, name, isSlot, FaceFilterMode.ExclusivePattern,
                        allowedSeedNames, target.DiameterMm);
                    result.AddRange(faces);
                }
            }

            if (target.SharedPatternNames != null)
            {
                foreach (string name in target.SharedPatternNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    List<Face2> faces = ResolveFeatureFaces(component, name, isSlot, FaceFilterMode.SharedPattern,
                        allowedSeedNames, target.DiameterMm);
                    result.AddRange(faces);
                }
            }

            if (target.BodyPatternNames != null)
            {
                foreach (string name in target.BodyPatternNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    List<Face2> faces = ResolveFeatureFaces(component, name, isSlot, FaceFilterMode.BodyPattern,
                        allowedSeedNames, target.DiameterMm);
                    result.AddRange(faces);
                }
            }

            return result;
        }

        private enum FaceFilterMode
        {
            Root,
            ExclusivePattern,
            SharedPattern,
            BodyPattern
        }

        private List<Face2> ResolveFeatureFaces(Component2 component, string featureName, bool isSlot,
            FaceFilterMode mode, HashSet<string> allowedSeedNames, double? diameterMm)
        {
            if (component == null)
            {
                Feature partFeat = FindPartFeature(model, featureName);
                return ExtractAndFilterFaces(partFeat, null, false, isSlot, mode, allowedSeedNames, diameterMm);
            }

            Feature compFeat = FindComponentFeature(component, featureName);
            List<Face2> compFaces = ExtractAndFilterFaces(compFeat, component, false, isSlot, mode,
                allowedSeedNames, diameterMm);
            if (compFaces.Count > 0) return compFaces;

            // Fallback: read from component's PartDoc only when its active configuration matches
            // (never switch configurations during a highlight click) and map via GetCorrespondingEntity.
            try
            {
                ModelDoc2 partDoc = component.GetModelDoc2() as ModelDoc2;
                if (partDoc != null && partDoc.GetType() == (int)swDocumentTypes_e.swDocPART)
                {
                    string refConfig = component.ReferencedConfiguration ?? "";
                    string activePartConfig = SafeActiveConfigurationName(partDoc);
                    if (string.IsNullOrWhiteSpace(refConfig) ||
                        string.Equals(refConfig, activePartConfig, StringComparison.OrdinalIgnoreCase))
                    {
                        Feature partFeat = FindPartFeature(partDoc, featureName);
                        return ExtractAndFilterFaces(partFeat, component, true, isSlot, mode,
                            allowedSeedNames, diameterMm);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE HIGHLIGHT] Part fallback failed for " + featureName + ": " + ex.Message);
            }
            return new List<Face2>();
        }

        private static List<Face2> ExtractAndFilterFaces(Feature feature, Component2 component, bool forceMap,
            bool isSlot, FaceFilterMode mode, HashSet<string> allowedSeedNames, double? diameterMm)
        {
            var output = new List<Face2>();
            if (feature == null) return output;

            Array rawFaces = null;
            try { rawFaces = feature.GetFaces() as Array; }
            catch { return output; }
            if (rawFaces == null || rawFaces.Length == 0) return output;

            var rawList = new List<Face2>(rawFaces.Length);
            foreach (object item in rawFaces)
            {
                Face2 face = item as Face2;
                if (face != null) rawList.Add(face);
            }
            if (rawList.Count == 0) return output;

            List<Face2> filtered = FilterFeatureFaces(feature, rawList, isSlot, mode, allowedSeedNames, diameterMm);
            foreach (Face2 face in filtered)
            {
                Face2 mapped = ToAssemblyFace(component, face, forceMap);
                if (mapped != null) output.Add(mapped);
            }
            return output;
        }

        private static List<Face2> FilterFeatureFaces(Feature feature, List<Face2> faces, bool isSlot,
            FaceFilterMode mode, HashSet<string> allowedSeedNames, double? diameterMm)
        {
            if (mode == FaceFilterMode.BodyPattern)
            {
                if (!diameterMm.HasValue) return new List<Face2>();
                return HoleGeometryAnalyzer.FilterFacesByDiameter(faces, diameterMm, true);
            }

            if (mode == FaceFilterMode.SharedPattern)
            {
                var owned = new List<Face2>();
                var unassigned = new List<Face2>();
                foreach (Face2 face in faces)
                {
                    Feature seed = SafeGetPatternSeedFeature(face);
                    if (seed == null)
                    {
                        unassigned.Add(face);
                        continue;
                    }
                    string seedName = SafeFeatureName(seed);
                    if (allowedSeedNames != null && !string.IsNullOrWhiteSpace(seedName) &&
                        allowedSeedNames.Contains(seedName))
                        owned.Add(face);
                }
                if (unassigned.Count > 0 && diameterMm.HasValue)
                    owned.AddRange(HoleGeometryAnalyzer.FilterFacesByDiameter(unassigned, diameterMm, true));
                return owned;
            }

            if (mode == FaceFilterMode.Root)
            {
                HoleFeatureKind kind = HoleFeatureClassifier.Classify(feature);
                if (kind == HoleFeatureKind.Wizard || kind == HoleFeatureKind.Simple || isSlot)
                    return faces;
                List<Face2> curved = FilterCurvedHoleFaces(faces);
                return curved.Count > 0 ? curved : faces;
            }

            // Exclusive non-body pattern: prefer curved hole walls for round holes, keep all walls for slots.
            if (isSlot) return faces;
            List<Face2> patternCurved = FilterCurvedHoleFaces(faces);
            return patternCurved.Count > 0 ? patternCurved : faces;
        }

        private static List<Face2> FilterCurvedHoleFaces(List<Face2> faces)
        {
            var result = new List<Face2>();
            foreach (Face2 face in faces)
            {
                try
                {
                    Surface surface = face.GetSurface() as Surface;
                    if (surface != null && (surface.IsCylinder() || surface.IsCone()))
                        result.Add(face);
                }
                catch { }
            }
            return result;
        }

        private Component2 FindComponent(string componentName)
        {
            if (string.IsNullOrWhiteSpace(componentName)) return null;
            if (componentsByName == null)
            {
                componentsByName = new Dictionary<string, Component2>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    AssemblyDoc assembly = model as AssemblyDoc;
                    Array components = assembly == null ? null : assembly.GetComponents(false) as Array;
                    if (components != null)
                    {
                        foreach (object item in components)
                        {
                            Component2 comp = item as Component2;
                            if (comp == null) continue;
                            string name = SafeComponentName(comp);
                            if (!string.IsNullOrWhiteSpace(name) && !componentsByName.ContainsKey(name))
                                componentsByName[name] = comp;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[HOLE HIGHLIGHT] Component index failed: " + ex.Message);
                }
            }
            Component2 found;
            return componentsByName.TryGetValue(componentName, out found) ? found : null;
        }

        private static bool IsComponentVisible(Component2 component)
        {
            try
            {
                for (Component2 current = component; current != null; current = current.GetParent() as Component2)
                {
                    if (current.IsSuppressed() || current.IsHidden(false))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private Feature FindComponentFeature(Component2 component, string featureName)
        {
            if (component == null || string.IsNullOrWhiteSpace(featureName)) return null;
            try
            {
                Feature direct = component.FeatureByName(featureName);
                if (direct != null) return direct;
            }
            catch { }

            Dictionary<string, Feature> map = GetOrBuildFeatureMap(component, () => component.FirstFeature());
            Feature found;
            return map.TryGetValue(featureName, out found) ? found : null;
        }

        private Feature FindPartFeature(ModelDoc2 partDoc, string featureName)
        {
            if (partDoc == null || string.IsNullOrWhiteSpace(featureName)) return null;
            try
            {
                PartDoc part = partDoc as PartDoc;
                Feature direct = part == null ? null : part.FeatureByName(featureName) as Feature;
                if (direct != null) return direct;
            }
            catch { }

            Dictionary<string, Feature> map = GetOrBuildFeatureMap(partDoc, () => partDoc.FirstFeature() as Feature);
            Feature found;
            return map.TryGetValue(featureName, out found) ? found : null;
        }

        private Dictionary<string, Feature> GetOrBuildFeatureMap(object owner, Func<Feature> firstFeatureGetter)
        {
            long key = EntityIdentity(owner);
            Dictionary<string, Feature> map;
            if (key != 0 && featureMaps.TryGetValue(key, out map))
                return map;

            map = new Dictionary<string, Feature>(StringComparer.OrdinalIgnoreCase);
            try
            {
                for (Feature f = firstFeatureGetter(); f != null; f = SafeNextFeature(f))
                {
                    string name = SafeFeatureName(f);
                    if (!string.IsNullOrWhiteSpace(name) && !map.ContainsKey(name))
                        map[name] = f;
                    if (string.Equals(SafeFeatureType(f), "LibraryFeature", StringComparison.OrdinalIgnoreCase))
                        CollectSubFeatures(f, map);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE HIGHLIGHT] Feature map build failed: " + ex.Message);
            }
            if (key != 0) featureMaps[key] = map;
            return map;
        }

        private static void CollectSubFeatures(Feature parent, Dictionary<string, Feature> map)
        {
            try
            {
                for (Feature sub = parent.GetFirstSubFeature() as Feature; sub != null;
                    sub = sub.GetNextSubFeature() as Feature)
                {
                    string name = SafeFeatureName(sub);
                    if (!string.IsNullOrWhiteSpace(name) && !map.ContainsKey(name))
                        map[name] = sub;
                }
            }
            catch { }
        }

        private bool TryZoomToFaces(List<KeyValuePair<Component2, Face2>> entries)
        {
            var componentBoxes = new Dictionary<long, KeyValuePair<Component2, double[]>>();
            foreach (var entry in entries)
            {
                double[] box = null;
                try { box = entry.Value.GetBox() as double[]; }
                catch { continue; }
                if (box == null || box.Length < 6) continue;

                long compKey = entry.Key == null ? 0 : EntityIdentity(entry.Key);
                KeyValuePair<Component2, double[]> existing;
                if (!componentBoxes.TryGetValue(compKey, out existing))
                {
                    componentBoxes[compKey] = new KeyValuePair<Component2, double[]>(entry.Key,
                        new[] { box[0], box[1], box[2], box[3], box[4], box[5] });
                }
                else
                {
                    double[] merged = existing.Value;
                    if (box[0] < merged[0]) merged[0] = box[0];
                    if (box[1] < merged[1]) merged[1] = box[1];
                    if (box[2] < merged[2]) merged[2] = box[2];
                    if (box[3] > merged[3]) merged[3] = box[3];
                    if (box[4] > merged[4]) merged[4] = box[4];
                    if (box[5] > merged[5]) merged[5] = box[5];
                }
            }
            if (componentBoxes.Count == 0) return false;

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            bool hasBounds = false;

            MathUtility mathUtil = null;
            try { mathUtil = app == null ? null : app.GetMathUtility() as MathUtility; }
            catch { }

            foreach (var pair in componentBoxes.Values)
            {
                Component2 comp = pair.Key;
                double[] box = pair.Value;
                MathTransform transform = null;
                if (comp != null)
                {
                    try { transform = comp.Transform2; }
                    catch { }
                }

                if (transform != null && mathUtil != null)
                {
                    double[] xs = { box[0], box[3] };
                    double[] ys = { box[1], box[4] };
                    double[] zs = { box[2], box[5] };
                    for (int ix = 0; ix < 2; ix++)
                        for (int iy = 0; iy < 2; iy++)
                            for (int iz = 0; iz < 2; iz++)
                            {
                                try
                                {
                                    MathPoint pt = mathUtil.CreatePoint(new[] { xs[ix], ys[iy], zs[iz] }) as MathPoint;
                                    MathPoint transformed = pt == null ? null : pt.MultiplyTransform(transform) as MathPoint;
                                    double[] p = transformed == null ? null : transformed.ArrayData as double[];
                                    if (p == null || p.Length < 3) continue;
                                    if (p[0] < minX) minX = p[0];
                                    if (p[1] < minY) minY = p[1];
                                    if (p[2] < minZ) minZ = p[2];
                                    if (p[0] > maxX) maxX = p[0];
                                    if (p[1] > maxY) maxY = p[1];
                                    if (p[2] > maxZ) maxZ = p[2];
                                    hasBounds = true;
                                }
                                catch { }
                            }
                }
                else
                {
                    if (box[0] < minX) minX = box[0];
                    if (box[1] < minY) minY = box[1];
                    if (box[2] < minZ) minZ = box[2];
                    if (box[3] > maxX) maxX = box[3];
                    if (box[4] > maxY) maxY = box[4];
                    if (box[5] > maxZ) maxZ = box[5];
                    hasBounds = true;
                }
            }

            if (!hasBounds) return false;
            try
            {
                double span = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
                double pad = Math.Max(0.025, span * 0.35);
                model.ViewZoomTo2(minX - pad, minY - pad, minZ - pad, maxX + pad, maxY + pad, maxZ + pad);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE HIGHLIGHT] Zoom failed: " + ex.Message);
                return false;
            }
        }

        private void Redraw()
        {
            try { model?.GraphicsRedraw2(); }
            catch (COMException) { }
            catch (InvalidComObjectException) { }
        }

        private static Face2 ToAssemblyFace(Component2 component, Face2 face, bool forceMap)
        {
            if (face == null) return null;
            if (component == null) return face;
            if (!forceMap)
            {
                try
                {
                    Entity entity = face as Entity;
                    if (entity != null && entity.GetComponent() != null)
                        return face;
                }
                catch { }
            }
            try
            {
                Face2 mapped = component.GetCorrespondingEntity(face) as Face2;
                if (mapped != null) return mapped;
            }
            catch { }
            return forceMap ? null : face;
        }

        private static Edge ToAssemblyEdge(Component2 component, Edge edge)
        {
            if (edge == null || component == null) return edge;
            try
            {
                Entity entity = edge as Entity;
                if (entity != null && entity.GetComponent() != null)
                    return edge;
            }
            catch { }
            try
            {
                Edge mapped = component.GetCorrespondingEntity(edge) as Edge;
                if (mapped != null) return mapped;
            }
            catch { }
            return edge;
        }

        private static long EntityIdentity(object entity)
        {
            if (entity == null) return 0;
            if (Marshal.IsComObject(entity))
            {
                IntPtr ptr = IntPtr.Zero;
                try
                {
                    ptr = Marshal.GetIUnknownForObject(entity);
                    return ptr.ToInt64();
                }
                catch { }
                finally
                {
                    if (ptr != IntPtr.Zero) Marshal.Release(ptr);
                }
            }
            return RuntimeHelpers.GetHashCode(entity);
        }

        private static Feature SafeGetPatternSeedFeature(Face2 face)
        {
            try { return face.GetPatternSeedFeature() as Feature; }
            catch { return null; }
        }

        private static Feature SafeNextFeature(Feature feature)
        {
            try { return feature.GetNextFeature() as Feature; }
            catch { return null; }
        }

        private static string SafeFeatureName(Feature feature)
        {
            try { return feature == null ? "" : (feature.Name ?? ""); }
            catch { return ""; }
        }

        private static string SafeFeatureType(Feature feature)
        {
            try { return feature == null ? "" : (feature.GetTypeName2() ?? ""); }
            catch { return ""; }
        }

        private static string SafeComponentName(Component2 component)
        {
            try { return component == null ? "" : (component.Name2 ?? ""); }
            catch { return ""; }
        }

        private static string SafeActiveConfigurationName(ModelDoc2 doc)
        {
            try
            {
                Configuration config = doc == null || doc.ConfigurationManager == null
                    ? null : doc.ConfigurationManager.ActiveConfiguration;
                return config == null ? "" : (config.Name ?? "");
            }
            catch { return ""; }
        }
    }
}
