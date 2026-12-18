using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands.Kadai
{
    // Writes new native documents into a separate package.
    internal sealed partial class KadaiNativePrototype
    {
        readonly ISldWorks app;
        private readonly string materialDatabasePath;
        private readonly string materialName;
        private readonly string bendTablePath;
        private readonly string partTemplate;
        private readonly string drawingTemplate;

        internal KadaiNativePrototype(ISldWorks app, string materialDatabasePath = null,
            string materialName = null, string bendTablePath = null, string partTemplate = null,
            string drawingTemplate = null)
        {
            this.app = app;
            this.partTemplate = partTemplate;
            this.drawingTemplate = drawingTemplate;
            if (materialDatabasePath == null && materialName == null && bendTablePath == null) return;
            Require(!string.IsNullOrWhiteSpace(materialName), "Specify the native material name.");
            Require(File.Exists(materialDatabasePath) && string.Equals(Path.GetExtension(materialDatabasePath),
                ".sldmat", StringComparison.OrdinalIgnoreCase), "Select an existing SolidWorks material database (.sldmat).");
            Require(File.Exists(bendTablePath), "Select an existing Sheet Metal bend table.");
            this.materialDatabasePath = Path.GetFullPath(materialDatabasePath);
            this.materialName = materialName;
            this.bendTablePath = Path.GetFullPath(bendTablePath);
        }
        static object[] Items(object value) { return value as object[] ?? new object[0]; }
        static double Dot(double[] a, double[] b) { return a.Zip(b, (x, y) => x * y).Sum(); }
        static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
        Feature SketchFeature(ModelDoc2 doc, Sketch sketch)
        {
            for (Feature f = doc.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "ProfileFeature" && app.IsSame(f.GetSpecificFeature2(), sketch) == 1) return f;
            throw new InvalidOperationException("Cannot resolve the new sketch by COM identity.");
        }
        private ModelDoc2 WritePart(KadaiProfile3D profile, double bottomMm, string path, List<KadaiJointCut> cuts,
            bool prototype, int uraNormal, bool opensAtBottom, Func<ModelDoc2, Dictionary<string, Feature>> addReferences,
            int quantity)
        {
            Require(!File.Exists(path), "Refusing to overwrite " + path);
            var local = KadaiJointGeometry.LocalPoints(profile, bottomMm);
            string template = partTemplate ?? app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            Require(File.Exists(template), "Missing native Part template: " + template);
            var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
            Require(doc != null, "Cannot create native Part.");
            try {
            doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear, (int)swLengthUnit_e.swMM);
            var surfaces = addReferences?.Invoke(doc);
            if (addReferences != null && app.IsSame(app.ActiveDoc, doc) != (int)swObjectEquality.swObjectSame)
            {
                // Inserting into the Assembly makes it active, including when a shared
                // Part skips linked surfaces. Native feature creation needs the Part active.
                int activationError = 0;
                var active = app.ActivateDoc3(doc.GetTitle(), false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationError);
                Require(active != null && app.IsSame(active, doc) == (int)swObjectEquality.swObjectSame,
                    "Không kích hoạt được Part để tạo feature " + profile.RibId + ": " + activationError);
            }
            Feature plane = null;
            for (Feature f = doc.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "RefPlane") { plane = f; break; }
            Require(plane != null && plane.Select2(false, 0), "Cannot select native sketch plane.");
            var sketch = doc.SketchManager;
            Sketch profileSketchObject;
            double[][] panelEnds = null;
            var panelSurfaces = surfaces?.Where(entry => entry.Key == PanelSurfaceKey ||
                entry.Key.StartsWith(PanelSurfaceKey + "-", StringComparison.Ordinal)).Select(entry => entry.Value).ToArray();
            double width = local[local.Length - 2][0];
            double stockHeight = local.Max(point => point[1]) + .01;
            sketch.InsertSketch(true);
            profileSketchObject = sketch.ActiveSketch;
            try
            {
                if (panelSurfaces?.Length > 0)
                    WithDrivingDimensions(doc, () => DrawDimensionedRectangle(doc, 0, 0, width, stockHeight));
                else if (!prototype)
                    WithDrivingDimensions(doc, () => DrawDimensionedRectangle(doc, 0, 0, width, local[0][1]));
                else
                    DrawPolygon(doc, local);
            }
            finally { sketch.AddToDB = false; sketch.InsertSketch(true); }
            var baseSketch = SketchFeature(doc, profileSketchObject);
            Require(baseSketch != null && baseSketch.Select2(false, 0), "Profile sketch missing.");
            baseSketch.Name = "Kadai_Profile_" + profile.RibId;
            var flange = InsertBaseFlange(doc, profile.ThicknessMeters);
            Require(flange != null, "Native Sheet Metal Base Flange failed.");
            flange.Name = "Kadai_BaseFlange_" + profile.RibId;
            if (panelSurfaces?.Length > 0)
            {
                var rear = surfaces.Where(pair => pair.Key.StartsWith(RearSurfacePrefix, StringComparison.Ordinal))
                    .Select(pair => pair.Value).ToArray();
                WithDrivingDimensions(doc, () => panelEnds = CutPanelSection(doc, plane, profile, panelSurfaces, rear, width, stockHeight));
            }
            if (profile.PanelVNotches.Length > 0)
                WithDrivingDimensions(doc, () => CutPanelVNotches(doc, plane, profile, panelEnds, local[local.Length - 2][0]));
            var tubeCuts = surfaces == null ? new List<Feature>() : CutTubeSeats(doc, plane, surfaces);
            if (materialDatabasePath != null) {
                doc.ClearSelection2(true);
                ((PartDoc)doc).SetMaterialPropertyName2(doc.ConfigurationManager.ActiveConfiguration.Name,
                    materialDatabasePath, materialName);
                SetSheetMetalBendTable(doc);
            }
            Feature cut = null;
            if (cuts.Count > 0)
            {
            doc.ClearSelection2(true); Require(plane.Select2(false, 0), "Cannot select slot plane.");
            sketch.InsertSketch(true);
            var slotSketchObject = sketch.ActiveSketch;
            try {
                if (surfaces != null)
                    WithDrivingDimensions(doc, () => DrawLinkedSlots(doc, slotSketchObject, cuts,
                        opensAtBottom || !surfaces.ContainsKey(cuts[0].SlotId), surfaces));
                else
                    foreach (var slot in cuts) DrawPolygon(doc, Rectangle(slot.Left, slot.Bottom, slot.Right, slot.Top));
            } finally { sketch.AddToDB = false; sketch.InsertSketch(true); }
            var slotSketch = SketchFeature(doc, slotSketchObject);
            Require(slotSketch != null && slotSketch.Select2(false, 0), "Slot sketch missing.");
            slotSketch.Name = "Kadai_Slots_" + profile.RibId;
            // Through-all both directions, NormalCut=true, single native Part body.
            cut = CutThroughSheet(doc, "Kadai_JointCut_" + profile.RibId);
            }
            if (cuts.Any(slot => slot.FootReliefHeight > 0))
            {
                doc.ClearSelection2(true);
                Require(plane.Select2(false, 0), "Không chọn được mặt phẳng cắt chừa cánh L.");
                sketch.InsertSketch(true);
                var relief = sketch.ActiveSketch;
                try
                {
                    WithDrivingDimensions(doc, () =>
                    {
                        foreach (var slot in cuts.Where(item => item.FootReliefHeight > 0))
                        {
                            double left = slot.FootReliefLeft < slot.Left ? slot.FootReliefLeft : slot.Right - .00002;
                            double right = slot.FootReliefRight > slot.Right ? slot.FootReliefRight : slot.Left + .00002;
                            DrawDimensionedRectangle(doc, left, -.001, right, slot.FootReliefHeight);
                        }
                    });
                }
                finally { sketch.InsertSketch(true); }
                Require(SketchFeature(doc, relief).Select2(false, 0), "Không chọn được sketch chừa cánh L.");
                CutThroughSheet(doc, "Kadai_FootRelief_" + profile.RibId);
            }
            if (profile.OrientationHole != null)
            {
                doc.EditRebuild3();
                WithDrivingDimensions(doc, () => DrawOrientationHole(doc, plane, profile));
            }
            if (profile.FootWidth > 0) InsertFootFlange(doc, profile);
            doc.EditRebuild3();
            Require(doc.Extension.NeedsRebuild2 == 0, "Part requires a rebuild.");
            var bodies = Items(((PartDoc)doc).GetBodies2(0, false)).OfType<Body2>().ToList();
            Require(bodies.Count == 1 && bodies[0].IsSheetMetal(), "Expected one native Sheet Metal body.");
            if (surfaces != null)
            {
                if (profile.FootWidth == 0)
                {
                    var solid = bodies[0];
                    bool low = solid.GetExtremePoint(0, 0, -1, out _, out _, out double zMin);
                    bool high = solid.GetExtremePoint(0, 0, 1, out _, out _, out double zMax);
                    Require(low && high && Math.Abs(zMin + profile.ThicknessMeters) < .00002 && Math.Abs(zMax) < .00002,
                        FormattableString.Invariant($"Độ dày Sheet Metal lệch mặt phẳng thanh {profile.RibId}: Z={zMin * 1000:0.###}…{zMax * 1000:0.###} mm."));
                }
                RemoveReferenceBodies(doc, surfaces.Values);
            }
            bool warning;
            if (cut != null) Require(cut.GetErrorCode2(out warning) == 0 && !warning, "Cut rebuild error/warning.");
            foreach (var tubeCut in tubeCuts)
                Require(tubeCut.GetErrorCode2(out warning) == 0 && !warning, "Lỗi rebuild " + tubeCut.Name);
            var flat = FindFlatPattern(doc);
            Require(flat.SetSuppression2(1, 1, null), "Cannot unsuppress Flat Pattern."); doc.EditRebuild3();
            Require(flat.GetErrorCode2(out warning) == 0 && !warning, "Flat Pattern failed.");
            Require(flat.SetSuppression2(0, 1, null), "Cannot restore folded Part."); doc.EditRebuild3();
            VerifyManufacturingSettings(doc, profile.ThicknessMeters);
            if (!prototype) CreateBaseLayoutGuides(doc, profile, local[local.Length - 2][0]);
            if (!prototype)
                CreateRibMateCenter(doc, plane, profile.ThicknessMeters, MateCenterName);
            if (uraNormal != 0) PaintUra(doc, uraNormal);
            doc.Extension.CustomPropertyManager[""].Add3("Kadai_RibId", 30, profile.RibId, 2);
            if (quantity > 1)
            {
                string units = quantity.ToString(System.Globalization.CultureInfo.InvariantCulture);
                doc.Extension.CustomPropertyManager[""].Add3("Kadai_Quantity", 30, units, 2);
                doc.Extension.CustomPropertyManager[doc.ConfigurationManager.ActiveConfiguration.Name].Add3("数量", 30, units, 2);
                doc.Extension.CustomPropertyManager[""].Add3("数量", 30, units, 2);
            }
            if (prototype) doc.Extension.CustomPropertyManager[""].Add3("Kadai_Status", 30, "PROTOTYPE - NOT FOR MANUFACTURE", 2);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            int error = 0, saveWarning = 0;
            bool saved = surfaces == null
                ? doc.Extension.SaveAs(path, 0, 1, null, ref error, ref saveWarning)
                : doc.Save3(1, ref error, ref saveWarning);
            Require(saved && error == 0 && saveWarning == 0,
                "Saving prototype failed: " + error + "/" + saveWarning);
            return doc;
            } catch { try { app.CloseDoc(doc.GetTitle()); } catch { } throw; }
        }

        private const double FootBendRadius = .0001;

        private static Feature InsertBaseFlange(ModelDoc2 doc, double thickness)
        {
            var allowance = doc.FeatureManager.CreateCustomBendAllowance();
            allowance.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
            allowance.KFactor = .5;
            return doc.FeatureManager.InsertSheetMetalBaseFlange2(thickness, false,
                FootBendRadius, 0, 0, false, 0, 0, 0, allowance, true, 0, 0, 0, .5, true, false, true, true);
        }

        private static void InsertFootFlange(ModelDoc2 doc, KadaiProfile3D profile)
        {
            Require(profile.FootWidth > profile.ThicknessMeters + FootBendRadius,
                "Chiều rộng cánh L của " + profile.RibId + " phải lớn hơn bề dày cộng bán kính uốn.");
            doc.EditRebuild3();
            double z = profile.ReverseFoot ? -profile.ThicknessMeters : 0;
            Body2 Solid() => Items(((PartDoc)doc).GetBodies2(0, false)).OfType<Body2>().Single();
            var stations = BottomEdges().Select(edge => edge.Station).OrderBy(station => station).ToArray();
            Require(stations.Length > 0, "Không tìm được cạnh dưới để bẻ L ở " + profile.RibId + ".");
            for (int index = 0; index < stations.Length; index++)
            {
                // A slot can split a straight edge into several disconnected segments.
                // Each native bend changes topology; reselect the next unused edge on the live body.
                double station = stations[index];
                var edge = BottomEdges().SingleOrDefault(item => Math.Abs(item.Station - station) < 1e-7).Edge;
                Require(edge != null, "Mất cạnh dưới sau khi bẻ L ở " + profile.RibId + ".");
                doc.ClearSelection2(true);
                var sketch = doc.InsertSketchForEdgeFlange(edge, Math.PI / 2, false) as Feature;
                Require(sketch != null, "SolidWorks không tạo được sketch cánh L ở " + profile.RibId + ".");
                doc.ClearSelection2(true);
                var definition = doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmEdgeFlange) as EdgeFlangeFeatureData;
                Require(definition != null, "Không tạo được định nghĩa Edge Flange ở " + profile.RibId + ".");
                int edgeError = definition.AddEdges(new[] { edge }, new[] { sketch });
                Require(edgeError == 0, $"SolidWorks không nhận cạnh bẻ L ở {profile.RibId}, " +
                    $"đoạn {index + 1}/{stations.Length} tại {station * 1000:F2} mm, mã {(swEdgeFlangeError_e)edgeError} ({edgeError}).");
                definition.BendAngle = Math.PI / 2;
                definition.PositionType = (int)swFlangePositionTypes_e.swFlangePositionTypeMaterialInside;
                definition.OffsetDistance = profile.FootWidth;
                definition.UseDefaultBendRadius = true;
                definition.UseDefaultBendAllowance = true;
                definition.UseDefaultBendRelief = true;
                var feature = doc.FeatureManager.CreateFeature(definition);
                doc.EditRebuild3();
                Require(feature != null, $"SolidWorks từ chối Edge Flange ở {profile.RibId}, đoạn {index + 1}/{stations.Length}.");
                int error = feature.GetErrorCode2(out bool warning);
                var settings = feature.GetDefinition() as EdgeFlangeFeatureData;
                Require(error == 0 && !warning && settings != null && Math.Abs(settings.OffsetDistance - profile.FootWidth) < 1e-7,
                    $"Edge Flange {profile.RibId}, đoạn {index + 1}, mã {error}, cảnh báo {warning}, rộng {settings?.OffsetDistance * 1000:G6} mm.");
                feature.Name = "Kadai_EdgeFlange_" + profile.RibId + "_" + (index + 1).ToString("D2");
            }
            var box = (double[])Solid().GetBodyBox();
            double extension = profile.ReverseFoot ? -box[2] - profile.ThicknessMeters : box[5];
            Require(Math.Abs(box[1]) < .00001 && Math.Abs(extension - profile.FootWidth) < .00001,
                "Cánh L của " + profile.RibId + " lệch mặt base hoặc hướng bẻ.");

            IEnumerable<(Edge Edge, double Station)> BottomEdges()
            {
                foreach (var edge in Items(Solid().GetEdges()).OfType<Edge>())
                {
                    if (!(edge.GetCurve() is Curve line) || !line.IsLine() ||
                        !(edge.GetStartVertex() is Vertex start) || !(edge.GetEndVertex() is Vertex end)) continue;
                    var a = (double[])start.GetPoint();
                    var b = (double[])end.GetPoint();
                    if (Math.Abs(a[1]) < 1e-7 && Math.Abs(b[1]) < 1e-7 && Math.Abs(a[2] - z) < 1e-7 &&
                        Math.Abs(b[2] - z) < 1e-7 && Math.Abs(a[0] - b[0]) > 1e-7)
                        yield return (edge, (a[0] + b[0]) / 2);
                }
            }
        }

        internal Body2 CreateFootPreview(ModelDoc2 assembly, KadaiProfile3D profile)
        {
            string template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            Require(File.Exists(template), "Cần chọn Default Part Template của SolidWorks để Preview cánh L.");
            var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
            Require(doc != null, "Không mở được Part tạm để Preview cánh L.");
            Body2 preview = null;
            try
            {
                var plane = TubeFeatures(doc).FirstOrDefault(feature => feature.GetTypeName2() == "RefPlane");
                Require(plane != null && plane.Select2(false, 0), "Không chọn được mặt sketch Preview cánh L.");
                var origin = profile.PointsWorldMeters.Last();
                double bottom = Dot(origin, profile.HeightDirection) * 1000;
                var sketches = doc.SketchManager;
                sketches.InsertSketch(true);
                var sketch = sketches.ActiveSketch;
                DrawPolygon(doc, KadaiJointGeometry.LocalPoints(profile, bottom));
                sketches.InsertSketch(true);
                Require(SketchFeature(doc, sketch).Select2(false, 0) && InsertBaseFlange(doc, profile.ThicknessMeters) != null,
                    "Không tạo được phôi Preview cánh L.");
                if (profile.OrientationHole != null)
                    WithDrivingDimensions(doc, () => DrawOrientationHole(doc, plane, profile));
                InsertFootFlange(doc, profile);
                var body = Items(((PartDoc)doc).GetBodies2(0, false)).OfType<Body2>().Single();
                preview = body.Copy() as Body2;
                var transform = (MathTransform)((MathUtility)app.GetMathUtility()).CreateTransform(
                    RibPlacement(profile, bottom, null, -profile.ThicknessMeters / 2));
                Require(preview != null && preview.ApplyTransform(transform), "Không đặt được Preview cánh L lên base.");
                return preview;
            }
            catch
            {
                if (preview != null) Marshal.ReleaseComObject(preview);
                throw;
            }
            finally
            {
                app.CloseDoc(doc.GetTitle());
                ActivateAssembly(assembly);
            }
        }

        private static Feature FindSheetMetalFeature(ModelDoc2 doc)
        {
            for (Feature feature = doc.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                if (feature.GetTypeName2() == "SheetMetal") return feature;
            throw new InvalidOperationException("Native Sheet Metal feature missing.");
        }

        private static Feature FindFlatPattern(ModelDoc2 doc)
        {
            for (var feature = doc.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                if (feature.GetTypeName2() == "FlatPattern") return feature;
            throw new InvalidOperationException("Part chưa có feature Flat Pattern.");
        }

        private void SetSheetMetalBendTable(ModelDoc2 doc)
        {
            var feature = FindSheetMetalFeature(doc);
            var settings = feature.GetDefinition() as SheetMetalFeatureData;
            Require(settings != null && settings.AccessSelections(doc, null), "Cannot edit native Sheet Metal settings.");
            bool committed = false;
            try
            {
                int status = settings.SetOverrideDefaultParameter2(
                    (int)swSheetMetalOverrideDefaultParameters_e.swSheetMetalOverrideDefaultParameters_BendAllowance, true);
                Require(status == 0, "Cannot override native body bend allowance: " + status);
                // SW 2024 SP5 accepts the company .xlsx through the body feature's direct
                // properties. Passing ICustomBendAllowance into Base Flange drops the file.
                if (settings.UseMaterialSheetMetalParameters) settings.UseMaterialSheetMetalParameters = false;
                settings.BendAllowanceType = (int)swBendAllowanceTypes_e.swBendAllowanceBendTable;
                settings.BendTableFile = bendTablePath;
                committed = feature.ModifyDefinition(settings, doc, null);
                Require(committed, "SolidWorks rejected the selected Sheet Metal bend table.");
            }
            finally { if (!committed) settings.ReleaseSelectionAccess(); }
        }

        private void VerifyManufacturingSettings(ModelDoc2 doc, double expectedThickness)
        {
            if (materialDatabasePath == null) return;
            VerifyMaterial((PartDoc)doc, doc.ConfigurationManager.ActiveConfiguration.Name);
            VerifySheetMetalSettings(doc, expectedThickness);
        }

        private void VerifySheetMetalSettings(ModelDoc2 doc, double expectedThickness)
        {
            if (bendTablePath == null) return;
            var settings = FindSheetMetalFeature(doc).GetDefinition() as SheetMetalFeatureData;
            Require(settings != null && Math.Abs(settings.Thickness - expectedThickness) <= 1e-8,
                "SolidWorks did not retain the specified Sheet Metal thickness.");
            var allowance = settings.GetCustomBendAllowance();
            int tableType = (int)swBendAllowanceTypes_e.swBendAllowanceBendTable;
            Require(!settings.UseMaterialSheetMetalParameters && settings.BendAllowanceType == tableType &&
                string.Equals(settings.BendTableFile, bendTablePath, StringComparison.OrdinalIgnoreCase) &&
                allowance?.Type == tableType && string.Equals(allowance.BendTableFile, bendTablePath, StringComparison.OrdinalIgnoreCase),
                "SolidWorks did not retain the selected bend table. Read " + allowance?.Type + " / " + allowance?.BendTableFile);
        }

        private void VerifyMaterial(PartDoc part, string configuration)
        {
            if (materialDatabasePath == null) return;
            string material = part.GetMaterialPropertyName2(configuration, out string database);
            Require(string.Equals(materialName, material, StringComparison.Ordinal)
                && string.Equals(Path.GetFileNameWithoutExtension(materialDatabasePath),
                    Path.GetFileNameWithoutExtension(database), StringComparison.OrdinalIgnoreCase),
                "SolidWorks không giữ vật liệu đã chọn trong cấu hình " + configuration + ". Đọc được " + database + " / " + material + ".");
        }

        internal void WriteNewPackage(KadaiPlan plan, List<KadaiProfile3D> profiles, string directory,
            double jointHeightMm, double jointDepthClearanceMm, bool export, string assemblyTemplate, Action<string> progress)
        {
            // Validate the entire grid before opening or writing any output document.
            var cuts = KadaiJointGeometry.Build(plan, profiles, jointHeightMm, jointDepthClearanceMm);
            WritePackage(plan, profiles, cuts, directory, export, assemblyTemplate, progress);
        }

        internal void InsertLayout(KadaiPreviewBackend.SlottedLayout layout, ModelDoc2 targetAssembly,
            string directory, KadaiPanelSource panel, KadaiBaseDatum datum, Action<string> progress,
            KadaiApplyOptions options, Action<ModelDoc2, View> dimensionView,
            Func<ModelDoc2, View, SketchSegment, View> createSection = null)
        {
            Require(targetAssembly is AssemblyDoc, "Chọn Assembly đích để chèn thanh Kadai.");
            WritePackage(layout.Plan, layout.Blanks, layout.Joints, directory, true, null, progress,
                targetAssembly, panel, options, dimensionView, layout.Tubes, createSection, datum);
        }

        private static string PartName(string ribId, string packageName)
        {
            return packageName == null ? ribId : packageName + "-" + ribId;
        }

        private void WritePackage(KadaiPlan plan, List<KadaiProfile3D> profiles,
            Dictionary<string, List<KadaiJointCut>> cuts, string directory, bool export, string assemblyTemplate,
            Action<string> progress, ModelDoc2 targetAssembly = null, KadaiPanelSource panel = null,
            KadaiApplyOptions options = null, Action<ModelDoc2, View> dimensionView = null, KadaiTubeLayout tubes = null,
            Func<ModelDoc2, View, SketchSegment, View> createSection = null, KadaiBaseDatum datum = null)
        {
            directory = Path.GetFullPath(directory);
            Require(!Directory.Exists(directory) && !File.Exists(directory), "A new output folder is required.");
            Directory.CreateDirectory(directory);
            bool prototype = targetAssembly == null;
            Dictionary<string, string> sharedParts = prototype ? null : KadaiJointGeometry.SharedParts(profiles, cuts,
                plan.Settings.BottomMm, options.UraSide);
            var partQuantities = sharedParts?.Values.GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
            if (!prototype)
            {
                Require(panel?.PanelComponent != null && !string.IsNullOrEmpty(targetAssembly.GetPathName()),
                    "Lưu Assembly trước để SolidWorks giữ tham chiếu mặt panel.");
                Require(!app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swExternalReferencesDisable)
                    && app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swAllowCreationOfReferencesExternalToModel),
                    "Bật tạo External References trong System Options của SolidWorks để tạo thanh Kadai liên kết.");
                profiles = profiles.OrderByDescending(profile => plan.Settings.OpensAtBottom(profile.Direction)).ToList();
            }
            string incomplete = Path.Combine(directory, "INCOMPLETE.txt");
            File.WriteAllText(incomplete, "Kadai generation has not completed.");
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var rows = new List<string> { "SlotId,RibId,MatingRibId,LeftMm,RightMm,BottomMm,TopMm" };
            foreach (var profile in profiles)
                foreach (var cut in cuts[profile.RibId])
                    rows.Add(string.Join(",", cut.SlotId, profile.RibId, cut.MatingRibId,
                        (cut.Left * 1000).ToString("R", culture), (cut.Right * 1000).ToString("R", culture),
                        (cut.Bottom * 1000).ToString("R", culture), (cut.Top * 1000).ToString("R", culture)));
            File.WriteAllLines(Path.Combine(directory, "JointPlan.csv"), rows);
            File.WriteAllLines(Path.Combine(directory, "Stations.csv"),
                new[] { "RibId,StationKey" }.Concat(plan.LongRibs.Concat(plan.CrossRibs)
                    .Select(rib => rib.Id + "," + rib.StationKey)));
            ModelDoc2 assemblyDoc = targetAssembly;
            var added = new List<Component2>(profiles.Count);
            var componentsById = new Dictionary<string, Component2>();
            var bom = new List<string> { "RibId,Part,Quantity,Status" };
            Feature baseLayoutSketch = null;
            string complete = Path.Combine(directory, "PASS.txt");
            var mateChanges = new PackageMateChanges();
            string step = prototype ? "Tạo Assembly" : "Kích hoạt Assembly đích";
            Action<string> markStep = message =>
            {
                step = message;
                File.WriteAllText(incomplete, step);
            };
            try
            {
                markStep(step);
                if (prototype) assemblyDoc = StartAssembly(AssemblyPath(directory, null), assemblyTemplate);
                else ActivateAssembly(assemblyDoc);
                var tubeComponents = new List<Component2>();
                if (tubes != null)
                {
                    markStep("Tạo ống trong Assembly");
                    progress?.Invoke(step);
                    InsertTubes(assemblyDoc, directory, panel, tubes, options, added, tubeComponents, bom, message =>
                    {
                        markStep(message);
                        progress?.Invoke(message);
                    });
                }
                var partPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var profile in profiles)
                {
                    string representative = prototype ? profile.RibId : sharedParts[profile.RibId];
                    int quantity = prototype ? 1 : partQuantities[representative];
                    string name = options == null ? profile.RibId : options.PartName(representative);
                    int uraNormal = options == null ? 0 :
                        (int)options.UraSide(profile.RibId) * Math.Sign(Dot(PartNormal(profile), profile.ExtrusionDirection));
                    string partPath = Path.Combine(directory, name + ".SLDPRT");
                    if (!prototype && partPaths.TryGetValue(representative, out string reusable))
                    {
                        markStep("Chèn thêm thanh " + profile.RibId + " dùng Part " + name);
                        progress?.Invoke(step);
                        int loadError = 0, loadWarning = 0;
                        var openPart = app.GetOpenDocumentByName(reusable) as ModelDoc2;
                        var shared = openPart ?? app.OpenDoc6(reusable, (int)swDocumentTypes_e.swDocPART,
                            (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref loadError, ref loadWarning) as ModelDoc2;
                        Require(shared != null && loadError == 0, "Không nạp được Part dùng chung " + name + ".");
                        try
                        {
                            componentsById.Add(profile.RibId, InsertPartAtTransform(assemblyDoc, reusable, profile,
                                plan.Settings.BottomMm, panel.LayoutPlacement, -profile.ThicknessMeters * .5, added));
                        }
                        finally { if (openPart == null) app.CloseDoc(shared.GetTitle()); }
                        continue;
                    }
                    markStep("Tạo Part " + name);
                    progress?.Invoke(step);
                    bool opensAtBottom = plan.Settings.OpensAtBottom(profile.Direction);
                    Func<ModelDoc2, Dictionary<string, Feature>> addReferences = null;
                    if (!prototype)
                    {
                        addReferences = partDoc =>
                        {
                            SaveBlankPart(partDoc, partPath);
                            var component = InsertPartAtTransform(assemblyDoc, partPath, profile, plan.Settings.BottomMm,
                                panel.LayoutPlacement, -profile.ThicknessMeters * .5, added);
                            componentsById.Add(profile.RibId, component);
                            markStep("Gắn tham chiếu " + name);
                            return quantity > 1 ? new Dictionary<string, Feature>() : AddLinkedFaces(assemblyDoc, partDoc, component, profile, cuts[profile.RibId],
                                panel, opensAtBottom, componentsById, cuts, tubes, tubeComponents);
                        };
                    }
                    var part = WritePart(profile, plan.Settings.BottomMm, partPath, cuts[profile.RibId], prototype, uraNormal,
                        opensAtBottom, addReferences, quantity);
                    partPaths.Add(representative, partPath);
                    try
                    {
                        if (prototype && export)
                        {
                            markStep("Xuất DXF " + name);
                            ExportFlatDxf(part, Path.Combine(directory, name + ".dxf"));
                        }
                        // Insert before the Drawing can close or replace the Part's open document.
                        // AddComponent5 requires the Part to remain loaded.
                        markStep("Chèn vào Assembly " + name);
                        if (prototype)
                            bom.Add(InsertOpenPart(assemblyDoc, part, partPath, profile, plan.Settings.BottomMm,
                                null, true, added));
                        else
                            bom.Add(BomRow(representative, partPath, false, quantity));
                        if (export)
                        {
                            string drawingPath = Path.Combine(directory, name + ".SLDDRW");
                            CreateFlatDrawing(partPath, drawingPath, prototype,
                                detail => markStep(detail + " " + name), part, uraNormal, dimensionView,
                                profile, cuts[profile.RibId], createSection);
                            markStep("Đóng Drawing " + name);
                            app.CloseDoc(drawingPath);
                        }
                    }
                    finally { app.CloseDoc(partPath); }
                }
                markStep(prototype ? "Kiểm tra và lưu Assembly" : "Kiểm tra các thanh vừa chèn");
                progress?.Invoke(step);
                void CompletePackage()
                {
                    File.WriteAllText(complete, prototype ? "Native prototype only; production gate closed." : "Kadai components inserted.");
                    File.Delete(incomplete);
                }
                if (prototype)
                {
                    SaveAssembly(assemblyDoc, AssemblyPath(directory, null), profiles.Count, bom);
                    CompletePackage();
                }
                else
                {
                    var ribs = added.Skip(tubeComponents.Count).ToList();
                    VerifyInsertedRibs(assemblyDoc, ribs, profiles, markStep, plan.Settings.GuideStations == null ? null : panel, plan.Settings.Braces != null);
                    if (tubes != null)
                    {
                        markStep("Kiểm tra giao thể tích sau cắt giữa ống, gân và panel");
                        VerifyInsertedTubes(assemblyDoc, panel, tubes, tubeComponents, ribs);
                    }
                    File.WriteAllLines(Path.Combine(directory, "BOM.csv"), bom);
                    markStep(plan.Settings.GuideStations != null ? "Tạo mate theo đế và hướng từng tấm" : "Tạo mate theo đế và chuỗi pitch");
                    progress?.Invoke(step);
                    CreatePackageMates(assemblyDoc, plan, panel, datum, componentsById, tubeComponents, mateChanges);
                    markStep("Cập nhật sketch vị trí tấm trên mặt đế");
                    progress?.Invoke(step);
                    CreateBaseLayoutSketch(assemblyDoc, datum.Source, componentsById, Path.GetFileName(directory),
                        out baseLayoutSketch, CompletePackage);
                }
            }
            catch (Exception ex)
            {
                var failure = new InvalidOperationException(step + " — " + ex.Message, ex);
                if (!prototype && added.Count > 0)
                {
                    try
                    {
                        if (baseLayoutSketch != null) RemoveBaseLayoutSketch(assemblyDoc, datum.Source, baseLayoutSketch);
                    }
                    catch (Exception rollback)
                    {
                        failure = new InvalidOperationException(failure.Message +
                            "\nKhông thể gỡ sketch Kadai vừa tạo trên mặt đế.", new AggregateException(failure, rollback));
                    }
                    try { RollBackPackageMates(assemblyDoc, mateChanges); }
                    catch (Exception rollback)
                    {
                        failure = new InvalidOperationException(failure.Message +
                            "\nKhông thể hoàn tác hết mate vừa tạo trong Assembly.", new AggregateException(failure, rollback));
                    }
                    try { RemoveInsertedRibs(assemblyDoc, added); }
                    catch (Exception rollback)
                    {
                        failure = new InvalidOperationException(failure.Message +
                            "\nKhông thể gỡ hết các thanh Kadai vừa chèn. Hãy kiểm tra Assembly trước khi lưu.",
                            new AggregateException(failure, rollback));
                    }
                }
                try
                {
                    File.WriteAllText(incomplete, failure.ToString());
                    File.Delete(complete);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw failure;
            }
            finally { if (prototype && assemblyDoc != null) CloseAssembly(assemblyDoc); }
        }
        internal void ExportFlatDxf(ModelDoc2 doc, string path)
        {
            Require(!File.Exists(path), "Refusing to overwrite DXF.");
            doc.ClearSelection2(true);
            Require(((PartDoc)doc).ExportToDWG2(path, doc.GetPathName(), 1, true,
                null, false, false, 1, null), "Flat Pattern DXF export failed.");
            Require(File.Exists(path) && new FileInfo(path).Length > 0, "Missing DXF output.");
        }

        internal void CreateAssembly(List<KadaiProfile3D> profiles, string directory, double bottomMm, string explicitTemplate = null,
            string packageName = null, double[] placement = null)
        {
            string path = AssemblyPath(directory, packageName);
            var doc = StartAssembly(path, explicitTemplate);
            var openedParts = new List<string>();
            try
            {
                var bom = new List<string> { "RibId,Part,Quantity,Status" };
                foreach (var profile in profiles)
                {
                    string partPath = Path.Combine(directory, PartName(profile.RibId, packageName) + ".SLDPRT");
                    int error = 0, warning = 0;
                    var part = app.GetOpenDocumentByName(partPath) as ModelDoc2;
                    if (part == null)
                    {
                        part = app.OpenDoc6(partPath, 1, 3, "", ref error, ref warning) as ModelDoc2;
                        Require(part != null, "Cannot load prototype Part for Assembly: " + partPath + " error/warning=" + error + "/" + warning);
                        if (string.Equals(part.GetPathName(), partPath, StringComparison.OrdinalIgnoreCase))
                            openedParts.Add(partPath);
                    }
                    bom.Add(InsertOpenPart(doc, part, partPath, profile, bottomMm, placement, packageName == null));
                }
                SaveAssembly(doc, path, profiles.Count, bom);
            }
            finally
            {
                CloseAssembly(doc);
                foreach (string partPath in openedParts) app.CloseDoc(partPath);
            }
        }

        private static string AssemblyPath(string directory, string packageName)
        {
            return Path.Combine(directory, (packageName ?? "Kadai-Prototype") + ".SLDASM");
        }

        private ModelDoc2 StartAssembly(string path, string explicitTemplate)
        {
            Require(!File.Exists(path), "Refusing to overwrite Assembly.");
            string template = explicitTemplate ?? app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateAssembly);
            Require(File.Exists(template), "Missing Assembly template.");
            var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
            Require(doc != null, "Cannot create Assembly.");
            return doc;
        }

        private string InsertOpenPart(ModelDoc2 doc, ModelDoc2 part, string partPath, KadaiProfile3D profile,
            double bottomMm, double[] placement, bool prototype, List<Component2> added = null)
        {
            Require(string.Equals(part.GetPathName(), partPath, StringComparison.OrdinalIgnoreCase), "Part filename conflict with another open document.");
            VerifyManufacturingSettings(part, profile.ThicknessMeters);
            var body = Items(((PartDoc)part).GetBodies2(0, false)).OfType<Body2>().Single();
            var box = (double[])body.GetBodyBox();
            InsertPartAtTransform(doc, partPath, profile, bottomMm, placement, (box[2] + box[5]) / 2, added);
            return BomRow(profile.RibId, partPath, prototype);
        }

        private Component2 InsertPartAtTransform(ModelDoc2 doc, string partPath, KadaiProfile3D profile,
            double bottomMm, double[] placement, double centerZ, List<Component2> added)
        {
            var data = RibPlacement(profile, bottomMm, placement, centerZ);
            var transform = (MathTransform)((MathUtility)app.GetMathUtility()).CreateTransform(data);
            ActivateAssembly(doc);
            var assembly = (AssemblyDoc)doc;
            var component = assembly.AddComponent5(partPath, 0, "", false, "", 0, 0, 0);
            Require(component != null, "Cannot insert rib component: " + profile.RibId);
            added?.Add(component);
            component.Transform2 = transform;
            var actual = (double[])component.Transform2.ArrayData;
            Require(Enumerable.Range(0, 13).All(i => Math.Abs(actual[i] - data[i]) < 1e-8), "Assembly transform differs from source frame.");
            Require(component.Select4(false, null, false), "Cannot select rib component: " + profile.RibId);
            assembly.FixComponent();
            doc.ClearSelection2(true);
            Require(component.IsFixed(), "Cannot fix rib component: " + profile.RibId);
            return component;
        }

        private static double[] RibPlacement(KadaiProfile3D profile, double bottomMm, double[] placement, double centerZ)
        {
            double[] a = profile.AlongDirection, h = profile.HeightDirection;
            var n = PartNormal(profile);
            var origin = (double[])profile.PointsWorldMeters[0].Clone();
            double localHeight = Dot(origin, h) - bottomMm * .001;
            for (int k = 0; k < 3; k++) origin[k] -= h[k] * localHeight + n[k] * centerZ;
            if (placement != null)
            {
                a = KadaiPreviewBackend.IntoPanelFrame(a, placement, null, false);
                h = KadaiPreviewBackend.IntoPanelFrame(h, placement, null, false);
                n = KadaiPreviewBackend.IntoPanelFrame(n, placement, null, false);
                origin = KadaiPreviewBackend.IntoPanelFrame(origin, placement, null, true);
            }
            return a.Concat(h).Concat(n).Concat(origin).Concat(new[] { 1d, 0, 0, 0 }).ToArray();
        }

        private static string BomRow(string ribId, string partPath, bool prototype, int quantity = 1)
        {
            string partFile = Path.GetFileName(partPath);
            if (partFile.Contains(",")) partFile = "\"" + partFile + "\"";
            return ribId + "," + partFile + "," + quantity + "," + (prototype ? "PROTOTYPE" : "KADAI");
        }

        private void ActivateAssembly(ModelDoc2 doc)
        {
            int error = 0;
            var active = app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error) as ModelDoc2;
            Require(active != null && app.IsSame(active, doc) == 1, "Không kích hoạt được Assembly đích: " + error);
        }

        private static double[] PartNormal(KadaiProfile3D profile)
        {
            var a = profile.AlongDirection;
            var h = profile.HeightDirection;
            return new[] { a[1] * h[2] - a[2] * h[1], a[2] * h[0] - a[0] * h[2], a[0] * h[1] - a[1] * h[0] };
        }

        private static void PaintUra(ModelDoc2 part, int uraNormal)
        {
            var body = Items(((PartDoc)part).GetBodies2(0, false)).OfType<Body2>().Single();
            var face = Items(body.GetFaces()).OfType<Face2>().Where(candidate =>
                candidate.Normal is double[] normal && uraNormal * normal[2] > .999999).OrderByDescending(candidate => candidate.GetArea()).First();
            var pink = KadaiUraAppearance.MaterialValues();
            int configuration = (int)swInConfigurationOpts_e.swThisConfiguration;
            face.SetMaterialPropertyValues2(pink, configuration, null);
            var actual = face.GetMaterialPropertyValues2(configuration, null) as double[];
            Require(actual != null && actual.Length == pink.Length &&
                actual.Zip(pink, (a, b) => Math.Abs(a - b)).All(delta => delta < .005),
                "SolidWorks không giữ màu hồng của mặt ウラ.");
        }

        private void VerifyInsertedRibs(ModelDoc2 doc, List<Component2> added, List<KadaiProfile3D> profiles,
            Action<string> markStep, KadaiPanelSource guidePanel, bool independent)
        {
            ActivateAssembly(doc);
            doc.EditRebuild3();
            var assembly = (AssemblyDoc)doc;
            var paths = new HashSet<string>(Items(assembly.GetComponents(true)).OfType<Component2>()
                .Select(component => component.GetPathName()), StringComparer.OrdinalIgnoreCase);
            Require(added.Count == profiles.Count && added.All(component =>
                component.IsFixed() && paths.Contains(component.GetPathName())),
                "Thiếu thanh mới hoặc có thanh chưa được cố định trong Assembly.");
            markStep("Kiểm tra giao thể tích các thanh dọc và ngang");
            var longitudinal = new List<Body2>();
            var transverse = new List<Body2>();
            var panels = new List<Body2>();
            try
            {
                var modeler = (Modeler)app.GetModeler();
                if (guidePanel != null)
                {
                    foreach (var source in guidePanel.Faces.GroupBy(s => s.PanelComponent.Name2).Select(g => g.First()))
                    {
                        // Imported panels can also contain a hidden, unfolded manufacturing body.
                        // Always include selected solids, even when their bodies are hidden.
                        var bodies = Items(((PartDoc)source.PanelPart).GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<Body2>();
                        if (independent)
                        {
                            var picked = guidePanel.Faces.Where(f => f.PanelComponent.Name2 == source.PanelComponent.Name2)
                                .Select(f => f.PanelPart.Extension.GetObjectByPersistReference3(
                                    Convert.FromBase64String(f.PersistentReferenceEncoded), out _) as Face2)
                                .Select(f => f?.GetBody()).Where(b => b != null).ToArray();
                            Require(picked.Length > 0, "Mất tham chiếu panel khi kiểm tra gân.");
                            bodies = bodies.Where(b => b.Visible || picked.Any(s => app.IsSame(b, s) == 1));
                        }
                        foreach (var body in bodies) panels.Add(CopyPlacedBody(body, source.PanelComponent));
                    }
                }
                for (int i = 0; i < added.Count; i++)
                {
                    var component = added[i];
                    var part = component.GetModelDoc2() as PartDoc;
                    Require(part != null, "Không đọc được Part vừa chèn để kiểm tra giao thể tích.");
                    var modelBody = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<Body2>().Single();
                    var copy = modelBody.Copy() as Body2;
                    Require(copy != null, "Không sao chép được body để kiểm tra giao thể tích.");
                    var group = profiles[i].Direction == KadaiRibDirection.Longitudinal ? longitudinal : transverse;
                    group.Add(copy);
                    Require(copy.ApplyTransform(component.Transform2), "Không đưa được body vào hệ tọa độ Assembly.");
                    if (guidePanel != null)
                    {
                        object a = null, b = null, overlap = null;
                        if (panels.Count > 0)
                            Require(!modeler.CheckInterference3(new[] { copy }, panels.ToArray(), 0, ref a, ref b, ref overlap),
                                profiles[i].RibId + " còn cấn panel qua bề dày. Kiểm tra mặt tỳ hoặc đổi vị trí chia trên đường dẫn.");
                        if (group.Count > 1)
                            Require(!modeler.CheckInterference3(new[] { copy }, group.Take(group.Count-1).ToArray(), 0, ref a, ref b, ref overlap),
                                profiles[i].RibId + " cấn tấm cùng dãy. Kiểm tra hướng tấm và khoảng chừa.");
                    }
                }
                if (longitudinal.Count > 0 && transverse.Count > 0)
                {
                    object facesA = null, facesB = null, common = null;
                    Require(!modeler.CheckInterference3(longitudinal.ToArray(), transverse.ToArray(), 0, ref facesA, ref facesB, ref common),
                        "Các thanh Kadai vừa chèn bị giao thể tích.");
                }
            }
            finally
            {
                foreach (var copy in longitudinal.Concat(transverse).Concat(panels)) Marshal.ReleaseComObject(copy);
            }
            doc.GraphicsRedraw2();
        }

        private void RemoveInsertedRibs(ModelDoc2 doc, List<Component2> added)
        {
            ActivateAssembly(doc);
            var assembly = (AssemblyDoc)doc;
            var paths = new HashSet<string>(added.Select(component => component.GetPathName()),
                StringComparer.OrdinalIgnoreCase);
            doc.ClearSelection2(true);
            try
            {
                foreach (var component in added)
                    Require(component.Select4(true, null, false), "Không chọn được thanh vừa chèn để hoàn tác.");
                Require(((SelectionMgr)doc.SelectionManager).GetSelectedObjectCount2(-1) == added.Count,
                    "Lựa chọn hoàn tác không khớp số thanh vừa chèn.");
                Require(assembly.DeleteSelections((int)swAssemblyDeleteOptions_e.swDelete_SelectedComponents),
                    "SolidWorks không gỡ được các thanh vừa chèn.");
                Require(!Items(assembly.GetComponents(true)).OfType<Component2>()
                    .Any(component => paths.Contains(component.GetPathName())),
                    "Assembly vẫn còn thanh Kadai chưa gỡ.");
                doc.EditRebuild3();
                doc.GraphicsRedraw2();
            }
            finally { doc.ClearSelection2(true); }
        }

        private void SaveAssembly(ModelDoc2 doc, string path, int componentCount, List<string> bom)
        {
            ActivateAssembly(doc);
            var assembly = (AssemblyDoc)doc;
            doc.EditRebuild3(); doc.ShowNamedView2("*Isometric", 7); doc.ViewZoomtofit2();
            Require(Items(assembly.GetComponents(false)).Length == componentCount, "Unexpected Assembly component count.");
            Require(doc.Extension.NeedsRebuild2 == 0, "Assembly requires a rebuild.");
            VerifyRibInterference(assembly);
            int saveError = 0, saveWarning = 0;
            Require(doc.Extension.SaveAs(path, 0, 1, null, ref saveError, ref saveWarning) && saveError == 0 && saveWarning == 0,
                "Assembly save failed: " + saveError + "/" + saveWarning);
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(path), "BOM.csv"), bom);
        }

        private static void VerifyRibInterference(AssemblyDoc assembly)
        {
            var interference = assembly.InterferenceDetectionManager;
            Require(interference != null, "Cannot check native interference.");
            try {
                interference.TreatCoincidenceAsInterference = false;
                interference.IncludeMultibodyPartInterferences = false;
                var collisions = interference.GetInterferences();
                Require(collisions == null || (collisions is Array && ((Array)collisions).Length == 0),
                    "Các thanh Kadai vừa chèn bị giao thể tích.");
            } finally { interference.Done(); }
        }

        private void CloseAssembly(ModelDoc2 doc)
        {
            string savedPath = doc.GetPathName();
            app.CloseDoc(string.IsNullOrEmpty(savedPath) ? doc.GetTitle() : savedPath);
        }
        internal ModelDoc2 CreateFlatDrawing(ModelDoc2 part, string path, bool prototype = true, Action<string> markStep = null)
        {
            return CreateFlatDrawing(part.GetPathName(), path, prototype, markStep);
        }

        private ModelDoc2 CreateFlatDrawing(string partPath, string path, bool prototype, Action<string> markStep,
            ModelDoc2 part = null, int uraNormal = 0, Action<ModelDoc2, View> dimensionView = null,
            KadaiProfile3D rib = null, List<KadaiJointCut> cuts = null, Func<ModelDoc2, View, SketchSegment, View> createSection = null)
        {
            Require(!File.Exists(path), "Refusing to overwrite Drawing.");
            string template = drawingTemplate ?? app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing);
            Require(File.Exists(template), "Missing Drawing template: " + template);
            markStep?.Invoke("Mở template Drawing");
            var drawing = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
            Require(drawing != null, "Drawing creation failed.");
            try {
            drawing.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear, (int)swLengthUnit_e.swMM);
            var drawingDoc = (DrawingDoc)drawing;
            var templateSlot = uraNormal != 0 ? TakeTemplateFlatSlot(drawing, drawingDoc) : null;
            markStep?.Invoke("Tạo hình chiếu Flat Pattern");
            var center = templateSlot?.Position;
            var view = drawingDoc.CreateFlatPatternViewFromModelView3(partPath, "", center?[0] ?? .15, center?[1] ?? .15, 0, false, false);
            Require(view != null, "Flat drawing view failed.");
            if (uraNormal != 0)
            {
                markStep?.Invoke("Gán vật liệu và tô mặt ウラ trong cấu hình 展開");
                PrepareFlatConfiguration(part, view.ReferencedConfiguration, uraNormal, rib.ThicknessMeters);
                int activationError = 0;
                app.ActivateDoc3(drawing.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationError);
                markStep?.Invoke("Định hướng mặt 表");
                if (UraFacesViewer(view, uraNormal)) view.FlipView = !view.FlipView;
                drawing.EditRebuild3();
                Require(view.IsFlatPatternView() && !UraFacesViewer(view, uraNormal), "View 展開 chưa nhìn mặt 表.");
                if (templateSlot == null) SetJapaneseViewName(drawingDoc, view);
                else
                {
                    Require(view.SetName2(templateSlot.Name), "Không đặt được tên view số 13 theo template.");
                    view.UseSheetScale = 0;
                    view.ScaleDecimal = templateSlot.Scale;
                    ((Sheet)drawingDoc.GetCurrentSheet()).CustomPropertyView = view.GetName2();
                    drawing.EditRebuild3();
                }
            }
            drawing.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplaySketches, true);
            OrientFlatView(drawing, view);
            if (drawingTemplate != null) FitFlatViewToTemplate(drawing, view, markStep, center);
            else
            {
            view.UseSheetScale = 0; view.ScaleDecimal = 1;
            drawing.EditRebuild3();
            var outline = (double[])view.GetOutline();
            double width = outline[2] - outline[0], height = outline[3] - outline[1];
            var sheet = (Sheet)((DrawingDoc)drawing).GetCurrentSheet();
            Require(sheet.SetSize((int)swDwgPaperSizes_e.swDwgPapersUserDefined, width + .1, height + .1), "Cannot size drawing sheet at 1:1.");
            drawing.EditRebuild3(); outline = (double[])view.GetOutline();
            view.PositionLocked = false;
            var position = (double[])view.Position;
            position[0] += .05 - outline[0]; position[1] += .05 - outline[1]; view.Position = position;
            drawing.EditRebuild3();
            outline = (double[])view.GetOutline();
            // GetOutline includes a zoom-dependent display border. Keep 20 mm
            // minimum physical sheet margin rather than comparing border equality.
            Require(outline[0] >= .02 && outline[1] >= .02 && outline[2] <= width + .08 && outline[3] <= height + .08
                && Math.Abs(view.ScaleDecimal - 1) < 1e-9,
                "Flat view falls outside the drawing sheet: " + string.Join(",", outline) + " expected width/height=" + width + "/" + height);
            var note = drawing.InsertNote(prototype ? "KADAI PROTOTYPE - NOT FOR MANUFACTURE. Flat view 1:1, mm."
                : "KADAI - Flat view 1:1, mm.") as Note;
            if (note != null) ((Annotation)note.GetAnnotation()).SetPosition2(.05, .02, 0);
            }
            if (uraNormal != 0)
            {
                markStep?.Invoke("Hiện Bounding Box và chạy DIM Kegaki");
                drawing.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplaySketches, true);
                string viewName = view.GetName2();
                Require(dimensionView != null, "Chưa kết nối lệnh DIM Kegaki.");
                dimensionView(drawing, view);
                view = Items(((DrawingDoc)drawing).GetViews()).SelectMany(Items).OfType<View>()
                    .Single(candidate => candidate.GetName2() == viewName);
                var boundingBox = view.GetSMBoundaryBoxDisplayData2() as DisplayData;
                Require(boundingBox != null && boundingBox.GetLineCount() >= 4, "Bounding Box của view 展開 chưa hiện.");
                VerifyFlatDimensions(view, boundingBox);
                AddOmoteMark(drawing, view);
                AddFlatCutDimensions(drawing, part, view, rib, cuts);
            }
            if (uraNormal != 0 && rib.FootWidth > 0)
            {
                markStep?.Invoke("Tạo mặt cắt chữ L và định hướng 表");
                AddFoldedSection(drawing, part, view, rib, cuts, uraNormal, createSection);
            }
            ShadeFlatView(drawing, view);
            markStep?.Invoke("Lưu Drawing");
            drawing.ClearSelection2(true); drawing.ViewZoomtofit2();
            int error = 0, warning = 0;
            Require(drawing.Extension.SaveAs(path, 0, 1, null, ref error, ref warning) && error == 0 && warning == 0,
                "Drawing save failed: " + error + "/" + warning);
            return drawing;
            } catch {
                string savedPath = drawing.GetPathName();
                app.CloseDoc(string.IsNullOrEmpty(savedPath) ? drawing.GetTitle() : savedPath);
                throw;
            }
        }

        private static void ShadeFlatView(ModelDoc2 drawing, View view)
        {
            drawing.ClearSelection2(true);
            Require(drawing.Extension.SelectByID2(view.GetName2(), "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0),
                "Không chọn được hình trải để bật màu.");
            ((DrawingDoc)drawing).ViewDisplayShaded();
            Require(view.SetDisplayMode4(false, (int)swDisplayMode_e.swSHADED, false, true, view.GetCThreadQuality()),
                "Không bật được màu Part trên hình trải.");
            view.UpdateViewDisplayGeometry();
            drawing.ClearSelection2(true);
            drawing.EditRebuild3();
            Require(view.GetDisplayMode2() == (int)swDisplayMode_e.swSHADED && view.GetDisplayEdgesInShadedMode(),
                "Hình trải chưa lưu chế độ màu có hiện cạnh.");
        }

        private static void OrientFlatView(ModelDoc2 drawing, View view)
        {
            var data = view.GetSMBoundaryBoxDisplayData2() as DisplayData;
            double angle;
            if (data != null && data.GetLineCount() >= 4)
            {
                var longest = Enumerable.Range(0, data.GetLineCount())
                    .Select(i => (double[])data.GetLineAtIndex2(i))
                    .Select(line => (X: line[7] - line[4], Y: line[8] - line[5]))
                    .OrderByDescending(line => line.X * line.X + line.Y * line.Y).First();
                angle = Math.Atan2(longest.Y, longest.X);
            }
            else
            {
                var outline = (double[])view.GetOutline();
                angle = outline[3] - outline[1] > outline[2] - outline[0] ? Math.PI / 2 : 0;
            }
            if (Math.Abs(angle) <= 1e-7) return;
            view.PositionLocked = false;
            view.Angle -= XoayDrawingView.NormalizeAngleToNearestHorizontal(angle);
            drawing.EditRebuild3();
        }

        private static void VerifyFlatDimensions(View view, DisplayData boundingBox)
        {
            var endpoints = Enumerable.Range(0, boundingBox.GetLineCount())
                .Select(i => (double[])boundingBox.GetLineAtIndex2(i))
                .SelectMany(line => new[] { (X: line[4], Y: line[5]), (X: line[7], Y: line[8]) }).ToArray();
            const double tolerance = .00005;
            double width = (endpoints.Max(point => point.X) - endpoints.Min(point => point.X)) / view.ScaleDecimal;
            double height = (endpoints.Max(point => point.Y) - endpoints.Min(point => point.Y)) / view.ScaleDecimal;
            var sizes = new List<double>();
            for (var display = view.GetFirstDisplayDimension5(); display != null; display = display.GetNext5())
                sizes.Add(display.GetDimension2(0).SystemValue);
            Require(sizes.Where((size, index) => Math.Abs(size - width) <= tolerance && sizes.Where((value, other) => other != index)
                .Any(value => Math.Abs(value - height) <= tolerance)).Any(),
                $"DIM Kegaki chưa tạo đủ W/L theo Bounding Box ({width * 1000:0.###} × {height * 1000:0.###} mm; đọc được " +
                string.Join(", ", sizes.Select(value => (value * 1000).ToString("0.###"))) + " mm).");
        }

        private void AddFlatCutDimensions(ModelDoc2 drawing, ModelDoc2 part, View view,
            KadaiProfile3D rib, List<KadaiJointCut> cuts)
        {
            var notchFeature = ((PartDoc)part).FeatureByName("Kadai_PanelVSketch_" + rib.RibId) as Feature;
            var notchSketch = notchFeature?.GetSpecificFeature2() as Sketch;
            var notches = notchSketch == null ? Array.Empty<SketchLine>() :
                Items(notchSketch.GetSketchSegments()).OfType<SketchLine>().ToArray();
            if (cuts.Count == 0 && notches.Length == 0) return;

            Require(((DrawingDoc)drawing).ActivateView(view.GetName2()), "Không kích hoạt được view để ghi kích thước rãnh.");
            var math = (MathUtility)app.GetMathUtility();
            var transform = view.ModelToViewTransform;
            var data = ((SelectionMgr)drawing.SelectionManager).CreateSelectData();
            data.View = view;
            double[] ToView(double[] p) =>
                (double[])((MathPoint)((MathPoint)math.CreatePoint(p)).MultiplyTransform(transform)).ArrayData;
            var vertices = Items(view.GetPolylines7(1, out _)).OfType<Edge>()
                .SelectMany(edge => new[] { edge.GetStartVertex() as Vertex, edge.GetEndVertex() as Vertex })
                .Where(vertex => vertex != null)
                .Select(vertex => (Entity: (Entity)vertex, Point: (double[])vertex.GetPoint())).ToArray();
            const double tolerance = .0001;
            const double space = .007;
            var bounds = (double[])view.GetOutline();
            int preference = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
            bool restore = app.GetUserPreferenceToggle(preference);
            try
            {
                app.SetUserPreferenceToggle(preference, false);
                void Dimension((Entity Entity, double[] Point) first, (Entity Entity, double[] Point) second,
                    bool width)
                {
                    if (first.Entity == null || second.Entity == null) return;
                    var a = ToView(first.Point);
                    var b = ToView(second.Point);
                    double x = (a[0] + b[0]) / 2, y = (a[1] + b[1]) / 2;
                    bool horizontal = Math.Abs(a[0] - b[0]) >= Math.Abs(a[1] - b[1]);
                    drawing.ClearSelection2(true);
                    Require(first.Entity.Select4(false, data) && second.Entity.Select4(true, data),
                        "Không chọn được hai đỉnh của rãnh trên hình trải.");
                    var dimension = horizontal
                        ? drawing.AddHorizontalDimension2(x, width ? (y < (bounds[1] + bounds[3]) / 2 ? bounds[1] - space : bounds[3] + space)
                            : y + space, 0) as DisplayDimension
                        : drawing.AddVerticalDimension2(width ? (x < (bounds[0] + bounds[2]) / 2 ? bounds[0] - space : bounds[2] + space)
                            : x + space, y, 0) as DisplayDimension;
                    Require(dimension != null, "Không ghi được kích thước rãnh trên hình trải.");
                }

                (Entity Entity, double[] Point) Find(double x, double y) => vertices
                    .Where(v => Math.Abs(v.Point[0] - x) < tolerance && Math.Abs(v.Point[1] - y) < tolerance)
                    .OrderBy(v => Math.Abs(v.Point[0] - x) + Math.Abs(v.Point[1] - y)).FirstOrDefault();
                foreach (var slot in cuts)
                {
                    bool opensAtBottom = slot.Bottom < 0;
                    double y = opensAtBottom ? slot.Top : slot.Bottom;
                    var left = Find(slot.Left, y);
                    var right = Find(slot.Right, y);
                    Dimension(left, right, true);
                    var lip = vertices.Where(v => Math.Abs(v.Point[0] - slot.Right) < tolerance &&
                        (opensAtBottom ? v.Point[1] < y - tolerance : v.Point[1] > y + tolerance))
                        .OrderBy(v => Math.Abs(v.Point[1] - y)).FirstOrDefault();
                    Dimension(right, lip, false);
                }
                foreach (var line in notches)
                {
                    var a = Start(line);
                    var b = End(line);
                    bool horizontal = Math.Abs(a.Y - b.Y) < tolerance;
                    bool vertical = Math.Abs(a.X - b.X) < tolerance;
                    if (horizontal || vertical)
                        Dimension(Find(a.X, a.Y), Find(b.X, b.Y), horizontal);
                }
            }
            finally
            {
                drawing.ClearSelection2(true);
                app.SetUserPreferenceToggle(preference, restore);
            }
        }

        private sealed class TemplateFlatSlot
        {
            internal string Name;
            internal double[] Position;
            internal double Scale;
        }

        private static IEnumerable<View> ActiveModelViews(DrawingDoc drawing)
        {
            var sheetView = drawing.GetFirstView() as View;
            for (var view = sheetView?.GetNextView() as View; view != null; view = view.GetNextView() as View)
                yield return view;
        }

        private static TemplateFlatSlot TakeTemplateFlatSlot(ModelDoc2 doc, DrawingDoc drawing)
        {
            var views = ActiveModelViews(drawing).ToArray();
            var view13 = views.FirstOrDefault(view => IsEmptyTemplateView(view, "13"));
            if (view13 == null) return null;
            var view12 = views.FirstOrDefault(view => IsEmptyTemplateView(view, "12"));
            var slot = new TemplateFlatSlot
            {
                Name = view13.GetName2(), Position = (double[])view13.Position, Scale = view13.ScaleDecimal
            };
            var names = new[] { view12?.GetName2(), slot.Name }.Where(name => name != null).ToArray();
            foreach (var view in views)
            {
                if (names.Contains(view.GetName2())) continue;
                var parent = view.GetBaseView() as View;
                Require(parent == null || !names.Contains(parent.GetName2()),
                    "View mẫu 12 hoặc 13 đang có một hình chiếu phụ thuộc.");
            }

            // Filling template view 13 only creates an isometric view, even with the flat configuration.
            // Reuse its slot and name with a native Flat Pattern view so the drawing has a real boundary box.
            doc.ClearSelection2(true);
            foreach (string name in names)
                Require(doc.Extension.SelectByID2(name, "DRAWINGVIEW", 0, 0, 0, true, 0, null, 0),
                    "Không chọn được view mẫu " + name + ".");
            Require(doc.Extension.DeleteSelection2(0), "Không thay được view mẫu 12/13.");
            doc.ClearSelection2(true);
            Require(!ActiveModelViews(drawing).Any(view => names.Contains(view.GetName2())),
                "View mẫu 12/13 vẫn còn trên Drawing.");
            return slot;
        }

        private static bool IsEmptyTemplateView(View view, string number)
        {
            string name = view.GetName2().Normalize(NormalizationForm.FormKC).Replace(" ", "").Replace("-", "");
            return (name == "図面ビュー" + number || string.Equals(name, "DrawingView" + number, StringComparison.OrdinalIgnoreCase))
                && string.IsNullOrEmpty(view.GetReferencedModelName());
        }

        private void PrepareFlatConfiguration(ModelDoc2 part, string flatConfiguration, int uraNormal, double thickness)
        {
            var partDoc = (PartDoc)part;
            string folded = part.ConfigurationManager.ActiveConfiguration.Name;
            part.Extension.CustomPropertyManager[""].Get6("Kadai_Quantity", false,
                out string quantity, out _, out _, out _);
            Require(!string.IsNullOrEmpty(flatConfiguration) && folded != flatConfiguration,
                "Drawing không tham chiếu cấu hình Flat Pattern riêng.");
            Require(part.ShowConfiguration2(flatConfiguration), "Không mở được cấu hình Flat Pattern của Part.");
            try
            {
                var configuration = part.ConfigurationManager.ActiveConfiguration;
                Require(configuration.Name == flatConfiguration && configuration.IsDerived(),
                    "View 展開 cần tham chiếu cấu hình phái sinh của Part.");
                var flat = FindFlatPattern(part);
                int thisConfiguration = (int)swInConfigurationOpts_e.swThisConfiguration;
                if (IsFlatSuppressed(flat, thisConfiguration))
                    Require(flat.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature, thisConfiguration, null),
                        "Không bật được feature Flat Pattern trong cấu hình 展開.");
                part.EditRebuild3();
                Require(!IsFlatSuppressed(flat, thisConfiguration) && flat.GetErrorCode2(out bool featureWarning) == 0 && !featureWarning,
                    "Cấu hình 展開 vẫn chưa mở phẳng được tấm.");
                // SolidWorks may copy the material override from the Part template into the flat configuration.
                if (materialDatabasePath != null)
                    partDoc.SetMaterialPropertyName2(flatConfiguration, materialDatabasePath, materialName);
                if (!string.IsNullOrWhiteSpace(quantity))
                    part.Extension.CustomPropertyManager[flatConfiguration].Add3("数量", 30, quantity, 2);
                VerifyMaterial(partDoc, flatConfiguration);
                VerifySheetMetalSettings(part, thickness);
                PaintUra(part, uraNormal);
            }
            finally { Require(part.ShowConfiguration2(folded), "Không khôi phục được cấu hình ban đầu của Part."); }
            // Creating or rebuilding the derived configuration can replace the folded face.
            PaintUra(part, uraNormal);
            VerifyMaterial(partDoc, folded);
            VerifyMaterial(partDoc, flatConfiguration);
            int error = 0, warning = 0;
            Require(part.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref error, ref warning) && error == 0,
                "Không lưu được vật liệu và màu mặt của Part: " + error + "/" + warning);
        }

        private void AddFoldedSection(ModelDoc2 drawing, ModelDoc2 part, View flatView,
            KadaiProfile3D rib, List<KadaiJointCut> cuts, int uraNormal, Func<ModelDoc2, View, SketchSegment, View> createSection)
        {
            Require(createSection != null, "Chưa kết nối lệnh Section cho thanh chữ L.");
            var drawingDoc = (DrawingDoc)drawing;
            string foldedConfiguration = part.ConfigurationManager.ActiveConfiguration.Name;
            var body = Items(((PartDoc)part).GetBodies2(0, false)).OfType<Body2>().Single();
            var partBox = (double[])body.GetBodyBox();
            var flatBounds = (double[])flatView.GetOutline();
            double sheetWidth = 0, sheetHeight = 0;
            ((Sheet)drawingDoc.GetCurrentSheet()).GetSize(ref sheetWidth, ref sheetHeight);

            // Keep the folded source and its cutting line clear of the flat-view dimensions and title block.
            const double bottom = .045, top = .030, clearance = .026;
            double below = flatBounds[1] - clearance - bottom;
            double above = sheetHeight - top - flatBounds[3] - clearance;
            double bandHeight = Math.Max(below, above);
            Require(bandHeight > .018, "Template không đủ chỗ cho hình chiếu gập và Section.");
            double y = below >= above ? bottom + bandHeight / 2 : sheetHeight - top - bandHeight / 2;
            var folded = CreateFoldedOmoteView(drawing, part, foldedConfiguration, uraNormal, sheetWidth * .58, y);
            folded.UseSheetScale = 0;
            folded.ScaleDecimal = Math.Min(flatView.ScaleDecimal, Math.Min(
                sheetWidth * .50 / (partBox[3] - partBox[0]), (bandHeight - .012) / (partBox[4] - partBox[1])));
            drawing.EditRebuild3();
            Require(folded.ReferencedConfiguration == foldedConfiguration && !folded.IsFlatPatternView() &&
                !UraFacesViewer(folded, uraNormal), "Hình chiếu gập chưa nhìn đúng mặt 表.");

            // Cross a continuous portion of the flange, between the slots and clear of the locating hole.
            var blocked = cuts.Select(cut => (Left: Math.Min(cut.Left, cut.FootReliefLeft),
                Right: Math.Max(cut.Right, cut.FootReliefRight))).ToList();
            if (rib.OrientationHole != null)
            {
                var hole = rib.OrientationHole;
                blocked.Add((hole.X - hole.Diameter / 2, hole.X + hole.Diameter / 2));
            }
            blocked.Add((partBox[3], partBox[3]));
            double start = partBox[0], length = 0, station = 0;
            foreach (var interval in blocked.OrderBy(interval => interval.Left))
            {
                if (interval.Left - start > length)
                {
                    length = interval.Left - start;
                    station = start + length / 2;
                }
                start = Math.Max(start, interval.Right);
            }
            Require(length > rib.ThicknessMeters * 2, "Không tìm được vị trí cắt qua cánh L.");
            var math = (MathUtility)app.GetMathUtility();
            var modelToView = folded.ModelToViewTransform;
            drawing.ClearSelection2(true);
            Require(drawingDoc.ActivateView(folded.GetName2()), "Không kích hoạt được hình chiếu gập để vẽ đường cắt.");
            var sheetToSketch = (folded.GetSketch() as Sketch)?.ModelToSketchTransform;
            Require(sheetToSketch != null, "Không đọc được hệ tọa độ sketch của hình chiếu gập.");
            double[] Project(double elevation)
            {
                var model = (MathPoint)math.CreatePoint(new[] { station, elevation, 0d });
                var sheetPoint = (MathPoint)model.MultiplyTransform(modelToView);
                return (double[])((MathPoint)sheetPoint.MultiplyTransform(sheetToSketch)).ArrayData;
            }
            var lower = Project(partBox[1] - .004 / folded.ScaleDecimal);
            var upper = Project(partBox[4] + .004 / folded.ScaleDecimal);
            var sketch = drawing.SketchManager;
            var previous = sketch.AddToDB;
            SketchSegment line;
            try
            {
                sketch.AddToDB = true;
                line = sketch.CreateLine(upper[0], upper[1], 0, lower[0], lower[1], 0);
            }
            finally { sketch.AddToDB = previous; }
            Require(line != null, "Không vẽ được đường Section cho cánh L.");
            var section = createSection(drawing, folded, line);
            Require(section?.GetSection() is DrSection, "Không tạo được mặt cắt Section cho cánh L.");
        }

        private View CreateFoldedOmoteView(ModelDoc2 drawing, ModelDoc2 part, string foldedConfiguration,
            int uraNormal, double x, double y)
        {
            var drawingDoc = (DrawingDoc)drawing;
            foreach (string modelView in Items(part.GetModelViewNames()).OfType<string>()
                .Where(name => name.StartsWith("*", StringComparison.Ordinal)))
            {
                drawing.ClearSelection2(true);
                drawingDoc.ActivateView("");
                var candidate = drawingDoc.CreateDrawViewFromModelView3(part.GetPathName(), modelView, x, y, 0);
                if (candidate == null) continue;
                candidate.ReferencedConfiguration = foldedConfiguration;
                drawing.EditRebuild3();
                var direction = UraNormalInView(candidate, uraNormal);
                if (direction != null && direction[2] < -1e-9 &&
                    Math.Abs(direction[0]) + Math.Abs(direction[1]) < -direction[2] * .001)
                    return candidate;
                Require(drawing.Extension.SelectByID2(candidate.GetName2(), "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0) &&
                    drawing.Extension.DeleteSelection2(0), "Không xóa được hình chiếu thử của Kadai.");
            }
            throw new InvalidOperationException("Không tìm được hình chiếu gập nhìn vuông góc mặt 表.");
        }

        private static bool IsFlatSuppressed(Feature flat, int option)
        {
            var states = flat.IsSuppressed2(option, null) as Array;
            Require(states != null && states.Length == 1, "Không đọc được trạng thái Flat Pattern.");
            return Convert.ToBoolean(states.GetValue(states.GetLowerBound(0)));
        }

        private bool UraFacesViewer(View view, int uraNormal)
        {
            var direction = UraNormalInView(view, uraNormal);
            Require(direction != null && Math.Abs(direction[2]) > 1e-9 &&
                Math.Abs(direction[0]) + Math.Abs(direction[1]) < Math.Abs(direction[2]) * .001,
                "Không đọc được hướng mặt tấm của view 展開.");
            return direction[2] > 0;
        }

        private double[] UraNormalInView(View view, int uraNormal)
        {
            var normal = ((MathUtility)app.GetMathUtility()).CreateVector(new[] { 0d, 0, (double)uraNormal }) as MathVector;
            return (normal?.MultiplyTransform(view.ModelToViewTransform) as MathVector)?.ArrayData as double[];
        }

        private static void SetJapaneseViewName(DrawingDoc drawing, View view)
        {
            const string prefix = "図面ビュー";
            if (view.GetName2().StartsWith(prefix, StringComparison.Ordinal)) return;
            var usedNames = new HashSet<string>(Items(drawing.GetViews()).SelectMany(Items).OfType<View>()
                .Select(candidate => candidate.GetName2()), StringComparer.OrdinalIgnoreCase);
            int number = 1;
            while (usedNames.Contains(prefix + number)) number++;
            Require(view.SetName2(prefix + number), "Không đặt được tên 図面ビュー cho hình chiếu.");
        }

        private void AddOmoteMark(ModelDoc2 drawing, View view)
        {
            drawing.ClearSelection2(true);
            var bounds = (double[])view.GetOutline();
            double x = (bounds[0] + bounds[2]) / 2, y = bounds[3] + .005;
            var sketch = drawing.SketchManager;
            var blocks = Items(sketch.GetSketchBlockDefinitions()).OfType<SketchBlockDefinition>().ToArray();
            var omoteBlocks = blocks.Where(block => IsSideBlock(block, false)).ToArray();
            var uraBlocks = blocks.Where(block => IsSideBlock(block, true));
            foreach (var instance in uraBlocks.SelectMany(block => Items(block.GetInstances())).OfType<SketchBlockInstance>().ToArray())
            {
                Require(instance.Select(false, null) && drawing.Extension.DeleteSelection2(0),
                    "Không xóa được ký hiệu ウラ có sẵn trong Drawing.");
                drawing.ClearSelection2(true);
            }

            var annotations = Items(((DrawingDoc)drawing).GetViews()).SelectMany(Items).OfType<View>()
                .SelectMany(candidate => Items(candidate.GetNotes())).OfType<Note>().ToArray();
            var existingNote = annotations.FirstOrDefault(note => IsSideLabel(note.GetText(), false));
            foreach (var ura in annotations.Where(note => IsSideLabel(note.GetText(), true)))
            {
                var annotation = ura.GetAnnotation() as Annotation;
                Require(annotation != null && annotation.Select3(false, null) && drawing.Extension.DeleteSelection2(0),
                    "Không xóa được ghi chú ký hiệu ウラ trong Drawing.");
                drawing.ClearSelection2(true);
            }

            var omoteBlock = omoteBlocks.SelectMany(block => Items(block.GetInstances())).OfType<SketchBlockInstance>().FirstOrDefault();
            var point = ((MathUtility)app.GetMathUtility()).CreatePoint(new[] { x, y, 0d }) as MathPoint;
            if (omoteBlock != null)
            {
                omoteBlock.InstancePosition = point;
                return;
            }
            if (omoteBlocks.Length != 0)
            {
                Require(sketch.InsertSketchBlockInstance(omoteBlocks[0], point, 1, 0) != null,
                    "Không đặt được block 表 từ template.");
                return;
            }

            if (existingNote != null)
            {
                var annotation = existingNote.GetAnnotation() as Annotation;
                Require(annotation != null && annotation.SetPosition2(x, y, 0), "Không đặt được ký hiệu 表 của template.");
                return;
            }
            var fallbackNote = drawing.InsertNote("表") as Note;
            Require(fallbackNote != null && fallbackNote.SetBalloon((int)swBalloonStyle_e.swBS_Circular, (int)swBalloonFit_e.swBF_Tightest),
                "Không tạo được ký hiệu mặt 表.");
            var newAnnotation = fallbackNote.GetAnnotation() as Annotation;
            Require(newAnnotation != null && newAnnotation.SetPosition2(x, y, 0),
                "Không đặt được ký hiệu mặt 表 trên bản vẽ.");
        }

        private static bool IsSideBlock(SketchBlockDefinition block, bool ura)
        {
            var notes = Items(block.GetNotes()).OfType<Note>().ToArray();
            return notes.Length == 1 && IsSideLabel(notes[0].GetText(), ura);
        }

        private static bool IsSideLabel(string text, bool ura)
        {
            string value = (text ?? "").Normalize(NormalizationForm.FormKC).Trim();
            return ura ? value == "ウラ" || value == "裏" : value == "表" || value == "オモテ";
        }

        private static void FitFlatViewToTemplate(ModelDoc2 drawing, View view, Action<string> markStep, double[] center)
        {
            markStep?.Invoke("Đo khổ giấy và hình chiếu");
            var sheet = (Sheet)((DrawingDoc)drawing).GetCurrentSheet();
            double width = 0, height = 0;
            sheet.GetSize(ref width, ref height);
            Require(width > 0 && height > 0, "Khổ giấy của template bản vẽ không hợp lệ.");

            markStep?.Invoke("Fix tỉ lệ hình trải");
            Require(ChinhTiLeDrawingView.FitViewScaleByAspectRule(drawing, view, width, height),
                "Không tính được tỉ lệ hình trải phẳng.");
            var bounds = (double[])view.GetOutline();
            double viewWidth = bounds[2] - bounds[0], viewHeight = bounds[3] - bounds[1];
            Require(viewWidth > 0 && viewHeight > 0, "Không đo được hình trải phẳng.");
            markStep?.Invoke("Đặt vị trí hình chiếu trên giấy");
            view.PositionLocked = false;
            var position = (double[])view.Position;
            double halfWidth = (bounds[2] - bounds[0]) / 2, halfHeight = (bounds[3] - bounds[1]) / 2;
            double centerX = center == null ? width * .5 : Math.Max(.01 + halfWidth, Math.Min(center[0], width - .01 - halfWidth));
            double centerY = center == null ? height * .60 : Math.Max(.025 + halfHeight, Math.Min(center[1], height - .025 - halfHeight));
            position[0] += centerX - (bounds[0] + bounds[2]) / 2;
            position[1] += centerY - (bounds[1] + bounds[3]) / 2;
            view.Position = position;
            drawing.EditRebuild3();
            bounds = (double[])view.GetOutline();
            Require(bounds[0] >= 0 && bounds[1] >= 0 && bounds[2] <= width && bounds[3] <= height,
                "Hình trải phẳng vượt khổ giấy của template đã chọn.");
        }
    }
}
