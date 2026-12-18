using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands.Kadai
{
    internal sealed partial class KadaiNativePrototype
    {
        private const string MateCenterName = "Kadai_MateCenter";
        private const double MateTolerance = .000002;

        private sealed class PackageMateChanges
        {
            internal readonly List<Feature> Mates = new List<Feature>();
            internal readonly List<(ModelDoc2 Model, Feature Feature)> Datums = new List<(ModelDoc2, Feature)>();
            internal readonly List<(Component2 Component, MathTransform Pose)> FloatedSources =
                new List<(Component2, MathTransform)>();
        }

        private sealed class MatePlane
        {
            internal readonly Feature Feature;
            internal readonly Entity Face;
            internal readonly double[] Point, Normal;

            internal MatePlane(Feature feature, Entity face, double[] point, double[] normal)
            { Feature = feature; Face = face; Point = point; Normal = normal; }

            internal bool Select(bool append, SelectData data) =>
                Feature != null ? Feature.Select2(append, data.Mark) : Face != null && Face.Select4(append, data);
        }

        private static Feature CreateRibMateCenter(ModelDoc2 doc, Feature stockPlane, double thickness, string name)
        {
            var stockRef = (RefPlane)stockPlane.GetSpecificFeature2();
            var stockTransform = (double[])stockRef.Transform.ArrayData;
            doc.ClearSelection2(true);
            Require(stockPlane.Select2(false, 0), "Không chọn được mặt chuẩn để dựng mặt phẳng tim tấm.");
            int flags = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance;
            if (stockTransform[8] > 0)
                flags |= (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
            var centerRef = doc.FeatureManager.InsertRefPlane(flags, thickness / 2, 0, 0, 0, 0) as RefPlane;
            var feature = doc.Extension.GetLastFeatureAdded();
            Require(centerRef != null && feature?.GetTypeName2() == "RefPlane" &&
                Math.Abs(((double[])centerRef.Transform.ArrayData)[11] + thickness / 2) < SketchTolerance,
                "Không tạo được mặt phẳng tim tấm Kadai.");
            feature.Name = name;
            doc.ClearSelection2(true);
            if (feature.Select2(false, 0)) doc.BlankRefGeom();
            doc.ClearSelection2(true);
            return feature;
        }

        private void CreatePackageMates(ModelDoc2 doc, KadaiPlan plan, KadaiPanelSource panel, KadaiBaseDatum datum,
            Dictionary<string, Component2> ribs, List<Component2> tubes, PackageMateChanges changes)
        {
            ActivateAssembly(doc);
            var basis = datum.Source.PanelComponent;
            var basisModel = datum.Source.PanelPart;
            var assemblyPlanes = DefaultMatePlanes(doc, null);
            var basePlanes = DefaultMatePlanes(basisModel, basis);
            var sources = panel.Faces.Select(face => face.PanelComponent)
                .Where(component => component != null && app.IsSame(component, basis) != 1)
                .GroupBy(component => component.Name2).Select(group => group.First()).ToArray();
            FloatReferenceComponents(doc, basis, basisModel, sources, assemblyPlanes, basePlanes, changes);
            bool baseFullyConstrained = basis.GetConstrainedStatus() == (int)swConstrainedStatus_e.swFullyConstrained;

            var baseFace = basisModel.Extension.GetObjectByPersistReference3(
                Convert.FromBase64String(datum.Source.PersistentReferenceEncoded), out int faceError) as Face2;
            var context = baseFace == null ? null : basis.GetCorrespondingEntity(baseFace) as Entity;
            Require(context != null && faceError == 0, "Mất mặt đế tham chiếu để tạo mate.");
            var parameters = (double[])((Surface)baseFace.GetSurface()).PlaneParams;
            var basisPose = (double[])basis.Transform2.ArrayData;
            var support = new MatePlane(null, context, KadaiPreviewBackend.IntoPanelFrame(parameters.Skip(3).ToArray(), basisPose, null, true),
                KadaiPreviewBackend.IntoPanelFrame(parameters.Take(3).ToArray(), basisPose, null, false));

            foreach (var row in new[] { plan.LongRibs, plan.CrossRibs }.OrderBy(items => items.Any(r => r.BraceOwner != null)))
            {
                MatePlane previousCenter = null;
                string previousId = null;
                foreach (var station in row.OrderBy(item => item.CoordinateMm))
                {
                    var component = ribs[station.Id];
                    var model = (ModelDoc2)component.GetModelDoc2();
                    var original = (double[])component.Transform2.ArrayData;
                    string id = station.Id;
                    var planes = DefaultMatePlanes(model, component);
                    var bottom = FindMatePlane(planes, original.Skip(3).Take(3).ToArray());
                    var end = FindMatePlane(planes, original.Take(3).ToArray());
                    var centerFeature = (((PartDoc)model).FeatureByName(MateCenterName) ??
                        ((PartDoc)model).FeatureByName("Kadai_PanelCenter_" + id)) as Feature;
                    var center = ReadMatePlane(centerFeature, component);
                    if (station.BraceOwner != null)
                    {
                        var owner = ribs[station.BraceOwner.Id];
                        var contact = WebSideAt(owner, end);
                        var edge = FindMatePlane(DefaultMatePlanes((ModelDoc2)owner.GetModelDoc2(), owner), center.Normal);
                        FloatForMate(doc, component);
                        CreatePlaneMate(doc, support, bottom, component, original, "Kadai_" + id + "_TyDe", changes);
                        CreatePlaneMate(doc, contact, end, component, original,
                            "Kadai_" + id + "_Ty_" + station.BraceOwner.Id, changes, coincident: true);
                        CreatePlaneMate(doc, edge, center, component, original, "Kadai_" + id + "_TamGan", changes);
                        VerifyMatePlacement(doc, component, original, !baseFullyConstrained);
                        continue;
                    }
                    bool precise = plan.Settings.Braces != null;
                    var endAnchor = GetMateAnchor(doc, basisModel, basis, basePlanes, end.Normal, changes, precise);
                    // A distance mate between successive nonparallel planes cannot encode arc length.
                    var pitchAnchor = station.Guide == null && previousCenter != null ? previousCenter :
                        GetMateAnchor(doc, basisModel, basis, basePlanes, center.Normal, changes, precise);

                    FloatForMate(doc, component);
                    CreatePlaneMate(doc, support, bottom, component, original, "Kadai_" + id + "_TyDe", changes);
                    CreatePlaneMate(doc, endAnchor, end, component, original, "Kadai_" + id + "_CanhDau", changes);
                    string anchorName = station.Guide != null ? "_DuongDan" :
                        previousId == null ? "_MocBase" : "_Pitch_" + previousId;
                    CreatePlaneMate(doc, pitchAnchor, center, component, original, "Kadai_" + id + anchorName, changes);
                    VerifyMatePlacement(doc, component, original, !baseFullyConstrained);
                    previousCenter = center;
                    previousId = id;
                }
            }

            for (int i = 0; i < tubes.Count; i++)
            {
                var component = tubes[i];
                AddFrameMates(doc, component, (double[])component.Transform2.ArrayData,
                    DefaultMatePlanes((ModelDoc2)component.GetModelDoc2(), component), basisModel, basis, basePlanes,
                    changes, KadaiTubeLayout.Id(i), !baseFullyConstrained);
            }
            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();
        }

        // Mate the brace start directly to the web skin, so a thickness edit keeps contact.
        private static MatePlane WebSideAt(Component2 owner, MatePlane end)
        {
            var model = (PartDoc)owner.GetModelDoc2();
            var pose = (double[])owner.Transform2.ArrayData;
            foreach (var body in Items(model.GetBodies2(0, false)).OfType<Body2>())
            foreach (var face in Items(body.GetFaces()).OfType<Face2>().OrderByDescending(f => f.GetArea()))
            {
                var surface = (Surface)face.GetSurface();
                if (!surface.IsPlane()) continue;
                var data = (double[])surface.PlaneParams;
                var normal = KadaiPreviewBackend.IntoPanelFrame(data.Take(3).ToArray(), pose, null, false);
                if (Math.Abs(Dot(normal, end.Normal)) < 1 - 1e-9) continue;
                var point = KadaiPreviewBackend.IntoPanelFrame(data.Skip(3).ToArray(), pose, null, true);
                if (Math.Abs(Dot(point, normal) - Dot(end.Point, normal)) > MateTolerance) continue;
                if (owner.GetCorrespondingEntity(face) is Entity entity)
                    return new MatePlane(null, entity, point, normal);
            }
            throw new InvalidOperationException("Không tìm thấy mặt tỳ gân trên " + owner.Name2 + ".");
        }

        private void FloatReferenceComponents(ModelDoc2 doc, Component2 basis, ModelDoc2 basisModel, Component2[] panels,
            List<MatePlane> assemblyPlanes, List<MatePlane> basePlanes, PackageMateChanges changes)
        {
            var sourceChanges = new PackageMateChanges();
            var referenceParts = new[] { basis }.Concat(panels).Where(component => component.IsFixed()).ToArray();
            if (referenceParts.Length == 0) return;
            try
            {
                foreach (var component in referenceParts)
                {
                    sourceChanges.FloatedSources.Add((component, component.Transform2));
                    FloatForMate(doc, component);
                }
                // Float the reference group together before resolving its old relative mates.
                doc.EditRebuild3();
                foreach (var entry in sourceChanges.FloatedSources)
                {
                    var component = entry.Component;
                    var pose = (double[])entry.Pose.ArrayData;
                    if (component.GetConstrainedStatus() == (int)swConstrainedStatus_e.swFullyConstrained)
                    {
                        CheckMatePose(component, pose, component.Name2);
                        continue;
                    }
                    bool isBase = app.IsSame(component, basis) == 1;
                    var model = (ModelDoc2)component.GetModelDoc2();
                    AddFrameMates(doc, component, pose, DefaultMatePlanes(model, component), isBase ? doc : basisModel,
                        isBase ? null : basis, isBase ? assemblyPlanes : basePlanes, sourceChanges,
                        isBase ? "Base" : "Panel" + (Array.IndexOf(panels, component) + 1), false);
                }
                foreach (var entry in sourceChanges.FloatedSources)
                    VerifyMatePlacement(doc, entry.Component, (double[])entry.Pose.ArrayData);
            }
            catch (InvalidOperationException ex)
            {
                RollBackPackageMates(doc, sourceChanges);
                System.Diagnostics.Trace.WriteLine("[KADAI] Mate nguồn · " + ex.Message);
                return;
            }
            changes.Mates.AddRange(sourceChanges.Mates);
            changes.Datums.AddRange(sourceChanges.Datums);
            changes.FloatedSources.AddRange(sourceChanges.FloatedSources);
        }

        private void AddFrameMates(ModelDoc2 doc, Component2 component, double[] original, List<MatePlane> planes,
            ModelDoc2 anchorModel, Component2 anchor, List<MatePlane> anchorPlanes, PackageMateChanges changes,
            string name, bool allowUnderConstrained)
        {
            var pairs = planes.Select(plane =>
                (Anchor: GetMateAnchor(doc, anchorModel, anchor, anchorPlanes, plane.Normal, changes), Plane: plane)).ToArray();
            FloatForMate(doc, component);
            for (int i = 0; i < pairs.Length; i++)
                CreatePlaneMate(doc, pairs[i].Anchor, pairs[i].Plane, component, original,
                    "Kadai_" + name + "_ViTri" + (i + 1), changes);
            VerifyMatePlacement(doc, component, original, allowUnderConstrained);
        }

        private static List<MatePlane> DefaultMatePlanes(ModelDoc2 model, Component2 component)
        {
            var result = new List<MatePlane>(3);
            for (var feature = model.FirstFeature() as Feature; feature != null && result.Count < 3;
                feature = feature.GetNextFeature() as Feature)
                if (feature.GetTypeName2() == "RefPlane") result.Add(ReadMatePlane(feature, component));
            Require(result.Count == 3, "Thiếu ba mặt phẳng chuẩn trong " + model.GetTitle() + ".");
            return result;
        }

        private static MatePlane ReadMatePlane(Feature feature, Component2 component)
        {
            var plane = feature?.GetSpecificFeature2() as RefPlane;
            Require(plane != null, "Không đọc được mặt phẳng chuẩn để tạo mate.");
            var pose = component?.Transform2?.ArrayData as double[];
            var local = (double[])plane.Transform.ArrayData;
            var selectable = component == null ? feature : component.FeatureByName(feature.Name);
            Require(selectable != null, "Không ánh xạ được mặt phẳng " + feature.Name + " trong Assembly.");
            return new MatePlane(selectable, null,
                KadaiPreviewBackend.IntoPanelFrame(local.Skip(9).Take(3).ToArray(), pose, null, true),
                KadaiPreviewBackend.IntoPanelFrame(local.Skip(6).Take(3).ToArray(), pose, null, false));
        }

        private static MatePlane FindMatePlane(IEnumerable<MatePlane> planes, double[] normal) =>
            planes.FirstOrDefault(plane => Math.Abs(Dot(plane.Normal, normal)) >= 1 - 1e-9);

        private MatePlane GetMateAnchor(ModelDoc2 doc, ModelDoc2 model, Component2 component, List<MatePlane> planes,
            double[] normal, PackageMateChanges changes, bool precise = false)
        {
            // A nearly straight spline can still differ from an axis enough to open
            // the contact at the opposite end of a web. Preserve the guide frame.
            var known = precise ? planes.FirstOrDefault(p =>
                p.Normal.Zip(normal, (a,b) => Math.Abs(a - Math.Sign(Dot(p.Normal, normal)) * b)).Max() < 1e-9)
                : FindMatePlane(planes, normal);
            if (known != null) return known;
            try
            {
                ActivateAssembly(model);
                var pose = component?.Transform2?.ArrayData as double[];
                var local = KadaiPreviewBackend.IntoPanelFrame(normal, null, pose, false);
                var axis = Math.Abs(local[0]) < .9 ? new[] { 1d, 0d, 0d } : new[] { 0d, 1d, 0d };
                double[] Cross(double[] a, double[] b) => new[]
                {
                    a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]
                };
                var u = Cross(local, axis);
                var v = Cross(local, u);
                model.ClearSelection2(true);
                var plane = model.CreatePlaneFixed2(new double[3], u.Select(value => value * .01).ToArray(),
                    v.Select(value => value * .01).ToArray(), false) as RefPlane;
                var feature = model.Extension.GetLastFeatureAdded();
                Require(plane != null && feature?.GetTypeName2() == "RefPlane", "Không tạo được mặt phẳng chuẩn mate.");
                changes.Datums.Add((model, feature));
                feature.Name = "Kadai_MateDatum_" + feature.GetID();
                model.ClearSelection2(true);
                if (feature.Select2(false, 0)) model.BlankRefGeom();
                var result = ReadMatePlane(feature, component);
                Require(Math.Abs(Dot(result.Normal, normal)) > 1 - 1e-9, "Mặt phẳng chuẩn mate sai phương.");
                planes.Add(result);
                return result;
            }
            finally { model.ClearSelection2(true); ActivateAssembly(doc); }
        }

        private static void FloatForMate(ModelDoc2 doc, Component2 component)
        {
            if (!component.IsFixed()) return;
            doc.ClearSelection2(true);
            Require(component.Select4(false, null, false), "Không chọn được " + component.Name2 + " để bỏ Fix.");
            ((AssemblyDoc)doc).UnfixComponent();
            doc.ClearSelection2(true);
            Require(!component.IsFixed(), "Không bỏ Fix được cho " + component.Name2 + ".");
        }

        private void CreatePlaneMate(ModelDoc2 doc, MatePlane anchor, MatePlane part, Component2 positioned, double[] pose,
            string name, PackageMateChanges changes, bool coincident = false)
        {
            Require(anchor != null && part != null && Math.Abs(Dot(anchor.Normal, part.Normal)) > 1 - 1e-9,
                "Hai chuẩn đặt mate không song song: " + name + ".");
            double signed = Dot(part.Point.Zip(anchor.Point, (a, b) => a - b).ToArray(), anchor.Normal);
            double distance = Math.Abs(signed);
            var type = !coincident && distance > 1e-7 ? swMateType_e.swMateDISTANCE : swMateType_e.swMateCOINCIDENT;
            if (type == swMateType_e.swMateCOINCIDENT) distance = 0;
            bool flip = signed < 0;
            var feature = AddPlaneMate(doc, anchor, part, name, changes, type, distance, flip);
            if (type == swMateType_e.swMateDISTANCE && !AtMatePose(positioned, pose))
            {
                // SolidWorks can solve a distance on either side of the anchor plane.
                DeleteMateFeature(doc, feature);
                changes.Mates.Remove(feature);
                positioned.Transform2 = (MathTransform)((MathUtility)app.GetMathUtility()).CreateTransform(pose);
                AddPlaneMate(doc, anchor, part, name, changes, type, distance, !flip);
            }
            CheckMatePose(positioned, pose, name);
        }

        private static Feature AddPlaneMate(ModelDoc2 doc, MatePlane anchor, MatePlane part, string name,
            PackageMateChanges changes, swMateType_e type, double distance, bool flip)
        {
            doc.ClearSelection2(true);
            var select = ((SelectionMgr)doc.SelectionManager).CreateSelectData();
            select.Mark = 1;
            Require(anchor.Select(false, select) && part.Select(true, select), "Không chọn được mặt để tạo mate " + name + ".");
            int error = 0;
            var mate = ((AssemblyDoc)doc).AddMate5((int)type, (int)swMateAlign_e.swMateAlignCLOSEST, flip,
                distance, distance, distance, 0, 0, 0, 0, 0, false, false, 0, out error);
            var feature = mate as Feature ?? doc.Extension.GetLastFeatureAdded();
            if (mate != null && feature != null && feature.GetTypeName2().StartsWith("Mate")) changes.Mates.Add(feature);
            Require(mate != null && feature != null && changes.Mates.Contains(feature) &&
                error == (int)swAddMateError_e.swAddMateError_NoError, "SolidWorks không tạo được mate " + name + " (" + error + ").");
            feature.Name = name;
            doc.ClearSelection2(true);
            Require(feature.GetErrorCode2(out bool warning) == 0 && !warning, "Mate báo lỗi: " + name + ".");
            return feature;
        }

        private static void VerifyMatePlacement(ModelDoc2 doc, Component2 component, double[] original, bool allowUnderConstrained = false)
        {
            doc.EditRebuild3();
            CheckMatePose(component, original, component.Name2);
            var status = (swConstrainedStatus_e)component.GetConstrainedStatus();
            Require(!component.IsFixed() && (status == swConstrainedStatus_e.swFullyConstrained ||
                allowUnderConstrained && status == swConstrainedStatus_e.swUnderConstrained),
                "Mate chưa định vị đúng " + component.Name2 + " (trạng thái " + status + ").");
        }

        private static void CheckMatePose(Component2 component, double[] original, string step)
        {
            var pose = (double[])component.Transform2.ArrayData;
            var differences = pose.Take(13).Zip(original, (a, b) => a - b).ToArray();
            Require(differences.All(delta => Math.Abs(delta) <= MateTolerance),
                "Mate làm lệch vị trí " + step + ": " + string.Join(", ", differences.Select(delta =>
                    delta.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture))) + ".");
        }

        private static bool AtMatePose(Component2 component, double[] expected) =>
            ((double[])component.Transform2.ArrayData).Take(13)
                .Zip(expected, (a, b) => Math.Abs(a - b) <= MateTolerance).All(same => same);

        private void RollBackPackageMates(ModelDoc2 doc, PackageMateChanges changes)
        {
            if (changes.Mates.Count == 0 && changes.FloatedSources.Count == 0 && changes.Datums.Count == 0) return;
            ActivateAssembly(doc);
            foreach (var feature in changes.Mates.AsEnumerable().Reverse()) DeleteMateFeature(doc, feature);
            foreach (var entry in changes.FloatedSources)
            {
                if (entry.Component.IsFixed()) continue;
                entry.Component.Transform2 = entry.Pose;
                Require(entry.Component.Select4(false, null, false), "Không chọn được chi tiết nguồn để khôi phục Fix.");
                ((AssemblyDoc)doc).FixComponent();
                doc.ClearSelection2(true);
                Require(entry.Component.IsFixed(), "Không khôi phục được Fix cho chi tiết nguồn.");
            }
            try
            {
                foreach (var entry in changes.Datums.AsEnumerable().Reverse())
                {
                    ActivateAssembly(entry.Model);
                    DeleteMateFeature(entry.Model, entry.Feature);
                }
            }
            finally { ActivateAssembly(doc); }
        }

        private static void DeleteMateFeature(ModelDoc2 doc, Feature feature)
        {
            doc.ClearSelection2(true);
            Require(feature.Select2(false, 0) && doc.Extension.DeleteSelection2(0), "Không gỡ được mate hoặc chuẩn vừa tạo.");
            doc.ClearSelection2(true);
        }
    }
}
