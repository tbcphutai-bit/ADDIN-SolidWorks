using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace ADDIN.HoleManagement
{
    internal sealed class HoleFamily
    {
        public readonly List<Feature> Features = new List<Feature>();
        public readonly List<Feature> Roots = new List<Feature>();
        public readonly List<Feature> Patterns = new List<Feature>();
        public string FamilyId;
        public string Label;
        public double? DiameterMm;
        public double? SlotLengthMm;
        public string HoleKey;
        public int PhysicalHoleCount;
    }

    internal sealed class HoleFamilyResolver
    {
        private readonly ModelDoc2 model;
        private readonly Dictionary<long, Feature> features = new Dictionary<long, Feature>();
        private readonly Dictionary<long, HoleFeatureKind> kinds = new Dictionary<long, HoleFeatureKind>();
        private readonly Dictionary<long, List<long>> patternSeeds = new Dictionary<long, List<long>>();
        private readonly Dictionary<long, Dictionary<long, int>> patternFaceCounts =
            new Dictionary<long, Dictionary<long, int>>();
        private readonly HashSet<long> bodyPatterns = new HashSet<long>();
        private readonly HashSet<long> patternHasNonHoleSeeds = new HashSet<long>();
        private readonly Dictionary<long, int> rootCounts = new Dictionary<long, int>();
        private readonly Dictionary<long, HoleGeometry> rootGeometries = new Dictionary<long, HoleGeometry>();
        private readonly Dictionary<long, HoleFamily> byFeature = new Dictionary<long, HoleFamily>();
        private readonly Dictionary<long, HashSet<HoleFamily>> patternFamilies = new Dictionary<long, HashSet<HoleFamily>>();
        private readonly HashSet<HoleFamily> liveGeometryFamilies = new HashSet<HoleFamily>();
        private readonly HashSet<HoleFamily> geometricHoleFamilies = new HashSet<HoleFamily>();
        private readonly List<HoleFamily> families = new List<HoleFamily>();

        public HoleFamilyResolver(ModelDoc2 model)
        {
            this.model = model;
            for (Feature feature = model.FirstFeature() as Feature; feature != null;
                feature = feature.GetNextFeature() as Feature)
            {
                try
                {
                    if (feature.IsSuppressed()) continue;
                    long id = HoleFeatureClassifier.Identity(feature);
                    if (!features.ContainsKey(id))
                    {
                        features.Add(id, feature);
                        kinds.Add(id, HoleFeatureClassifier.Classify(feature));
                    }
                }
                catch (Exception ex) { Debug.WriteLine("[HOLE SCAN] Feature skipped: " + ex.Message); }
            }
            BuildRootFamilies();
            BuildPatternSources();
            foreach (var pair in features)
            {
                if (kinds[pair.Key] != HoleFeatureKind.Pattern) continue;
                HashSet<HoleFamily> owners = ResolvePatternFamilies(pair.Key, new HashSet<long>());
                foreach (HoleFamily family in owners) family.Patterns.Add(pair.Value);
                if (owners.Count == 1)
                {
                    HoleFamily family = null;
                    foreach (HoleFamily owner in owners) family = owner;
                    family.Features.Add(pair.Value);
                    byFeature[pair.Key] = family;
                    HoleMetadata metadata = HoleMetadataService.Read(model, pair.Value);
                    if (metadata != null)
                    {
                        if (string.IsNullOrWhiteSpace(family.FamilyId) && !string.IsNullOrWhiteSpace(metadata.FamilyId))
                            family.FamilyId = metadata.FamilyId;
                        if (string.IsNullOrWhiteSpace(family.Label) && !string.IsNullOrWhiteSpace(metadata.Label))
                            family.Label = metadata.Label;
                    }
                }
                else if (owners.Count > 1)
                    Debug.WriteLine("[HOLE FAMILY] Shared pattern kept separate from hole labels: " + pair.Value.Name);
            }
            foreach (HoleFamily family in families)
            {
                foreach (Feature pattern in family.Patterns)
                {
                    long id = HoleFeatureClassifier.Identity(pattern);
                    int physicalAdded;
                    if (!bodyPatterns.Contains(id) && geometricHoleFamilies.Contains(family) &&
                        TryCountPatternPhysicalHoles(pattern, id, family, out physicalAdded))
                    {
                        family.PhysicalHoleCount += physicalAdded;
                        Debug.WriteLine("[HOLE FAMILY] Pattern=" + pattern.Name + ", PhysicalAdded=" + physicalAdded +
                            ", DialogInstances=" + HoleFeatureClassifier.GetPatternInstances(pattern) +
                            ", HoleKey=" + family.HoleKey);
                        continue;
                    }

                    List<long> seeds;
                    if (!patternSeeds.TryGetValue(id, out seeds)) continue;
                    int input = 0;
                    foreach (long seed in seeds)
                        input += CountPatternInput(id, seed, family, new HashSet<long>());
                    int instances = HoleFeatureClassifier.GetPatternInstances(pattern);
                    family.PhysicalHoleCount += Math.Max(0, instances - 1) * input;
                    Debug.WriteLine("[HOLE FAMILY] Pattern=" + pattern.Name + ", Instances=" + instances +
                        ", Input=" + input + ", HoleKey=" + family.HoleKey);
                }
                Debug.WriteLine("[HOLE FAMILY] HoleKey=" + family.HoleKey + ", Label=" + family.Label +
                    ", Quantity=" + family.PhysicalHoleCount);
            }
            families.RemoveAll(f => f.PhysicalHoleCount <= 0);
        }

        public IList<HoleFamily> Families { get { return families; } }

        public HoleFamily Find(Feature feature)
        {
            if (feature == null) return null;
            HoleFamily family;
            return byFeature.TryGetValue(HoleFeatureClassifier.Identity(feature), out family) &&
                family.PhysicalHoleCount > 0 ? family : null;
        }

        public int PatternFamilyCount(Feature feature)
        {
            if (feature == null) return 0;
            HashSet<HoleFamily> owners;
            return patternFamilies.TryGetValue(HoleFeatureClassifier.Identity(feature), out owners)
                ? owners.Count : 0;
        }

        public bool IsBodyPattern(Feature feature)
        {
            return feature != null && bodyPatterns.Contains(HoleFeatureClassifier.Identity(feature));
        }

        public bool PatternHasNonHoleSeeds(Feature feature)
        {
            return feature != null && ResolvePatternHasNonHoleSeeds(HoleFeatureClassifier.Identity(feature), new HashSet<long>());
        }

        private void BuildRootFamilies()
        {
            var byId = new Dictionary<string, HoleFamily>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in features)
            {
                long id = pair.Key;
                if (kinds[id] == HoleFeatureKind.Pattern) continue;
                Feature feature = pair.Value;
                HoleMetadata metadata = HoleMetadataService.Read(model, feature);
                HoleGeometry geometry = HoleGeometryAnalyzer.Analyze(feature, kinds[id]);
                int count = geometry == null ? 0 : geometry.Count;
                double slotWidth, slotLength;
                bool legacySlot = TryLegacySlot(feature.Name, out slotWidth, out slotLength);
                if (geometry == null && (metadata != null ||
                    (kinds[id] != HoleFeatureKind.Unsupported &&
                     (TryLegacyDiameter(feature.Name).HasValue || legacySlot)))) count = 1;
                bool hasLiveSize = geometry != null && geometry.DiameterMm.HasValue;
                if (count <= 0 && !hasLiveSize) continue;

                HoleFamily family = null;
                bool splitDuplicateFamilyId = false;
                if (metadata != null && !string.IsNullOrWhiteSpace(metadata.FamilyId))
                {
                    HoleFamily existing;
                    if (byId.TryGetValue(metadata.FamilyId, out existing))
                    {
                        if (hasLiveSize && liveGeometryFamilies.Contains(existing) &&
                            !SameGeometry(existing, geometry))
                        {
                            splitDuplicateFamilyId = true;
                        }
                        else
                        {
                            family = existing;
                        }
                    }
                }
                if (family == null)
                {
                    family = new HoleFamily();
                    families.Add(family);
                    if (!splitDuplicateFamilyId && metadata != null && !string.IsNullOrWhiteSpace(metadata.FamilyId))
                        byId[metadata.FamilyId] = family;
                }
                family.Roots.Add(feature);
                family.Features.Add(feature);
                byFeature[id] = family;
                rootCounts[id] = count;
                rootGeometries[id] = geometry;
                if (geometry != null)
                    geometricHoleFamilies.Add(family);
                family.PhysicalHoleCount += count;
                if (metadata != null)
                {
                    if (!splitDuplicateFamilyId && string.IsNullOrWhiteSpace(family.FamilyId) &&
                        !string.IsNullOrWhiteSpace(metadata.FamilyId))
                        family.FamilyId = metadata.FamilyId;
                    if (string.IsNullOrWhiteSpace(family.Label) && !string.IsNullOrWhiteSpace(metadata.Label))
                        family.Label = metadata.Label;
                }
                // Live CAD geometry is authoritative for hole size and slot shape.
                // Saved attribute metadata and feature names are fallback-only when
                // current geometry cannot be analyzed.
                if (hasLiveSize)
                {
                    if (!liveGeometryFamilies.Contains(family))
                    {
                        family.DiameterMm = geometry.DiameterMm;
                        family.SlotLengthMm = geometry.SlotLengthMm;
                        liveGeometryFamilies.Add(family);
                    }
                }
                else if (!liveGeometryFamilies.Contains(family))
                {
                    if (metadata != null && !family.DiameterMm.HasValue)
                        family.DiameterMm = metadata.DiameterMm;
                    if (legacySlot)
                    {
                        if (!family.DiameterMm.HasValue) family.DiameterMm = slotWidth;
                        if (!family.SlotLengthMm.HasValue &&
                            (!family.DiameterMm.HasValue || Math.Abs(family.DiameterMm.Value - slotWidth) <= 0.05))
                            family.SlotLengthMm = slotLength;
                    }
                    if (!family.DiameterMm.HasValue) family.DiameterMm = TryLegacyDiameter(feature.Name);
                }
                Debug.WriteLine("[HOLE FAMILY] Root=" + feature.Name + ", Type=" + feature.GetTypeName2() +
                    ", Width=" + family.DiameterMm + ", SlotLength=" + family.SlotLengthMm +
                    ", LiveGeometry=" + hasLiveSize + ", Count=" + count);
            }
            foreach (HoleFamily family in families)
                family.HoleKey = family.SlotLengthMm.HasValue && family.DiameterMm.HasValue
                    ? "SLOT " + Size(family.DiameterMm.Value) + "×" + Size(family.SlotLengthMm.Value)
                    : family.DiameterMm.HasValue ? "φ" + Size(family.DiameterMm.Value) : "?";
        }

        private void BuildPatternSources()
        {
            foreach (var pair in features)
            {
                if (kinds[pair.Key] != HoleFeatureKind.Pattern) continue;
                long patternId = pair.Key;
                patternSeeds[patternId] = new List<long>();
                if (HoleFeatureClassifier.IsBodyPattern(pair.Value))
                    bodyPatterns.Add(patternId);
                HoleFeatureClassifier.VisitPatternSeeds(pair.Value, model, (featureItems, faceItems, bodyItems) =>
                {
                    var fullSources = new HashSet<long>();
                    var selectedFaces = new Dictionary<long, List<Face2>>();
                    foreach (object item in Items(featureItems))
                    {
                        Feature seed = item as Feature;
                        if (seed == null) continue;
                        long id = FindFeatureId(seed);
                        AddSource(patternId, id);
                        fullSources.Add(id);
                        if (id == 0 || (!byFeature.ContainsKey(id) && kinds[id] != HoleFeatureKind.Pattern))
                            patternHasNonHoleSeeds.Add(patternId);
                    }
                    foreach (object item in Items(faceItems))
                    {
                        Face2 face = item as Face2;
                        if (face == null) continue;
                        try
                        {
                            Feature owner = face.GetFeature() as Feature;
                            if (owner != null && HoleFeatureClassifier.Classify(owner) == HoleFeatureKind.Pattern)
                            {
                                Feature original = face.GetPatternSeedFeature() as Feature;
                                if (original == null) continue;
                                owner = original;
                            }
                            if (owner == null) continue;
                            long id = FindFeatureId(owner);
                            if (id == 0) continue;
                            if (!byFeature.ContainsKey(id) && kinds[id] != HoleFeatureKind.Pattern)
                                patternHasNonHoleSeeds.Add(patternId);
                            List<Face2> list;
                            if (!selectedFaces.TryGetValue(id, out list))
                                selectedFaces[id] = list = new List<Face2>();
                            list.Add(face);
                        }
                        catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Face seed skipped: " + ex.Message); }
                    }
                    foreach (object item in Items(bodyItems))
                    {
                        Body2 body = item as Body2;
                        if (body == null) continue;
                        bodyPatterns.Add(patternId);
                        foreach (var root in rootCounts)
                            if (RootTouchesBody(features[root.Key], body))
                            {
                                AddSource(patternId, root.Key);
                                fullSources.Add(root.Key);
                            }
                    }
                    foreach (var selection in selectedFaces)
                    {
                        if (fullSources.Contains(selection.Key)) continue;
                        int total;
                        if (!rootCounts.TryGetValue(selection.Key, out total))
                        {
                            AddSource(patternId, selection.Key);
                            continue;
                        }
                        int selected = HoleGeometryAnalyzer.CountSelectedFaces(selection.Value,
                            rootGeometries[selection.Key]);
                        if (selected == 0 && total == 1) selected = 1;
                        if (selected == 0) continue;
                        AddSource(patternId, selection.Key);
                        Dictionary<long, int> counts;
                        if (!patternFaceCounts.TryGetValue(patternId, out counts))
                            patternFaceCounts[patternId] = counts = new Dictionary<long, int>();
                        counts[selection.Key] = selected;
                    }
                });
            }
        }

        private bool TryCountPatternPhysicalHoles(Feature pattern, long patternId, HoleFamily family,
            out int physicalAdded)
        {
            physicalAdded = 0;
            try
            {
                Array rawFaces = pattern.GetFaces() as Array;
                if (rawFaces == null || rawFaces.Length == 0)
                {
                    physicalAdded = 0;
                    return true;
                }

                var ownedFaces = new List<Face2>();
                var unassignedFaces = new List<Face2>();
                foreach (object item in rawFaces)
                {
                    Face2 face = item as Face2;
                    if (face == null) continue;
                    Feature seedFeature = TryGetPatternSeedFeature(face);
                    if (seedFeature == null)
                    {
                        unassignedFaces.Add(face);
                        continue;
                    }

                    HashSet<HoleFamily> faceOwners = ResolveFeatureFamilies(seedFeature);
                    if (faceOwners == null)
                    {
                        unassignedFaces.Add(face);
                    }
                    else if (faceOwners.Count == 1)
                    {
                        if (faceOwners.Contains(family)) ownedFaces.Add(face);
                    }
                    else if (faceOwners.Count > 1 && faceOwners.Contains(family))
                    {
                        unassignedFaces.Add(face);
                    }
                }

                if (unassignedFaces.Count == 0)
                {
                    physicalAdded = HoleGeometryAnalyzer.CountPhysicalHolesFromFaces(
                        ownedFaces, family.DiameterMm, family.SlotLengthMm,
                        true, false, false);
                    return true;
                }

                HashSet<HoleFamily> patternOwners = ResolvePatternFamilies(patternId, new HashSet<long>());
                bool hasNonHole = ResolvePatternHasNonHoleSeeds(patternId, new HashSet<long>());
                if (patternOwners.Count == 1 && !hasNonHole)
                {
                    var allFaces = new List<Face2>(ownedFaces.Count + unassignedFaces.Count);
                    allFaces.AddRange(ownedFaces);
                    allFaces.AddRange(unassignedFaces);
                    physicalAdded = HoleGeometryAnalyzer.CountPhysicalHolesFromFaces(
                        allFaces, family.DiameterMm, family.SlotLengthMm,
                        true, false, false);
                    return true;
                }

                foreach (HoleFamily other in patternOwners)
                {
                    if (other != family && SameFamilyGeometry(family, other))
                        return false;
                }

                var combinedFaces = new List<Face2>(ownedFaces);
                combinedFaces.AddRange(HoleGeometryAnalyzer.FilterFacesByDiameter(
                    unassignedFaces, family.DiameterMm, true));
                physicalAdded = HoleGeometryAnalyzer.CountPhysicalHolesFromFaces(
                    combinedFaces, family.DiameterMm, family.SlotLengthMm,
                    true, false, false);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[HOLE FAMILY] Pattern face count failed for " + pattern.Name + ": " + ex.Message);
                return false;
            }
        }

        private static Feature TryGetPatternSeedFeature(Face2 face)
        {
            if (face == null) return null;
            try { return face.GetPatternSeedFeature() as Feature; }
            catch { return null; }
        }

        private HashSet<HoleFamily> ResolveFeatureFamilies(Feature feature)
        {
            long id = FindFeatureId(feature);
            if (id == 0) return null;
            HoleFamily direct;
            if (byFeature.TryGetValue(id, out direct))
                return new HashSet<HoleFamily> { direct };
            HoleFeatureKind kind;
            if (kinds.TryGetValue(id, out kind) && kind == HoleFeatureKind.Pattern)
                return ResolvePatternFamilies(id, new HashSet<long>());
            return new HashSet<HoleFamily>();
        }

        private bool ResolvePatternHasNonHoleSeeds(long patternId, HashSet<long> visiting)
        {
            if (patternHasNonHoleSeeds.Contains(patternId)) return true;
            if (!visiting.Add(patternId)) return false;
            try
            {
                List<long> seeds;
                if (patternSeeds.TryGetValue(patternId, out seeds))
                {
                    foreach (long seed in seeds)
                    {
                        HoleFeatureKind kind;
                        if (kinds.TryGetValue(seed, out kind) && kind == HoleFeatureKind.Pattern &&
                            ResolvePatternHasNonHoleSeeds(seed, visiting))
                            return true;
                    }
                }
                return false;
            }
            finally { visiting.Remove(patternId); }
        }

        private static bool SameGeometry(HoleFamily family, HoleGeometry geometry)
        {
            if (family == null || geometry == null || !family.DiameterMm.HasValue || !geometry.DiameterMm.HasValue)
                return true;
            if (Math.Abs(family.DiameterMm.Value - geometry.DiameterMm.Value) > 0.05)
                return false;
            if (family.SlotLengthMm.HasValue != geometry.SlotLengthMm.HasValue)
                return false;
            return !family.SlotLengthMm.HasValue ||
                Math.Abs(family.SlotLengthMm.Value - geometry.SlotLengthMm.Value) <= 0.05;
        }

        private static bool SameFamilyGeometry(HoleFamily first, HoleFamily second)
        {
            if (first == null || second == null || !first.DiameterMm.HasValue || !second.DiameterMm.HasValue)
                return true;
            if (Math.Abs(first.DiameterMm.Value - second.DiameterMm.Value) > 0.15)
                return false;
            if (first.SlotLengthMm.HasValue != second.SlotLengthMm.HasValue)
                return false;
            return !first.SlotLengthMm.HasValue ||
                Math.Abs(first.SlotLengthMm.Value - second.SlotLengthMm.Value) <= 0.15;
        }

        private static IEnumerable<object> Items(object value)
        {
            Array array = value as Array;
            if (array != null) foreach (object item in array) yield return item;
        }

        private long FindFeatureId(Feature feature)
        {
            if (feature == null) return 0;
            try
            {
                long id = HoleFeatureClassifier.Identity(feature);
                if (features.ContainsKey(id)) return id;
                string name = feature.Name;
                foreach (var pair in features)
                    if (string.Equals(pair.Value.Name, name, StringComparison.Ordinal)) return pair.Key;
            }
            catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Seed feature lookup failed: " + ex.Message); }
            return 0;
        }

        private void AddSource(long patternId, long seedId)
        {
            if (seedId == 0 || seedId == patternId || !features.ContainsKey(seedId)) return;
            List<long> list = patternSeeds[patternId];
            if (!list.Contains(seedId)) list.Add(seedId);
        }

        private static bool RootTouchesBody(Feature feature, Body2 body)
        {
            try
            {
                foreach (object item in Items(feature.GetFaces()))
                {
                    Face2 face = item as Face2;
                    Body2 owner = face == null ? null : face.GetBody() as Body2;
                    if (owner != null && SameBody(owner, body)) return true;
                }
            }
            catch (Exception ex) { Debug.WriteLine("[HOLE FAMILY] Body seed lookup failed: " + ex.Message); }
            return false;
        }

        private static bool SameBody(Body2 first, Body2 second)
        {
            IntPtr a = IntPtr.Zero, b = IntPtr.Zero;
            try
            {
                a = Marshal.GetIUnknownForObject(first);
                b = Marshal.GetIUnknownForObject(second);
                if (a == b) return true;
                string name = first.Name;
                return !string.IsNullOrWhiteSpace(name) &&
                    string.Equals(name, second.Name, StringComparison.Ordinal);
            }
            finally
            {
                if (a != IntPtr.Zero) Marshal.Release(a);
                if (b != IntPtr.Zero) Marshal.Release(b);
            }
        }

        private HashSet<HoleFamily> ResolvePatternFamilies(long id, HashSet<long> visiting)
        {
            HashSet<HoleFamily> result;
            if (patternFamilies.TryGetValue(id, out result)) return result;
            result = new HashSet<HoleFamily>();
            if (!visiting.Add(id)) return result;
            try
            {
                List<long> seeds;
                if (patternSeeds.TryGetValue(id, out seeds))
                    foreach (long seed in seeds)
                    {
                        HoleFamily family;
                        if (byFeature.TryGetValue(seed, out family)) result.Add(family);
                        else if (kinds[seed] == HoleFeatureKind.Pattern)
                            result.UnionWith(ResolvePatternFamilies(seed, visiting));
                    }
            }
            finally { visiting.Remove(id); }
            patternFamilies[id] = result;
            return result;
        }

        private int CountOutput(long id, HoleFamily family, HashSet<long> visiting)
        {
            if (!visiting.Add(id)) return 0;
            try
            {
                if (kinds[id] != HoleFeatureKind.Pattern)
                {
                    HoleFamily owner;
                    int count;
                    return byFeature.TryGetValue(id, out owner) && owner == family &&
                        rootCounts.TryGetValue(id, out count) ? count : 0;
                }
                List<long> seeds;
                if (!patternSeeds.TryGetValue(id, out seeds)) return 0;
                int input = 0;
                foreach (long seed in seeds) input += CountPatternInput(id, seed, family, visiting);
                return input * HoleFeatureClassifier.GetPatternInstances(features[id]);
            }
            finally { visiting.Remove(id); }
        }

        private int CountPatternInput(long patternId, long seedId, HoleFamily family,
            HashSet<long> visiting)
        {
            Dictionary<long, int> selected;
            int count;
            if (patternFaceCounts.TryGetValue(patternId, out selected) &&
                selected.TryGetValue(seedId, out count))
            {
                HoleFamily owner;
                return byFeature.TryGetValue(seedId, out owner) && owner == family ? count : 0;
            }
            return CountOutput(seedId, family, visiting);
        }

        private static string Size(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        public static bool TryLegacySlot(string name, out double width, out double length)
        {
            width = length = 0;
            Match match = Regex.Match(name ?? "", @"\bSLOT\s*(?<w>\d+(?:[.,]\d+)?)\s*[x×X]\s*(?<l>\d+(?:[.,]\d+)?)",
                RegexOptions.IgnoreCase);
            return match.Success &&
                double.TryParse(match.Groups["w"].Value.Replace(',', '.'), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out width) &&
                double.TryParse(match.Groups["l"].Value.Replace(',', '.'), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out length) && width > 0 && length > width;
        }

        public static double? TryLegacyDiameter(string name)
        {
            Match match = Regex.Match(name ?? "", "[φΦ⌀Øø]\\s*(?<size>\\d+(?:[.,]\\d+)?)");
            double value;
            return match.Success && double.TryParse(match.Groups["size"].Value.Replace(',', '.'),
                NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? (double?)value : null;
        }
    }
}
