using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands.Kadai
{
    internal sealed partial class KadaiNativePrototype
    {
        private const string PanelSurfaceKey = "Panel";
        private const string RearSurfacePrefix = "RearSkin-";
        private const int IntersectionCurveCommand = 306; // swCommands_IntersectionCurve
        private const double DepthClearanceMeters = .0001;
        private const double SketchTolerance = .0000001;
        private const string BaseLayoutGuideName = "Kadai_BaseLayoutGuides";
        private static readonly Regex BaseLayoutName = new Regex(@"\AKadai_Layout_[0-9]{8}-[0-9]{6}-[a-f0-9]{6}\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static void CreateBaseLayoutGuides(ModelDoc2 part, KadaiProfile3D profile, double length)
        {
            var manager = part.SketchManager;
            part.ClearSelection2(true);
            manager.Insert3DSketch(true);
            var sketch = manager.ActiveSketch;
            Require(sketch != null && sketch.Is3D(), "Không mở được sketch dẫn hướng của " + profile.RibId + ".");
            try
            {
                var lines = new List<SketchSegment>(2);
                manager.AddToDB = true;
                foreach (double side in new[] { -profile.ThicknessMeters, 0.0 })
                {
                    // Rib coordinates place the web between Z=-thickness and Z=0.
                    var line = manager.CreateLine(0, 0, side, length, 0, side);
                    Require(line != null, "Không tạo được đường dấu của " + profile.RibId + ".");
                    lines.Add(line);
                }
                manager.AddToDB = false;
                foreach (var line in lines)
                {
                    Require(line.Select4(false, null), "Không chọn được đường dấu của " + profile.RibId + ".");
                    part.SketchAddConstraints("sgFIXED");
                    Require(line.GetRelationsCount() > 0, "Không cố định được đường dấu của " + profile.RibId + ".");
                }
            }
            finally
            {
                manager.AddToDB = false;
                part.ClearSelection2(true);
                manager.Insert3DSketch(true);
            }
            var feature = part.Extension.GetLastFeatureAdded();
            Require(feature?.GetSpecificFeature2() is Sketch guides && guides.Is3D() &&
                Items(guides.GetSketchSegments()).Length == 2 && feature.Select2(false, 0),
                "Không tìm được sketch dẫn hướng của " + profile.RibId + ".");
            feature.Name = BaseLayoutGuideName;
            part.BlankSketch();
            part.ClearSelection2(true);
        }

        private void CreateBaseLayoutSketch(ModelDoc2 doc, KadaiPanelSource source,
            Dictionary<string, Component2> ribs, string packageName, out Feature created, Action completePackage)
        {
            created = null;
            ActivateAssembly(doc);
            var basePart = source.PanelPart;
            var face = basePart.Extension.GetObjectByPersistReference3(
                Convert.FromBase64String(source.PersistentReferenceEncoded), out int error) as Face2;
            Require(face != null && error == 0, "Mất tham chiếu đến mặt đế đã chọn.");
            var oldLayouts = BaseLayoutSketches(basePart).Where(feature => BaseLayoutName.IsMatch(feature.Name) &&
                !feature.IsSuppressed() && UsesBaseFace(feature, face)).ToArray();
            foreach (var feature in oldLayouts)
                Require(Items(feature.GetChildren()).Length == 0,
                    "Sketch " + feature.Name + " đang được feature khác sử dụng trên đế.");

            // Keep the previous layout until the new linked geometry has passed verification.
            // Suspended graphics avoid showing both layouts while the replacement is committed.
            var view = doc.ActiveView as ModelView;
            bool updateGraphics = view != null && view.EnableGraphicsUpdate;
            if (updateGraphics) view.EnableGraphicsUpdate = false;
            try
            {
                DrawBaseLayoutSketch(doc, source, face, ribs, packageName, out created);
                completePackage();
                if (oldLayouts.Length > 0) DeleteOldBaseLayoutSketches(doc, source, oldLayouts);
            }
            finally
            {
                if (updateGraphics) view.EnableGraphicsUpdate = true;
                doc.GraphicsRedraw2();
            }
        }

        private static IEnumerable<Feature> BaseLayoutSketches(ModelDoc2 part)
        {
            for (var feature = part.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                if (feature.GetTypeName2() == "ProfileFeature") yield return feature;
        }

        private bool UsesBaseFace(Feature feature, Face2 baseFace)
        {
            var sketch = feature.GetSpecificFeature2() as Sketch;
            if (sketch == null || sketch.Is3D()) return false;
            int type = 0;
            var support = sketch.GetReferenceEntity(ref type) as Face2;
            return type == (int)swSelectType_e.swSelFACES && support != null &&
                app.IsSame(support, baseFace) == (int)swObjectEquality.swObjectSame;
        }

        private void DeleteOldBaseLayoutSketches(ModelDoc2 doc, KadaiPanelSource source, Feature[] oldLayouts)
        {
            var names = oldLayouts.Select(feature => feature.Name).ToArray();
            var ids = new HashSet<int>(oldLayouts.Select(feature => feature.GetID()));
            var assembly = (AssemblyDoc)doc;
            try
            {
                EditBasePart(doc, source);
                doc.ClearSelection2(true);
                foreach (string name in names)
                {
                    var owned = source.PanelComponent.FeatureByName(name);
                    Require(owned != null && owned.Select2(true, 0), "Không chọn được sketch bố trí cũ " + name + ".");
                }
                Require(((SelectionMgr)doc.SelectionManager).GetSelectedObjectCount2(-1) == names.Length
                    && doc.Extension.DeleteSelection2(0), "Không xóa được sketch bố trí cũ trên mặt đế.");
                Require(!BaseLayoutSketches(source.PanelPart).Any(feature => ids.Contains(feature.GetID())),
                    "SolidWorks vẫn còn sketch bố trí cũ trên mặt đế.");
            }
            finally
            {
                doc.ClearSelection2(true);
                assembly.EditAssembly();
            }
        }

        private void DrawBaseLayoutSketch(ModelDoc2 doc, KadaiPanelSource source, Face2 face,
            Dictionary<string, Component2> ribs, string packageName, out Feature created)
        {
            created = null;
            var assembly = (AssemblyDoc)doc;
            var basePart = source.PanelPart;
            var baseComponent = source.PanelComponent;
            var support = baseComponent.GetCorrespondingEntity(face) as Entity;
            Require(support != null, "Mất tham chiếu đến mặt đế đã chọn.");
            var manager = doc.SketchManager;
            var math = (MathUtility)app.GetMathUtility();
            var worldToBase = (MathTransform)baseComponent.Transform2.Inverse();
            var expected = new List<double[][]>(2 * ribs.Count);
            var existing = new HashSet<int>(BaseLayoutSketches(basePart).Select(feature => feature.GetID()));
            try
            {
                EditBasePart(doc, source);
                doc.ClearSelection2(true);
                Require(support.Select4(false, null), "Không chọn lại được mặt đế trong Edit Part.");
                manager.InsertSketch(true);
                var sketch = manager.ActiveSketch;
                Require(sketch != null && !sketch.Is3D(), "Không mở được sketch 2D trên mặt đế đã chọn.");
                foreach (var entry in ribs)
                {
                    var rib = entry.Value;
                    var feature = rib.FeatureByName(BaseLayoutGuideName);
                    var guides = feature?.GetSpecificFeature2() as Sketch;
                    var lines = Items(guides?.GetSketchSegments()).OfType<SketchSegment>().ToArray();
                    Require(lines.Length == 2, "Thiếu hai đường dấu của " + entry.Key + ".");
                    doc.ClearSelection2(true);
                    foreach (var segment in lines)
                        Require(segment.Select4(true, null), "Không chọn được tham chiếu đường dấu của " + entry.Key + ".");
                    Require(manager.SketchUseEdge3(false, false), "Không chiếu được đường dấu của " + entry.Key + " lên mặt đế.");

                    var transform = rib.Transform2;
                    foreach (var line in lines.Cast<SketchLine>())
                        expected.Add(new[] { Start(line), End(line) }.Select(point =>
                            SketchLocation(math, new[] { point.X, point.Y, point.Z }, transform, worldToBase)).ToArray());
                }
            }
            finally
            {
                doc.ClearSelection2(true);
                if (manager.ActiveSketch != null)
                {
                    manager.InsertSketch(true);
                    created = BaseLayoutSketches(basePart).LastOrDefault(feature => !existing.Contains(feature.GetID()));
                }
                assembly.EditAssembly();
            }
            var result = created?.GetSpecificFeature2() as Sketch;
            Require(result != null, "Không tìm được sketch vị trí tấm trong Part đế.");
            created.Name = "Kadai_Layout_" + packageName.Substring("Kadai-".Length);
            var linesOnBase = Items(result.GetSketchSegments()).OfType<SketchSegment>().ToArray();
            Require(linesOnBase.Length == expected.Count, "Sketch trên đế thiếu đường dấu.");
            var baseToSketch = result.ModelToSketchTransform;
            foreach (var segment in linesOnBase)
            {
                Require(segment is SketchLine && segment.GetRelationsCount() > 0,
                    "Sketch trên đế có đường dấu chưa liên kết với tấm.");
                var line = (SketchLine)segment;
                var a = Start(line);
                var b = End(line);
                int index = expected.FindIndex(pair =>
                {
                    var start = SketchLocation(math, pair[0], baseToSketch);
                    var end = SketchLocation(math, pair[1], baseToSketch);
                    return Matches(a, start) && Matches(b, end) || Matches(a, end) && Matches(b, start);
                });
                Require(index >= 0, "Đường dấu không trùng hình chiếu của tấm trên mặt đế.");
                expected.RemoveAt(index);
            }
            Require(created.GetErrorCode2(out bool warning) == 0 && !warning,
                "Sketch vị trí tấm báo lỗi sau khi cập nhật.");
            var assemblyFeature = baseComponent.FeatureByName(created.Name);
            Require(assemblyFeature != null && assemblyFeature.Select2(false, 0), "Không chọn được sketch vị trí tấm vừa tạo.");
            doc.UnblankSketch();
            doc.ClearSelection2(true);
        }

        private static bool Matches(SketchPoint point, double[] position) =>
            Math.Abs(point.X - position[0]) < .00002 && Math.Abs(point.Y - position[1]) < .00002;

        private static double[] SketchLocation(MathUtility math, double[] point, params MathTransform[] transforms)
        {
            var location = (MathPoint)math.CreatePoint(point);
            foreach (var transform in transforms) location = (MathPoint)location.MultiplyTransform(transform);
            return (double[])location.ArrayData;
        }

        private void EditBasePart(ModelDoc2 doc, KadaiPanelSource source)
        {
            doc.ClearSelection2(true);
            Require(source.PanelComponent.Select4(false, null, false), "Không chọn được Part đế.");
            int info = 0;
            Require(((AssemblyDoc)doc).EditPart2(true, false, ref info) == 0
                && app.IsSame(((AssemblyDoc)doc).GetEditTarget(), source.PanelPart) == (int)swObjectEquality.swObjectSame,
                "Không chỉnh sửa được Part đế trong Assembly (" + info + ").");
        }

        private void RemoveBaseLayoutSketch(ModelDoc2 doc, KadaiPanelSource source, Feature feature)
        {
            ActivateAssembly(doc);
            var assembly = (AssemblyDoc)doc;
            try
            {
                EditBasePart(doc, source);
                doc.ClearSelection2(true);
                var owned = source.PanelComponent.FeatureByName(feature.Name);
                Require(owned != null && owned.Select2(false, 0) && doc.Extension.DeleteSelection2(0),
                    "Không gỡ được sketch vị trí tấm.");
            }
            finally
            {
                doc.ClearSelection2(true);
                assembly.EditAssembly();
            }
        }

        private static void SaveBlankPart(ModelDoc2 part, string path)
        {
            int error = 0, warning = 0;
            Require(part.Extension.SaveAs(path, 0, 1, null, ref error, ref warning) && error == 0 && warning == 0,
                "Không lưu được Part để tạo tham chiếu trong Assembly: " + error + "/" + warning);
        }

        private Dictionary<string, Feature> AddLinkedFaces(ModelDoc2 doc, ModelDoc2 part, Component2 component,
            KadaiProfile3D profile, List<KadaiJointCut> cuts, KadaiPanelSource panel, bool opensAtBottom,
            Dictionary<string, Component2> components, Dictionary<string, List<KadaiJointCut>> allCuts,
            KadaiTubeLayout tubes, List<Component2> tubeComponents)
        {
            var surfaces = new Dictionary<string, Feature>();
            if (profile.HasPanelContact || (!opensAtBottom && cuts.Count > 0))
            {
                var assembly = (AssemblyDoc)doc;
                Require(component.Select4(false, null, false), "Không chọn được thanh để Edit Part.");
                int info = 0;
                try
                {
                    Require(assembly.EditPart2(true, false, ref info) == 0
                        && app.IsSame(assembly.GetEditTarget(), part) == 1, "Không Edit Part được trong Assembly: " + info);
                    if (profile.HasPanelContact)
                    {
                        var selected = panel.Faces.ToArray();
                        var indices = profile.PanelFaceIndices ?? new[] { 0 };
                        foreach (int index in indices)
                        {
                            var faceSource = selected[index];
                            var face = faceSource.PanelPart.Extension.GetObjectByPersistReference3(
                                Convert.FromBase64String(faceSource.PersistentReferenceEncoded), out int error) as Face2;
                            Require(face != null && error == 0, "Mất tham chiếu đến mặt panel đã chọn.");
                            string suffix = panel.AdditionalFaces.Length == 0 ? "" : "-" + (index + 1);
                            surfaces.Add(PanelSurfaceKey + suffix, InsertLinkedSurface(doc, part, faceSource.PanelComponent, face,
                                tubes?.Settings.PanelOffset ?? 0, "Kadai_PanelFace_" + profile.RibId + suffix, false));
                        }
                        if (tubes != null)
                        {
                            foreach (var seat in tubes.Seats[profile.RibId])
                            {
                                var tube = tubeComponents[seat.TubeIndex];
                                var outer = FindTubeOuterFace(tube, tubes.Settings.Radius);
                                string name = TubeSurfacePrefix + KadaiTubeLayout.Id(seat.TubeIndex);
                                var linked = InsertLinkedSurface(doc, part, tube, outer, seat.OutwardOffset, name, false);
                                Require(Math.Abs(CylinderRadius(Items(linked.GetFaces()).OfType<Face2>().Single()) - seat.Radius) < 1e-7,
                                    "Bán kính mặt tham chiếu ống không khớp " + name + ".");
                                surfaces.Add(name, linked);
                            }
                        }
                    }
                    if (!opensAtBottom)
                    {
                        foreach (var slot in cuts)
                        {
                            var mate = components[slot.MatingRibId];
                            var mateSlot = allCuts[slot.MatingRibId].Single(item => item.MatingRibId == profile.RibId);
                            var mateDoc = (PartDoc)mate.GetModelDoc2();
                            var seat = FindSlotSeat(mateDoc, mateSlot);
                            surfaces.Add(slot.SlotId, InsertLinkedSurface(doc, part, mate, seat, DepthClearanceMeters,
                                "Kadai_Seat_" + slot.MatingRibId));
                        }
                    }
                    Require(component.ListExternalFileReferencesCount() >= surfaces.Count,
                        "SolidWorks chưa giữ đầy đủ tham chiếu cho " + profile.RibId + ".");
                }
                finally
                {
                    doc.ClearSelection2(true);
                    assembly.EditAssembly();
                }
            }
            int activationError = 0;
            var active = app.ActivateDoc3(part.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationError);
            Require(active != null && app.IsSame(active, part) == 1, "Không mở được Part để tạo sketch: " + activationError);
            foreach (string key in surfaces.Keys.Where(key => key == PanelSurfaceKey ||
                key.StartsWith(PanelSurfaceKey + "-", StringComparison.Ordinal)).ToArray())
            {
                surfaces[key] = FillReferenceHoles(part, surfaces[key]);
                if (profile.UseBothSkins)
                {
                    // Bring the intersection at Z=-t to the front sketch without
                    // offsetting along the panel's varying surface normal.
                    var face = Items(surfaces[key].GetFaces()).OfType<Face2>().Single();
                    var sheet = (Body2)face.GetBody();
                    var data = ((SelectionMgr)part.SelectionManager).CreateSelectData();
                    data.Mark = 1;
                    part.ClearSelection2(true);
                    Require(sheet.Select2(false, data), "Không chọn được mặt tham chiếu phía sau.");
                    var moved = part.FeatureManager.InsertMoveCopyBody2(0, 0, profile.ThicknessMeters,
                        0, 0, 0, 0, 0, 0, 0, true, 1);
                    part.ClearSelection2(true);
                    Require(moved != null && moved.GetErrorCode2(out bool warning) == 0 && !warning &&
                        Items(moved.GetFaces()).OfType<Face2>().Count() == 1,
                        "Không tạo được mặt tham chiếu phía sau của " + profile.RibId + ".");
                    moved.Name = "Kadai_RearSkin_" + profile.RibId + "_" + key;
                    surfaces.Add(RearSurfacePrefix + key, moved);
                }
            }
            return surfaces;
        }

        internal static Feature FillReferenceHoles(ModelDoc2 part, Feature offset)
        {
            var face = Items(offset.GetFaces()).OfType<Face2>().Single();
            if (face.GetLoopCount() <= 1) return offset;
            part.ClearSelection2(true);
            Require(((Entity)face).Select4(false, null), "Không chọn được mặt offset " + offset.Name + ".");
            var filled = part.FeatureManager.InsertUntrimSurface2((int)swFaceUntrimType_e.swFaceUntrimTypeInternalEdges,
                (int)swEdgeUntrimType_e.swEdgeUntrimTypeExtendEdges, 0, true, false);
            Require(filled != null && filled.GetErrorCode2(out bool warning) == 0 && !warning &&
                Items(filled.GetFaces()).OfType<Face2>().SingleOrDefault()?.GetLoopCount() == 1,
                "Không vá được toàn bộ lỗ trên " + offset.Name + ".");
            filled.Name = offset.Name + "_Untrim";
            part.ClearSelection2(true);
            return filled;
        }

        private static Feature InsertLinkedSurface(ModelDoc2 assembly, ModelDoc2 part, Component2 source, Face2 face,
            double offset, string name, bool? reverseOffset = null)
        {
            var old = new HashSet<string>(OffsetSurfaces(part).Select(feature => feature.Name));
            assembly.ClearSelection2(true);
            var contextFace = source.GetCorrespondingEntity(face) as Entity;
            Require(contextFace != null && contextFace.Select4(false, null), "Không chọn được mặt tham chiếu " + name + ".");
            bool reverse = reverseOffset ?? (offset > 0 && ((double[])face.Normal)[1] > 0);
            assembly.InsertOffsetSurface(offset, reverse);
            var created = OffsetSurfaces(part).SingleOrDefault(feature => !old.Contains(feature.Name));
            Require(created != null && Items(created.GetFaces()).Length == 1,
                "Không tạo được mặt tham chiếu " + name + ".");
            created.Name = name;
            return created;
        }

        private static IEnumerable<Feature> OffsetSurfaces(ModelDoc2 part)
        {
            for (var feature = part.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                if (feature.GetDefinition() is SurfaceOffsetFeatureData) yield return feature;
        }

        private static Face2 FindSlotSeat(PartDoc part, KadaiJointCut slot)
        {
            Require(part != null, "Không nạp được thanh đối ứng " + slot.SlotId + ".");
            var body = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<Body2>().Single();
            var seat = Items(body.GetFaces()).OfType<Face2>().SingleOrDefault(face =>
            {
                if (!(face.Normal is double[] normal) || normal[1] > -.999999) return false;
                var box = (double[])face.GetBox();
                const double tolerance = .000025;
                return Math.Abs(box[1] - slot.Top) <= tolerance && Math.Abs(box[4] - slot.Top) <= tolerance
                    && Math.Abs(box[0] - slot.Left) <= tolerance && Math.Abs(box[3] - slot.Right) <= tolerance;
            });
            Require(seat != null, "Không tìm được mặt đáy rãnh đối ứng " + slot.SlotId + ".");
            return seat;
        }

        private SketchSegment[] Intersection(ModelDoc2 doc, Sketch sketch, Feature surface)
        {
            return Intersections(doc, sketch, new[] { surface });
        }

        private SketchSegment[] Intersections(ModelDoc2 doc, Sketch sketch, IEnumerable<Feature> surfaces)
        {
            var old = new HashSet<string>(Items(sketch.GetSketchSegments()).OfType<SketchSegment>()
                .Select(segment => string.Join(",", (int[])segment.GetID())));
            doc.ClearSelection2(true);
            var sources = surfaces.ToArray();
            string names = string.Join(", ", sources.Select(surface => surface.Name));
            foreach (var surface in sources)
            {
                var face = Items(surface.GetFaces()).OfType<Face2>().Single();
                Require(((Entity)face).Select4(true, null), "Không chọn được mặt tham chiếu " + surface.Name + ".");
            }
            Require(app.RunCommand(IntersectionCurveCommand, ""), "Không chạy được 交線カーブ trên " + names + ".");
            var result = Items(sketch.GetSketchSegments()).OfType<SketchSegment>()
                .Where(segment => !old.Contains(string.Join(",", (int[])segment.GetID()))).ToArray();
            Require(result.Length > 0 && result.All(segment => segment.GetRelationsCount() > 0),
                "交線カーブ không tạo được giao tuyến có tham chiếu từ " + names + ".");
            doc.ClearSelection2(true);
            return result;
        }

        private double[][] CutPanelSection(ModelDoc2 doc, Feature plane, KadaiProfile3D profile,
            Feature[] surfaces, Feature[] rearSurfaces, double width, double stockHeight)
        {
            doc.ClearSelection2(true);
            Require(plane.Select2(false, 0), "Không chọn được mặt phẳng giao tuyến " + profile.RibId + ".");
            var manager = doc.SketchManager;
            manager.InsertSketch(true);
            var sketch = manager.ActiveSketch;
            double[][] ends;
            try
            {
                var front = Intersections(doc, sketch, surfaces);
                var segments = rearSurfaces.Length == 0 ? front :
                    front.Concat(Intersections(doc, sketch, rearSurfaces)).ToArray();
                var samples = segments.Select(segment => SampleIntersection(segment, sketch)).ToArray();
                // A radial plane can also intersect the far side of the same spiral.
                // Resolve only curves crossing this blank, matching the preview window.
                List<(int Curve, double[][] Points)> Chain(int offset, int count)
                {
                    var active = Enumerable.Range(offset, count).Where(i => !profile.FollowsGuide ||
                        (samples[i].Min(p => p[0]) <= width + KadaiPreviewBackend.SectionJoinTolerance &&
                         samples[i].Max(p => p[0]) >= -KadaiPreviewBackend.SectionJoinTolerance)).ToArray();
                    return KadaiPanelContact.Join(active.Select(i => samples[i]).ToArray(), 0, 1, 1)
                        .Select(piece => (Curve: active[piece.Curve], piece.Points)).ToList();
                }
                var pieces = Chain(0, front.Length);
                if (rearSurfaces.Length > 0)
                {
                    pieces = KadaiPanelContact.SwitchSkins(pieces, Chain(front.Length, segments.Length - front.Length), 0, 1, 1);
                    Require(pieces != null, "Giao tuyến hai phía khác Preview trên " + profile.RibId + ".");
                }
                Require(pieces.Count > 0, "Không có giao tuyến panel trên " + profile.RibId + ".");
                var used = new HashSet<int>(pieces.Select(piece => piece.Curve));
                for (int i = 0; i < segments.Length; i++)
                    if (!used.Contains(i)) segments[i].ConstructionGeometry = true;

                const double joinTolerance = KadaiPreviewBackend.SectionJoinTolerance;
                var starts = pieces.Select(piece => piece.Points[0]).ToArray();
                var finishes = pieces.Select(piece => piece.Points[piece.Points.Length - 1]).ToArray();
                var originalEnds = pieces.Select((piece, i) =>
                {
                    var points = CurveEndpoints(segments[piece.Curve]);
                    if (DistanceXY(Location(points[0]), starts[i]) > DistanceXY(Location(points[1]), starts[i]))
                        Array.Reverse(points);
                    return points;
                }).ToArray();
                var joinStart = new bool[pieces.Count];
                var joinFinish = new bool[pieces.Count];
                for (int i = 1; i < pieces.Count; i++)
                {
                    // Sub-micron differences between independent surfaces cannot form a
                    // manufacturable sketch edge. Weld those endpoints before creating the cut.
                    if (DistanceXY(finishes[i - 1], starts[i]) > joinTolerance) continue;
                    var leftEnd = Location(originalEnds[i - 1][1]);
                    var rightStart = Location(originalEnds[i][0]);
                    var joint = DistanceXY(leftEnd, finishes[i - 1]) <= SketchTolerance ? leftEnd :
                        DistanceXY(rightStart, starts[i]) <= SketchTolerance ? rightStart : finishes[i - 1];
                    if (profile.UseBothSkins && (pieces[i-1].Curve < front.Length) != (pieces[i].Curve < front.Length))
                        joint = GuideSwitchPoint(segments[pieces[i-1].Curve], segments[pieces[i].Curve],
                            joint, surfaces, profile.ThicknessMeters);
                    finishes[i - 1] = starts[i] = joint;
                    joinFinish[i - 1] = joinStart[i] = true;
                }

                var extent = new List<(SketchPoint First, SketchPoint Last)>();
                var contact = new List<double[]>();
                for (int i = 0; i < pieces.Count; i++)
                {
                    var segment = segments[pieces[i].Curve];
                    var points = originalEnds[i];
                    if (DistanceXY(Location(points[0]), starts[i]) > (joinStart[i] ? 1e-9 : SketchTolerance) ||
                        DistanceXY(Location(points[1]), finishes[i]) > (joinFinish[i] ? 1e-9 : SketchTolerance))
                    {
                        // Keep the native intersection as construction. A trimmed copy contributes
                        // only its retained interval to the contour, without any dangling tails.
                        segment.ConstructionGeometry = true;
                        (segment, points) = TrimmedIntersection(doc, segment, starts[i], finishes[i], joinStart[i], joinFinish[i],
                            profile.UseBothSkins);
                    }
                    extent.Add((points[0], points[1]));
                    contact.AddRange(SampleIntersection(segment, sketch).Where(point => point[1] > SketchTolerance));
                    contact.Add(Location(points[0]));
                    contact.Add(Location(points[1]));
                }

                double[] first = Location(extent[0].First), last = Location(extent.Last().Last);
                ends = new[] { first, last };
                double minX = contact.Min(point => point[0]), maxX = contact.Max(point => point[0]);
                double maxY = contact.Max(point => point[1]);
                // Keep clearance only where the retained intersection reaches beyond a stock edge.
                // Otherwise the closure can share the edge of the original sheet.
                double left = minX > joinTolerance ? 0 : Math.Min(0, minX) - .005;
                double right = maxX < width - joinTolerance ? width : Math.Max(width, maxX) + .005;
                double top = maxY < stockHeight - joinTolerance ? stockHeight : Math.Max(stockHeight, maxY) + .01;
                for (int i = 1; i < extent.Count; i++)
                {
                    var previous = extent[i - 1].Last;
                    var next = extent[i].First;
                    var a = Location(previous);
                    var b = Location(next);
                    if (DistanceXY(a, b) <= SketchTolerance)
                    {
                        Link(doc, previous, next);
                        continue;
                    }
                    var bridge = DrawChain(doc, a, b)[0];
                    Link(doc, Start(bridge), previous);
                    Link(doc, End(bridge), next);
                }
                var stock = FindPanelStockEdges(doc, width, stockHeight);
                var close = DrawChain(doc, last, new[] { right, last[1] }, new[] { right, top },
                    new[] { left, top }, new[] { left, first[1] }, first);
                Link(doc, Start(close[0]), extent.Last().Last);
                Link(doc, End(close[4]), extent[0].First);
                Constrain(doc, close[0], "sgHORIZONTAL");
                Constrain(doc, close[4], "sgHORIZONTAL");
                AttachPanelClosure(doc, close[1], stock[0], true, right - width);
                AttachPanelClosure(doc, close[2], stock[1], false, top - stockHeight);
                AttachPanelClosure(doc, close[3], stock[2], true, -left);
            }
            finally { doc.ClearSelection2(true); manager.InsertSketch(true); }

            var sketchFeature = SketchFeature(doc, sketch);
            sketchFeature.Name = "Kadai_PanelSection_" + profile.RibId;
            Require(sketchFeature.Select2(false, 0), "Không chọn được sketch cắt " + profile.RibId + ".");
            var cut = doc.FeatureManager.FeatureCut4(true, false, false, 0, 0, profile.ThicknessMeters, 0,
                false, false, false, false, 0, 0, false, false, false, false,
                true, true, true, false, false, false, 0, 0, false, false);
            Require(cut != null && cut.GetErrorCode2(out bool warning) == 0 && !warning,
                "Không tạo được Normal Cut qua độ dày của " + profile.RibId + ". Feature=" + (cut == null ? "null" : cut.GetErrorCode2(out _).ToString()));
            cut.Name = "Kadai_PanelCut_" + profile.RibId;
            var definition = cut.GetDefinition() as ExtrudeFeatureData2;
            Require(definition != null, "Không đọc được độ sâu cắt " + profile.RibId + ".");
            if (!definition.LinkToThickness)
            {
                Require(definition.AccessSelections(doc, null), "Không mở được tham chiếu cắt " + profile.RibId + ".");
                try
                {
                    definition.LinkToThickness = true;
                    Require(cut.ModifyDefinition(definition, doc, null),
                        "Không liên kết được chiều sâu cắt với độ dày " + profile.RibId + ".");
                }
                finally { definition.ReleaseSelectionAccess(); }
            }
            return ends;
        }

        private double[] GuideSwitchPoint(SketchSegment left, SketchSegment right, double[] approximate,
            Feature[] surfaces, double thickness)
        {
            // The sampled crossing only identifies the branch. Find the actual intersection
            // before trimming either native spline, including nearly tangent crossings.
            double[][] Ends(SketchSegment segment) => CurveEndpoints(segment)
                .Select(endpoint => new[] { endpoint.X, endpoint.Y, 0d }).ToArray();
            var a = Ends(left);
            var b = Ends(right);
            var first = (Curve)left.GetCurve();
            var second = (Curve)right.GetCurve();
            var hits = first.IntersectCurve(second, a[0], a[1], b[0], b[1]) as double[];
            Require(hits != null && hits.Length >= 4, "Không xác định được điểm chuyển giao tuyến hai phía.");
            var point = Enumerable.Range(0, hits.Length / 4).Select(i => new[] { hits[4*i], hits[4*i + 1] })
                .OrderBy(p => DistanceXY(p, approximate)).First();

            // A concave panel can dip between the two skins exactly at this switch.
            // Probe the original offset face across the web and retain the lowest contact.
            var modeler = (Modeler)app.GetModeler();
            double y = point[1];
            foreach (var feature in surfaces)
            {
                var face = Items(feature.GetFaces()).OfType<Face2>().Single();
                var surface = (Surface)face.GetSurface();
                for (int j = 0; j <= 8; j++)
                {
                    double z = -thickness * j / 8;
                    var low = new[] { point[0], point[1] - thickness, z };
                    var high = new[] { point[0], point[1] + thickness, z };
                    var hit = KadaiPreviewBackend.IntersectTrimmedFace(face, surface, modeler, low, high,
                        new[] { 0d, 1d, 0d }, 0);
                    if (hit != null) y = Math.Min(y, hit[1]);
                }
            }
            return new[] { point[0], y - SketchTolerance };
        }

        private static Edge[] FindPanelStockEdges(ModelDoc2 doc, double width, double height)
        {
            var body = Items(((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<Body2>().Single();
            var edges = Items(body.GetEdges()).OfType<Edge>().Select(edge =>
            {
                var start = edge.GetStartVertex() as Vertex;
                var end = edge.GetEndVertex() as Vertex;
                return (Edge: edge, A: (double[])start?.GetPoint(), B: (double[])end?.GetPoint());
            }).Where(edge => edge.A != null && edge.B != null &&
                Math.Abs(edge.A[2]) < SketchTolerance && Math.Abs(edge.B[2]) < SketchTolerance).ToArray();

            Edge Find(int axis, double coordinate)
            {
                bool At(double[] point) => Math.Abs(point[axis] - coordinate) < SketchTolerance;
                var edge = edges.SingleOrDefault(candidate => At(candidate.A) && At(candidate.B)).Edge;
                Require(edge != null, "Không xác định được cạnh phôi để làm mốc cho sketch cắt.");
                return edge;
            }
            return new[] { Find(0, width), Find(1, height), Find(0, 0) };
        }

        private static void AttachPanelClosure(ModelDoc2 doc, SketchLine edge, Edge stock,
            bool vertical, double overrun)
        {
            if (overrun < SketchTolerance)
            {
                var segment = (SketchSegment)edge;
                doc.ClearSelection2(true);
                Require(segment.Select4(false, null) && ((Entity)stock).Select4(true, null),
                    "Không chọn được đường cắt và cạnh phôi để ràng buộc.");
                doc.SketchAddConstraints("sgCOLINEAR");
                Require(Items(segment.GetRelations()).OfType<SketchRelation>().Any(relation =>
                    relation.GetRelationType() == (int)swConstraintType_e.swConstraintType_COLINEAR),
                    "Không ràng buộc trùng đường cắt với cạnh phôi.");
                return;
            }
            Constrain(doc, edge, vertical ? "sgVERTICAL" : "sgHORIZONTAL");
            var a = Start(edge);
            var b = (Vertex)stock.GetStartVertex();
            var position = (double[])b.GetPoint();
            DimensionFromReference(doc, a, () => ((Entity)b).Select4(true, null), vertical,
                (a.X + position[0]) / 2, (a.Y + position[1]) / 2, overrun);
        }

        private static double[] Location(SketchPoint point) => new[] { point.X, point.Y };

        private static (SketchSegment Segment, SketchPoint[] Ends) TrimmedIntersection(ModelDoc2 doc, SketchSegment segment,
            double[] start, double[] end, bool snapStart, bool snapEnd, bool switchingSkins)
        {
            var manager = doc.SketchManager;
            var original = CurveEndpoints(segment);
            SketchSegment copy;
            if (segment is SketchLine)
                copy = (SketchSegment)DrawChain(doc, start, end)[0];
            else
            {
                var curve = (Curve)segment.GetCurve();
                var from = (double[])curve.GetClosestPointOn(start[0], start[1], 0);
                var to = (double[])curve.GetClosestPointOn(end[0], end[1], 0);
                Require(from != null && to != null, "Không xác định được đầu mút giao tuyến chồng.");
                bool reversed = from[3] > to[3];
                if (reversed) (from, to) = (to, from);
                var trimmed = curve.CreateTrimmedCurve2(from[0], from[1], from[2], to[0], to[1], to[2]);
                var parameters = trimmed?.GetBCurveParams5(false, false, true, false);
                Require(parameters != null, "Không lấy được spline gốc của giao tuyến chồng.");
                if (snapStart || snapEnd)
                {
                    Require(parameters.GetControlPoints(out object values) && values is double[],
                        "Không đọc được điểm nối spline của giao tuyến.");
                    var control = (double[])values;
                    int dimension = parameters.Dimension;
                    void Snap(int index, double[] location)
                    {
                        double weight = dimension == 4 ? control[index + 3] : 1;
                        control[index] = location[0] * weight;
                        control[index + 1] = location[1] * weight;
                    }
                    int last = control.Length - dimension;
                    // Rebuilding a trimmed B-curve can bulge into the panel between its
                    // endpoints. Bias only interior poles by the existing 1 µm join tolerance.
                    // The two contact ends and the measured switch remain constrained.
                    if (switchingSkins)
                        for (int index = dimension; index < last; index += dimension)
                            control[index + 1] -= KadaiPreviewBackend.SectionJoinTolerance *
                                (dimension == 4 ? control[index + 3] : 1d);
                    if (snapStart) Snap(reversed ? last : 0, start);
                    if (snapEnd) Snap(reversed ? 0 : last, end);
                    Require(parameters.SetControlPoints(control), "Không khép được đầu spline giao tuyến.");
                }
                manager.AddToDB = true;
                try { copy = Items(manager.CreateSplinesByEqnParams2(parameters)).OfType<SketchSegment>().SingleOrDefault(); }
                finally { manager.AddToDB = false; }
            }
            Require(copy != null, "Không tạo được phần giữ lại của giao tuyến.");
            var points = CurveEndpoints(copy);
            if (DistanceXY(Location(points[0]), start) > DistanceXY(Location(points[1]), start))
                Array.Reverse(points);
            for (int i = 0; i < points.Length; i++)
            {
                var point = points[i];
                var match = original.FirstOrDefault(candidate => DistanceXY(Location(candidate), Location(point)) <= SketchTolerance);
                if (match != null) Link(doc, match, point);
                else if (!(i == 0 ? snapStart : snapEnd))
                {
                    doc.ClearSelection2(true);
                    Require(point.Select4(false, null) && segment.Select4(true, null),
                        "Không chọn được điểm giữ lại của giao tuyến.");
                    doc.SketchAddConstraints("sgCOINCIDENT");
                }
            }
            return (copy, points);
        }

        private double[][] SampleIntersection(SketchSegment segment, Sketch sketch)
        {
            var ends = CurveEndpoints(segment).Select(point => new[] { point.X, point.Y }).ToArray();
            if (segment is SketchLine) return ends;
            var curve = (Curve)segment.GetCurve();
            Require(curve != null, "Không đọc được curve của giao tuyến panel.");
            Require(curve.GetEndParams(out double start, out double end, out _, out _),
                "Không đọc được đường giao tuyến của panel.");
            var utility = (MathUtility)app.GetMathUtility();
            double[] Point(double parameter, bool transform)
            {
                var point = (double[])curve.Evaluate2(parameter, 0);
                if (transform)
                    point = (double[])((MathPoint)((MathPoint)utility.CreatePoint(point))
                        .MultiplyTransform(sketch.ModelToSketchTransform)).ArrayData;
                return new[] { point[0], point[1] };
            }
            double Error(bool transform) => Math.Min(DistanceXY(ends[0], Point(start, transform)) +
                DistanceXY(ends[1], Point(end, transform)), DistanceXY(ends[1], Point(start, transform)) +
                DistanceXY(ends[0], Point(end, transform)));
            bool inModel = Error(true) < Error(false);
            var samples = Enumerable.Range(0, 65).Select(i => Point(start + (end - start) * i / 64, inModel)).ToArray();
            if (DistanceXY(ends[0], samples[0]) > DistanceXY(ends[0], samples[samples.Length - 1]))
                Array.Reverse(samples);
            samples[0] = ends[0];
            samples[samples.Length - 1] = ends[1];
            return samples;
        }

        private static double DistanceXY(double[] a, double[] b)
        {
            double x = a[0] - b[0], y = a[1] - b[1];
            return Math.Sqrt(x * x + y * y);
        }

        private void RemoveReferenceBodies(ModelDoc2 doc, IEnumerable<Feature> references)
        {
            var part = (PartDoc)doc;
            var allSheets = Items(part.GetBodies2((int)swBodyType_e.swSheetBody, false)).OfType<Body2>().ToArray();
            var owned = references.SelectMany(feature => Items(feature.GetFaces()).OfType<Face2>())
                .Select(face => face.GetBody() as Body2).Where(body => body != null).ToArray();
            var sheets = allSheets.Where(body => owned.Any(reference =>
                app.IsSame(body, reference) == (int)swObjectEquality.swObjectSame)).ToArray();
            if (sheets.Length == 0) return;
            doc.ClearSelection2(true);
            foreach (var body in sheets)
                Require(body.Select2(true, null), "Không chọn được surface phụ Kadai.");
            var remove = doc.FeatureManager.InsertDeleteBody2(false);
            Require(remove != null && remove.GetErrorCode2(out bool warning) == 0 && !warning &&
                Items(part.GetBodies2((int)swBodyType_e.swSheetBody, false)).Length == allSheets.Length - sheets.Length,
                "Không dọn được surface phụ Kadai.");
            remove.Name = "Kadai_RemoveReferenceSurfaces";
            doc.ClearSelection2(true);
        }

        private void CutPanelVNotches(ModelDoc2 doc, Feature plane, KadaiProfile3D profile, double[][] panelEnds, double width)
        {
            var notches = profile.PanelVNotches.Select(notch =>
            {
                if (panelEnds == null) return notch;
                var contact = panelEnds[notch.AtStart ? 0 : 1];
                return new KadaiPanelVNotch(notch.AtStart, contact[0], contact[1]);
            }).Where(notch => notch.Fits(width)).ToArray();
            if (notches.Length == 0) return;

            doc.ClearSelection2(true);
            Require(plane.Select2(false, 0), "Không chọn được mặt phẳng sketch rãnh V.");
            var manager = doc.SketchManager;
            manager.InsertSketch(true);
            var sketch = manager.ActiveSketch;
            try
            {
                foreach (var notch in notches)
                {
                    var contour = notch.Outline();
                    var lines = DrawChain(doc, contour[0], contour[1], contour[2], contour[0]);
                    var contact = Start(lines[0]);
                    Link(doc, contact, End(lines[2]));
                    Constrain(doc, lines[0], "sgVERTICAL");
                    Constrain(doc, lines[2], "sgHORIZONTAL");
                    AnchorPoint(doc, contact, notch.X, notch.Y);
                    DimensionBetween(doc, contact, End(lines[0]), false, notch.X + .01, notch.Y - .0025, KadaiPanelVNotch.Depth);
                    DimensionBetween(doc, Start(lines[2]), contact, true, notch.X, notch.Y + .01, KadaiPanelVNotch.Width);
                }
            }
            finally { manager.InsertSketch(true); }
            var feature = SketchFeature(doc, sketch);
            feature.Name = "Kadai_PanelVSketch_" + profile.RibId;
            Require(feature.Select2(false, 0), "Không chọn được sketch rãnh V " + profile.RibId + ".");
            CutThroughSheet(doc, "Kadai_PanelVNotch_" + profile.RibId);
        }


        private static Feature CutThroughSheet(ModelDoc2 doc, string name)
        {
            var cut = doc.FeatureManager.FeatureCut4(false, false, false, 1, 1, 0, 0,
                false, false, false, false, 0, 0, false, false, false, false,
                true, true, true, false, false, false, 0, 0, false, true);
            Require(cut != null && cut.GetErrorCode2(out bool warning) == 0 && !warning,
                "Không tạo được Normal Cut " + name + ".");
            cut.Name = name;
            return cut;
        }

        private void DrawLinkedSlots(ModelDoc2 doc, Sketch sketch, List<KadaiJointCut> cuts, bool opensAtBottom,
            Dictionary<string, Feature> surfaces)
        {
            if (!opensAtBottom)
            {
                foreach (var slot in cuts) DrawMatingSlot(doc, sketch, slot, surfaces[slot.SlotId]);
                return;
            }
            foreach (var slot in cuts)
            {
                var lines = DrawRectangleWithRelations(doc, slot.Left, slot.Bottom, slot.Right, slot.Top);
                DimensionFromOrigin(doc, Start(lines[2]), false, slot.Right + .015, slot.Top / 2, slot.Top);
                AnchorPoint(doc, Start(lines[0]), slot.Left, slot.Bottom);
                DimensionBetween(doc, Start(lines[0]), End(lines[0]), true, (slot.Left + slot.Right) / 2,
                    slot.Bottom - .012, slot.Right - slot.Left);
            }
        }

        private void DrawMatingSlot(ModelDoc2 doc, Sketch sketch, KadaiJointCut slot, Feature surface)
        {
            var segment = Intersection(doc, sketch, surface).Single();
            var points = Endpoints(segment);
            var left = points[0];
            var right = points[1];
            Require(Math.Abs(left.Y - slot.Bottom) < .000025 && Math.Abs(right.Y - slot.Bottom) < .000025
                && left.X - slot.Left > SketchTolerance && slot.Right - right.X > SketchTolerance,
                "Giao tuyến rãnh " + slot.SlotId + " lệch cao độ hoặc bề rộng so với thanh đối ứng.");
            var lines = DrawChain(doc, new[] { left.X, left.Y }, new[] { slot.Left, left.Y },
                new[] { slot.Left, slot.Top }, new[] { slot.Right, slot.Top }, new[] { slot.Right, right.Y },
                new[] { right.X, right.Y });
            Link(doc, left, Start(lines[0]));
            Link(doc, right, End(lines[4]));
            Constrain(doc, lines[0], "sgHORIZONTAL");
            Constrain(doc, lines[1], "sgVERTICAL");
            Constrain(doc, lines[2], "sgHORIZONTAL");
            Constrain(doc, lines[3], "sgVERTICAL");
            Constrain(doc, lines[4], "sgHORIZONTAL");
            DimensionFromOrigin(doc, Start(lines[2]), false, slot.Left - .015, slot.Top / 2, slot.Top);
            DimensionBetween(doc, Start(lines[0]), End(lines[0]), true, (left.X + slot.Left) / 2, left.Y - .01, left.X - slot.Left);
            DimensionBetween(doc, Start(lines[4]), End(lines[4]), true, (right.X + slot.Right) / 2, right.Y - .01, slot.Right - right.X);
        }

        private void DrawOrientationHole(ModelDoc2 doc, Feature plane, KadaiProfile3D profile)
        {
            var hole = profile.OrientationHole;
            var body = Items(((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<Body2>().Single();
            var corner = Items(body.GetVertices()).OfType<Vertex>()
                .Select(vertex => new { Vertex = vertex, Point = (double[])vertex.GetPoint() })
                .Where(candidate => Math.Abs(candidate.Point[0] - hole.EndX) < SketchTolerance && Math.Abs(candidate.Point[1]) < SketchTolerance)
                .OrderBy(candidate => Math.Abs(candidate.Point[2])).Select(candidate => candidate.Vertex).FirstOrDefault();
            Require(corner != null, "Không tìm thấy góc dưới để đặt lỗ " + profile.RibId + ".");
            doc.ClearSelection2(true);
            Require(plane.Select2(false, 0), "Không chọn được mặt phẳng sketch lỗ định hướng.");
            var manager = doc.SketchManager;
            manager.InsertSketch(true);
            var sketch = manager.ActiveSketch;
            try
            {
                manager.AddToDB = true;
                SketchSegment circle;
                try { circle = manager.CreateCircleByRadius(hole.X, hole.Y, 0, hole.Diameter * .5); }
                finally { manager.AddToDB = false; }
                Require(circle is SketchArc, "Không vẽ được đường tròn lỗ định hướng.");
                var center = (SketchPoint)((SketchArc)circle).GetCenterPoint2();
                Func<bool> reference = () => ((Entity)corner).Select4(true, null);
                DimensionFromReference(doc, center, reference, true, (hole.X + hole.EndX) / 2, -.012, Math.Abs(hole.X - hole.EndX));
                DimensionFromReference(doc, center, reference, false, hole.EndX + (hole.X - hole.EndX) * 2, hole.Y / 2, hole.Y);
                doc.ClearSelection2(true);
                Require(circle.Select4(false, null), "Không chọn được đường tròn để ghi DIM đường kính.");
                RequireDrivingDimension(doc.AddDiameterDimension2(hole.X + hole.Diameter, hole.Y + hole.Diameter, 0), hole.Diameter);
            }
            finally { doc.ClearSelection2(true); manager.InsertSketch(true); }
            var feature = SketchFeature(doc, sketch);
            feature.Name = "Kadai_OrientationHoleSketch_" + profile.RibId;
            Require(feature.Select2(false, 0), "Không tìm thấy sketch lỗ định hướng.");
            CutThroughSheet(doc, "Kadai_OrientationHole_" + profile.RibId);
        }

        private void WithDrivingDimensions(ModelDoc2 doc, Action draw)
        {
            int preference = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
            bool original = app.GetUserPreferenceToggle(preference);
            try { app.SetUserPreferenceToggle(preference, false); draw(); }
            finally { app.SetUserPreferenceToggle(preference, original); doc.ClearSelection2(true); }
        }

        private static SketchLine[] DrawRectangleWithRelations(ModelDoc2 doc, double left, double bottom, double right, double top)
        {
            var corners = Rectangle(left, bottom, right, top);
            var lines = DrawChain(doc, corners.Concat(corners.Take(1)).ToArray());
            Link(doc, End(lines[3]), Start(lines[0]));
            for (int i = 0; i < lines.Length; i++) Constrain(doc, lines[i], i % 2 == 0 ? "sgHORIZONTAL" : "sgVERTICAL");
            return lines;
        }

        private static void DrawDimensionedRectangle(ModelDoc2 doc, double left, double bottom, double right, double top)
        {
            var lines = DrawRectangleWithRelations(doc, left, bottom, right, top);
            var anchor = Math.Abs(left) <= Math.Abs(right) ? Start(lines[0]) : End(lines[0]);
            AnchorPoint(doc, anchor, anchor.X, bottom);
            DimensionBetween(doc, Start(lines[0]), End(lines[0]), true, (left + right) / 2, bottom - .018, right - left);
            DimensionBetween(doc, Start(lines[3]), End(lines[3]), false, left - .018, (top + bottom) / 2, top - bottom);
        }

        private static void AnchorPoint(ModelDoc2 doc, SketchPoint point, double x, double y)
        {
            bool zeroX = Math.Abs(x) < SketchTolerance, zeroY = Math.Abs(y) < SketchTolerance;
            if (zeroX || zeroY)
            {
                doc.ClearSelection2(true);
                Require(point.Select4(false, null) && SelectOrigin(doc), "Không chọn được gốc sketch.");
                doc.SketchAddConstraints(zeroX && zeroY ? "sgCOINCIDENT" : zeroX ? "sgVERTPOINTS" : "sgHORIZPOINTS");
            }
            if (!zeroX) DimensionFromOrigin(doc, point, true, x / 2, y - .006, Math.Abs(x));
            if (!zeroY) DimensionFromOrigin(doc, point, false, x - .006, y / 2, Math.Abs(y));
        }

        private static bool SelectOrigin(ModelDoc2 doc)
        {
            for (var feature = doc.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                if (feature.GetTypeName2() == "OriginProfileFeature" &&
                    doc.Extension.SelectByID2("Point1@" + feature.Name, "EXTSKETCHPOINT", 0, 0, 0, true, 0, null, 0))
                    return true;
            return doc.Extension.SelectByID2("", "EXTSKETCHPOINT", 0, 0, 0, true, 0, null, 0);
        }

        private static void DimensionFromOrigin(ModelDoc2 doc, SketchPoint point, bool horizontal, double x, double y, double expected) =>
            DimensionFromReference(doc, point, () => SelectOrigin(doc), horizontal, x, y, expected);

        private static void DimensionBetween(ModelDoc2 doc, SketchPoint first, SketchPoint second,
            bool horizontal, double x, double y, double expected) =>
            DimensionFromReference(doc, first, () => second.Select4(true, null), horizontal, x, y, expected);

        private static void DimensionFromReference(ModelDoc2 doc, SketchPoint point, Func<bool> selectReference,
            bool horizontal, double x, double y, double expected)
        {
            doc.ClearSelection2(true);
            Require(point.Select4(false, null) && selectReference(), "Không chọn được hai mốc DIM trong sketch Kadai.");
            RequireDrivingDimension(horizontal ? doc.AddHorizontalDimension2(x, y, 0) : doc.AddVerticalDimension2(x, y, 0), expected);
        }

        private static void RequireDrivingDimension(object display, double expected)
        {
            var dimension = (display as DisplayDimension)?.GetDimension2(0);
            Require(dimension != null && !dimension.ReadOnly && Math.Abs(dimension.SystemValue - expected) < SketchTolerance,
                "SolidWorks không tạo được DIM điều khiển " + (expected * 1000).ToString("0.###") + " mm.");
        }

        private static SketchPoint[] Endpoints(SketchSegment segment) =>
            CurveEndpoints(segment).OrderBy(point => point.X).ToArray();

        private static SketchPoint[] CurveEndpoints(SketchSegment segment)
        {
            SketchPoint[] points;
            if (segment is SketchLine line) points = new[] { Start(line), End(line) };
            else if (segment is SketchArc arc) points = new[] { (SketchPoint)arc.GetStartPoint2(), (SketchPoint)arc.GetEndPoint2() };
            else if (segment is SketchEllipse ellipse) points = new[] { ellipse.IGetStartPoint2(), ellipse.IGetEndPoint2() };
            else if (segment is SketchParabola parabola) points = new[] { parabola.IGetStartPoint2(), parabola.IGetEndPoint2() };
            else if (segment is SketchSpline spline)
            {
                var fit = Items(spline.GetPoints2()).OfType<SketchPoint>().ToArray();
                Require(fit.Length >= 2, "Spline giao tuyến thiếu điểm đầu hoặc cuối.");
                points = new[] { fit[0], fit[fit.Length - 1] };
            }
            else throw new InvalidOperationException("Kiểu giao tuyến chưa được hỗ trợ: " + segment.GetType());
            return points;
        }

        private static void DrawPolygon(ModelDoc2 doc, double[][] points)
        {
            var manager = doc.SketchManager;
            manager.AddToDB = true;
            try
            {
                for (int i = 0; i < points.Length; i++)
                {
                    var a = points[i];
                    var b = points[(i + 1) % points.Length];
                    Require(manager.CreateLine(a[0], a[1], 0, b[0], b[1], 0) != null, "Không tạo được cạnh sketch Kadai.");
                }
            }
            finally { manager.AddToDB = false; }
        }

        private static double[][] Rectangle(double left, double bottom, double right, double top) =>
            new[] { new[] { left, bottom }, new[] { right, bottom }, new[] { right, top }, new[] { left, top } };

        private static SketchLine[] DrawChain(ModelDoc2 doc, params double[][] points)
        {
            var manager = doc.SketchManager;
            var lines = new SketchLine[points.Length - 1];
            manager.AddToDB = true;
            try
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    lines[i] = manager.CreateLine(points[i][0], points[i][1], 0, points[i + 1][0], points[i + 1][1], 0) as SketchLine;
                    Require(lines[i] != null, "Không tạo được cạnh khép giao tuyến.");
                }
            }
            finally { manager.AddToDB = false; }
            for (int i = 1; i < lines.Length; i++) Link(doc, End(lines[i - 1]), Start(lines[i]));
            return lines;
        }

        private static SketchPoint Start(SketchLine line) => (SketchPoint)line.GetStartPoint2();
        private static SketchPoint End(SketchLine line) => (SketchPoint)line.GetEndPoint2();

        private static void Link(ModelDoc2 doc, SketchPoint a, SketchPoint b)
        {
            doc.ClearSelection2(true);
            Require(a.Select4(false, null) && b.Select4(true, null), "Không chọn được hai đầu mút sketch.");
            doc.SketchAddConstraints("sgMERGEPOINTS");
        }

        private static void Constrain(ModelDoc2 doc, SketchLine line, string constraint)
        {
            doc.ClearSelection2(true);
            Require(((SketchSegment)line).Select4(false, null), "Không chọn được cạnh để ràng buộc sketch.");
            doc.SketchAddConstraints(constraint);
        }
    }
}
