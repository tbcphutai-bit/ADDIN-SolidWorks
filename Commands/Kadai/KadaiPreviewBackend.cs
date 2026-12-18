using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands.Kadai
{
    // Grid and guide sections in the layout frame, displayed in the active model.
    internal sealed partial class KadaiPreviewBackend : IKadaiCadBackend, IDisposable
    {
        internal sealed class SlottedLayout
        {
            public KadaiPlan Plan;
            public List<KadaiProfile3D> Profiles;
            public List<KadaiProfile3D> Blanks;
            public int JoinedCrossings;
            public Dictionary<string, List<KadaiJointCut>> Joints;
            internal KadaiTubeLayout Tubes;
        }

        private readonly ISldWorks app;
        private readonly int threadId = Thread.CurrentThread.ManagedThreadId;
        private const int HighlightColor = 0xFFB060;
        private readonly Dictionary<string, (Body2 Body, int Color, double[] Across)> visibleBodies =
            new Dictionary<string, (Body2 Body, int Color, double[] Across)>(StringComparer.Ordinal);
        private ModelDoc2 previewDocument;
        private object previewContext;
        private string highlightedRibId;
        private string isolatedRibId;
        private KadaiUraSide highlightedSide;
        private Body2 uraPreview;
        internal int VisibleBodyCount { get { return visibleBodies.Count; } }
        internal KadaiPreviewBackend(ISldWorks app) { this.app = app; }
        private void CheckThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != threadId)
                throw new InvalidOperationException("Kadai CAD calls must remain on their owning STA/UI thread.");
        }
        public KadaiPanelSource CaptureSource(ISldWorks a, ModelDoc2 d) => CaptureMarkedPanel(d, -1);

        internal KadaiPanelSource CaptureMarkedPanel(ModelDoc2 d, int mark)
        {
            CheckThread();
            var selection = d?.SelectionManager as SelectionMgr;
            int count = selection?.GetSelectedObjectCount2(mark) ?? 0;
            if (count < 1) throw new InvalidOperationException("Chọn mặt trong ô Mặt panel.");
            var faces = Enumerable.Range(1, count).Select(index => CaptureSelectedFace(d, "panel", index, mark)).ToArray();
            for (int i = 0; i < faces.Length; i++)
                for (int j = 0; j < i; j++)
                    if (faces[i].PersistentReferenceEncoded == faces[j].PersistentReferenceEncoded
                        && (ReferenceEquals(faces[i].PanelComponent, faces[j].PanelComponent)
                            || (faces[i].PanelComponent != null && faces[j].PanelComponent != null
                                && app.IsSame(faces[i].PanelComponent, faces[j].PanelComponent) == (int)swObjectEquality.swObjectSame)))
                        throw new InvalidOperationException("Các mặt panel đã chọn phải khác nhau.");
            faces[0].AdditionalFaces = faces.Skip(1).ToArray();
            return faces[0];
        }

        private KadaiPanelSource CaptureSelectedFace(ModelDoc2 d, string role, int index, int mark)
        {
            CheckThread();
            var assembly = d as AssemblyDoc;
            if (d == null || (assembly == null && d.GetType() != (int)swDocumentTypes_e.swDocPART))
                throw new InvalidOperationException("Mở Assembly chứa panel hoặc mở Part panel.");
            var sel = (SelectionMgr)d.SelectionManager;
            if (!(sel.GetSelectedObject6(index, mark) is Face2 face))
                throw new InvalidOperationException("Chọn đúng một mặt " + role + " trong vùng đồ họa.");
            ModelDoc2 part = d;
            Component2 component = null;
            double[] placement = null;
            if (assembly != null)
            {
                if (!IsAssemblyEditingRoot(assembly))
                    throw new InvalidOperationException("Thoát Edit Part/Edit Component rồi chọn lại mặt panel.");
                component = sel.GetSelectedObjectsComponent3(index, mark) as Component2;
                if (component == null || component.GetParent() != null)
                    throw new InvalidOperationException("Chọn mặt của Part ở cấp hiện hành. Nếu Part nằm trong cụm con, hãy mở cụm con.");
                part = component.GetModelDoc2() as ModelDoc2;
                if (part == null || part.GetType() != (int)swDocumentTypes_e.swDocPART
                    || part.ConfigurationManager.ActiveConfiguration.Name != component.ReferencedConfiguration)
                    throw new InvalidOperationException("Resolve component được chọn và kiểm tra configuration đang dùng trong Assembly.");
                face = part.Extension.GetCorrespondingEntity2(face) as Face2;
                if (face == null)
                    throw new InvalidOperationException("Mặt đã chọn không có mặt tương ứng trong Part.");
                placement = component.Transform2?.ArrayData as double[];
                if (placement == null || placement.Length != 16 || placement.Any(value => double.IsNaN(value) || double.IsInfinity(value))
                    || Math.Abs(placement[12] - 1) > 1e-9)
                    throw new InvalidOperationException("Không đọc được phép đặt component panel.");
            }
            byte[] id = part.Extension.GetPersistReference3(face) as byte[];
            if (id == null || id.Length == 0) throw new InvalidOperationException("Face không có persistent reference.");
            return new KadaiPanelSource { DocumentPath = d.GetPathName(),
                Configuration = d.ConfigurationManager.ActiveConfiguration.Name,
                DocumentTransient = d, SelectedFaceTransient = face, PanelPart = part,
                PanelConfiguration = part.ConfigurationManager.ActiveConfiguration.Name,
                PanelComponent = component, ComponentPlacement = placement,
                DocumentStamp = d.GetUpdateStamp(), PanelStamp = part.GetUpdateStamp(),
                PersistentReferenceEncoded = Convert.ToBase64String(id), FaceName = FaceDisplayName(part, face, component) };
        }

        internal KadaiBaseDatum CaptureBase(KadaiPanelSource panel) => CaptureMarkedBase(panel, -1);

        internal KadaiBaseDatum CaptureMarkedBase(KadaiPanelSource panel, int mark)
        {
            if (((SelectionMgr)panel.DocumentTransient.SelectionManager).GetSelectedObjectCount2(mark) != 1)
                throw new InvalidOperationException("Chọn một mặt phẳng trong ô Mặt đế.");
            var selected = CaptureSelectedFace(panel.DocumentTransient, "đế", 1, mark);
            var referenceFrame = panel.AdditionalFaces.Length == 0 ? panel : selected;
            var face = (Face2)selected.SelectedFaceTransient;
            var surface = face.GetSurface() as Surface;
            if (surface == null || !surface.IsPlane())
                throw new InvalidOperationException("Mặt đế phải là mặt phẳng. Chọn lại mặt tỳ của các thanh.");
            var plane = surface.PlaneParams as double[];
            if (plane == null || plane.Length != 6)
                throw new InvalidOperationException("Không đọc được mặt phẳng đế.");
            var normal = IntoPanelFrame(plane.Take(3).ToArray(), selected.ComponentPlacement, referenceFrame.ComponentPlacement, false);
            var point = IntoPanelFrame(plane.Skip(3).ToArray(), selected.ComponentPlacement, referenceFrame.ComponentPlacement, true);
            int axis = Enumerable.Range(0, 3).OrderByDescending(i => Math.Abs(normal[i])).First();
            if (Enumerable.Range(0, 3).Any(i => i != axis && Math.Abs(normal[i]) > 1e-6))
            {
                string next = panel.AdditionalFaces.Length == 0
                    ? "Nếu panel ghép hàn, chọn thêm mặt thứ hai trong ô Mặt panel."
                    : "Chọn mặt phẳng rộng của tấm đế, nơi gân tựa.";
                throw new InvalidOperationException($"Mặt đế bị nghiêng so với hệ trục bố trí ({panel.AdditionalFaces.Length + 1} mặt panel). {next}");
            }
            var panelBounds = panel.Faces.Select(faceSource => MeasureBounds(Resolve(faceSource), faceSource, referenceFrame)).ToArray();
            var bounds = Enumerable.Range(0, 6).Select(i => i < 3
                ? panelBounds.Min(box => box[i]) : panelBounds.Max(box => box[i])).ToArray();
            double planeCoordinate = point[axis];
            if (bounds[axis] < planeCoordinate - 1e-6 && bounds[axis + 3] > planeCoordinate + 1e-6)
                throw new InvalidOperationException("Mặt đã chọn cắt qua panel. Chọn mặt phẳng rộng của tấm đế, nơi gân tựa.");
            double mid = (bounds[axis] + bounds[axis + 3]) / 2;
            if (Math.Abs(mid - planeCoordinate) <= 1e-6)
                throw new InvalidOperationException("Mặt đế trùng mặt panel. Chọn mặt tỳ khác.");
            int sign = mid > planeCoordinate ? 1 : -1;
            string materialDatabase;
            string material = ((PartDoc)selected.PanelPart).GetMaterialPropertyName2(selected.PanelConfiguration, out materialDatabase);
            var baseBounds = MeasureBounds(face, selected, referenceFrame);
            panel.LayoutFrame = referenceFrame == panel ? null : referenceFrame;
            return new KadaiBaseDatum { Source = selected, HeightAxis = axis, HeightSign = sign,
                PlaneCoordinateMm = planeCoordinate * 1000,
                BoundsInPanelMeters = baseBounds,
                MinPanelHeightMm = sign * (bounds[sign > 0 ? axis : axis + 3] - planeCoordinate) * 1000,
                MaterialName = material, MaterialDatabase = materialDatabase };
        }

        internal string DescribeSelection(ModelDoc2 model, Face2 face)
        {
            var component = ((Entity)face).IGetComponent2();
            var part = component?.GetModelDoc2() as ModelDoc2 ?? model;
            if (component != null)
                face = part.Extension.GetCorrespondingEntity2(face) as Face2 ?? face;
            return FaceDisplayName(part, face, component);
        }

        private string FaceDisplayName(ModelDoc2 part, Face2 face, Component2 component)
        {
            string owner = component?.Name2 ?? part.GetTitle();
            string name = part.GetEntityName(face);
            if (string.IsNullOrWhiteSpace(name))
            {
                var body = face.GetBody() as Body2;
                var faces = body?.GetFaces() as object[] ?? Array.Empty<object>();
                int index = Array.FindIndex(faces, candidate =>
                    app.IsSame(candidate, face) == (int)swObjectEquality.swObjectSame);
                string number = index >= 0 ? (index + 1).ToString(CultureInfo.InvariantCulture) : "";
                string label = ("Mặt " + number).TrimEnd() + " @ " + owner;
                return body != null && !string.IsNullOrWhiteSpace(body.Name) ? label + " · " + body.Name : label;
            }
            return name + " @ " + owner;
        }

        internal Entity ResolveSelectionEntity(KadaiPanelSource source)
        {
            var face = Resolve(source);
            return (source.PanelComponent == null ? face : source.PanelComponent.GetCorrespondingEntity(face)) as Entity;
        }

        internal KadaiStationPoint CaptureStationPoint(KadaiPanelSource panel, int mark)
        {
            CheckThread();
            var document = panel.DocumentTransient;
            var manager = (SelectionMgr)document.SelectionManager;
            if (manager.GetSelectedObjectCount2(mark) != 1 ||
                !(manager.GetSelectedObject6(1, mark) is Entity entity))
                throw new InvalidOperationException("Chọn một đỉnh hoặc bấm một điểm trên mặt panel.");

            var component = manager.GetSelectedObjectsComponent3(1, mark) as Component2;
            var faces = panel.Faces.Where(face => ReferenceEquals(face.PanelComponent, component)
                || (face.PanelComponent != null && component != null &&
                    app.IsSame(face.PanelComponent, component) == (int)swObjectEquality.swObjectSame)).ToArray();
            if (faces.Length == 0)
                throw new InvalidOperationException("Điểm bố trí phải nằm trên các mặt panel đã chọn.");

            var owner = faces[0];
            var local = component == null ? (object)entity : owner.PanelPart.Extension.GetCorrespondingEntity2(entity);
            var referenceFaces = faces.Select(Resolve).ToArray();
            double[] point;
            if (local is Vertex vertex)
            {
                point = vertex.GetPoint() as double[];
                if (point == null || !IsPanelStationVertex(vertex, point, referenceFaces))
                    throw new InvalidOperationException("Chọn đỉnh trên mặt panel tham chiếu hoặc ở phía đối diện của cùng mép tấm.");
            }
            else if (local is Face2 selectedFace && referenceFaces.Any(face =>
                app.IsSame(face, selectedFace) == (int)swObjectEquality.swObjectSame))
            {
                var picked = manager.GetSelectionPoint2(1, mark) as double[];
                if (picked == null || picked.Length != 3)
                    throw new InvalidOperationException("Không đọc được điểm trên mặt panel. Bấm trực tiếp vào vùng đồ họa.");
                var localPick = IntoPanelFrame(picked, null, owner.ComponentPlacement, true);
                point = selectedFace.GetClosestPointOn(localPick[0], localPick[1], localPick[2]) as double[];
                if (point == null || PointDistanceSquared(point, localPick) > .001 * .001)
                    throw new InvalidOperationException("Không xác định được điểm trên mặt panel. Bấm lại hoặc chọn một đỉnh.");
            }
            else throw new InvalidOperationException("Chọn đỉnh hoặc điểm trực tiếp trên một mặt panel tham chiếu.");

            var reference = document.Extension.GetPersistReference3(entity) as byte[];
            if (reference == null || reference.Length == 0)
                throw new InvalidOperationException("Không lưu được tham chiếu của điểm bố trí.");
            return new KadaiStationPoint(IntoPanelFrame(point, owner.ComponentPlacement, null, true), reference);
        }

        private bool IsPanelStationVertex(Vertex vertex, double[] point, Face2[] referenceFaces)
        {
            bool BordersFace(Vertex end, Face2 face) =>
                (end.GetAdjacentFaces() as object[] ?? Array.Empty<object>()).OfType<Face2>()
                    .Any(adjacent => app.IsSame(face, adjacent) == (int)swObjectEquality.swObjectSame);

            if (referenceFaces.Any(face => BordersFace(vertex, face) || IsOnFace(face, point)))
                return true;

            // A visible corner on the far skin can have a different vertex ID than the contact face.
            // Require a real connecting edge along the surface normal before accepting that corner.
            const double projectionTolerance = .00001;
            var mates = (vertex.GetEdges() as object[] ?? Array.Empty<object>()).OfType<Edge>().Select(edge =>
            {
                var start = edge.GetStartVertex() as Vertex;
                return start != null && app.IsSame(vertex, start) == (int)swObjectEquality.swObjectSame
                    ? edge.GetEndVertex() as Vertex : start;
            }).Where(end => end != null).ToArray();
            foreach (var face in referenceFaces)
            {
                var surface = face.GetSurface() as Surface;
                var projected = surface?.GetClosestPointOn(point[0], point[1], point[2]) as double[];
                if (projected == null || projected.Length < 3) continue;
                foreach (var end in mates)
                    if (BordersFace(end, face) && end.GetPoint() is double[] edgeEnd &&
                        PointDistanceSquared(projected, edgeEnd) <= projectionTolerance * projectionTolerance)
                        return true;
            }
            return false;
        }

        internal KadaiGuidePath CaptureGuidePath(KadaiPanelSource panel, int mark)
        {
            CheckThread();
            if (!IsSourceCurrent(panel)) throw new InvalidOperationException("Panel đã thay đổi. Chọn lại mặt.");
            var selection = (SelectionMgr)panel.DocumentTransient.SelectionManager;
            int count = selection.GetSelectedObjectCount2(mark);
            if (count == 0) throw new InvalidOperationException("Chọn cạnh panel hoặc đường Sketch 3D theo thứ tự.");
            var guide = new KadaiGuidePath();
            for (int i = 1; i <= count; i++)
            {
                object item = selection.GetSelectedObject6(i, mark);
                var component = selection.GetSelectedObjectsComponent3(i, mark) as Component2;
                double[] pose = null;
                if (component != null && !component.IsRoot())
                {
                    var owner = panel.Faces.FirstOrDefault(f => f.PanelComponent != null &&
                        app.IsSame(f.PanelComponent, component) == (int)swObjectEquality.swObjectSame);
                    if (owner == null)
                        throw new InvalidOperationException("Chọn đường dẫn trên chi tiết panel đã chọn hoặc Sketch 3D của Assembly.");
                    pose = owner.ComponentPlacement;
                    if (item is Edge)
                        item = owner.PanelPart.Extension.GetCorrespondingEntity2(item);
                }
                if (item is Edge edge)
                {
                    var curve = edge.GetCurve() as Curve;
                    var range = edge.GetCurveParams3();
                    if (range == null) throw new InvalidOperationException("Không đọc được giới hạn cạnh dẫn.");
                    guide.Append(curve, range.UMinValue, range.UMaxValue, pose, panel.LayoutPlacement);
                }
                else if (item is SketchSegment segment && segment.GetSketch() is Sketch sketch && sketch.Is3D())
                {
                    var curve = segment.GetCurve() as Curve;
                    double length = segment.GetLength();
                    bool Matches(Curve c, out double min, out double max)
                    {
                        min = max = 0;
                        return c != null && c.GetEndParams(out min, out max, out _, out _) && max > min &&
                            Math.Abs(c.GetLength3(min, max) - length) <= Math.Max(1e-7, length * 1e-7);
                    }
                    // GetCurve can return the unbounded support line or the whole circle.
                    // Trim to the picked sketch endpoints and verify the retained interval.
                    if (!Matches(curve, out double start, out double finish))
                    {
                        SketchPoint a, b;
                        if (segment is SketchLine line)
                        {
                            a = (SketchPoint)line.GetStartPoint2();
                            b = (SketchPoint)line.GetEndPoint2();
                        }
                        else if (segment is SketchArc arc)
                        {
                            a = (SketchPoint)arc.GetStartPoint2();
                            b = (SketchPoint)arc.GetEndPoint2();
                        }
                        else throw new InvalidOperationException("Không xác định được giới hạn đoạn Sketch 3D.");
                        var trimmed = curve?.CreateTrimmedCurve2(a.X, a.Y, a.Z, b.X, b.Y, b.Z);
                        if (!Matches(trimmed, out start, out finish))
                            trimmed = curve?.CreateTrimmedCurve2(b.X, b.Y, b.Z, a.X, a.Y, a.Z);
                        if (!Matches(trimmed, out start, out finish))
                            throw new InvalidOperationException("Chiều dài đường dẫn khác với đoạn Sketch 3D đã chọn.");
                        curve = trimmed;
                    }
                    guide.Append(curve, start, finish, pose, panel.LayoutPlacement);
                }
                else throw new InvalidOperationException("Chọn cạnh panel hoặc đường trong Sketch 3D.");
            }
            return guide;
        }

        internal static (double First, double Last) ProjectPanelStations(KadaiPanelSource panel, KadaiBaseDatum datum,
            KadaiRibDirection direction, KadaiStationPoints points, double thicknessMm)
        {
            int axis = direction == KadaiRibDirection.Longitudinal ? UAxis(datum.HeightAxis) : VAxis(datum.HeightAxis);
            double Project(KadaiStationPoint point) =>
                IntoPanelFrame(point.DocumentPointMeters, null, panel.LayoutPlacement, true)[axis] * 1000;
            var first = Project(points.First);
            var last = Project(points.Last);
            var bounds = datum.BoundsInPanelMeters;
            double origin = bounds[axis] * 1000;
            KadaiPlanner.PointClearances((bounds[axis + 3] - bounds[axis]) * 1000, origin, first, last, thicknessMm);
            return (first, last);
        }

        internal static double[] IntoPanelFrame(double[] value, double[] from, double[] panel, bool point)
        {
            // SolidWorks stores three local basis vectors followed by translation.
            // Transform2 has unit scale, so the inverse rotation is the transpose.
            var assembly = from == null ? value : Enumerable.Range(0, 3).Select(i =>
                value[0] * from[i] + value[1] * from[3 + i] + value[2] * from[6 + i]
                + (point ? from[9 + i] : 0)).ToArray();
            if (panel == null) return assembly;
            return Enumerable.Range(0, 3).Select(i => Enumerable.Range(0, 3).Sum(j =>
                (assembly[j] - (point ? panel[9 + j] : 0)) * panel[3 * i + j])).ToArray();
        }

        private static bool IsAssemblyEditingRoot(AssemblyDoc assembly)
        {
            var editComponent = assembly.GetEditTargetComponent();
            return editComponent == null || editComponent.IsRoot();
        }

        internal bool IsSourceCurrent(KadaiPanelSource panel)
        {
            CheckThread();
            var active = app.ActiveDoc as ModelDoc2;
            if (panel == null || active == null || !SameDocument(panel.DocumentTransient, active)
                || active.ConfigurationManager.ActiveConfiguration.Name != panel.Configuration
                || active.GetUpdateStamp() != panel.DocumentStamp
                || panel.PanelPart.ConfigurationManager.ActiveConfiguration.Name != panel.PanelConfiguration
                || panel.PanelPart.GetUpdateStamp() != panel.PanelStamp
                || panel.AdditionalFaces.Any(face => !IsSourceCurrent(face))
                || (panel.LayoutFrame != null && !IsSourceCurrent(panel.LayoutFrame))) return false;
            var component = panel.PanelComponent;
            if (component == null) return true;
            if (!IsAssemblyEditingRoot((AssemblyDoc)active) || component.IsSuppressed()
                || component.ReferencedConfiguration != panel.PanelConfiguration) return false;
            var part = component.GetModelDoc2() as ModelDoc2;
            var placement = component.Transform2?.ArrayData as double[];
            return part != null && SameDocument(part, panel.PanelPart) && placement != null
                && placement.Length == panel.ComponentPlacement.Length
                && placement.Zip(panel.ComponentPlacement, (current, captured) => Math.Abs(current - captured))
                    .All(delta => delta <= 1e-9);
        }

        private Face2 Resolve(KadaiPanelSource panel)
        {
            if (!IsSourceCurrent(panel))
                throw new InvalidOperationException("Assembly, Part panel, configuration hoặc vị trí đã đổi; Capture lại mặt.");
            int error;
            var face = panel.PanelPart.Extension.GetObjectByPersistReference3(
                Convert.FromBase64String(panel.PersistentReferenceEncoded), out error) as Face2;
            if (face == null || error != 0) throw new InvalidOperationException("Panel reference mất; Capture lại mặt.");
            return face;
        }
        private bool SameDocument(ModelDoc2 a, ModelDoc2 b)
        {
            return app.IsSame(a, b) == (int)swObjectEquality.swObjectSame;
        }
        internal static int UAxis(int height) { return height == 0 ? 1 : 0; }
        internal static int VAxis(int height) { return height == 2 ? 1 : 2; }
        internal static double[] Unit(int axis) { var p = new double[3]; p[axis] = 1; return p; }
        internal double[] MeasureBounds(Face2 face)
        {
            return MeasureBounds(face, null, null);
        }

        private double[] MeasureBounds(Face2 face, KadaiPanelSource from, KadaiPanelSource to)
        {
            CheckThread();
            Body2 sheet = null;
            try {
                sheet = face.CreateSheetBody() as Body2;
                if (sheet == null) throw new InvalidOperationException("Không đo được biên face.");
                var bounds = new double[6];
                for (int axis = 0; axis < 3; axis++) foreach (int sign in new[] { -1, 1 }) {
                    var direction = Unit(axis); direction[axis] = sign;
                    direction = IntoPanelFrame(direction, to?.ComponentPlacement, from?.ComponentPlacement, false);
                    double x, y, z;
                    if (!sheet.GetExtremePoint(direction[0], direction[1], direction[2], out x, out y, out z))
                        throw new InvalidOperationException("Không đo được cực trị face.");
                    var point = IntoPanelFrame(new[] { x, y, z }, from?.ComponentPlacement, to?.ComponentPlacement, true);
                    bounds[axis + (sign > 0 ? 3 : 0)] = point[axis];
                }
                return bounds;
            } finally { ReleaseOwned(sheet); }
        }
        public List<KadaiProfile3D> CalculateProfiles(KadaiPlan plan, KadaiPanelSource panel)
        {
            return CalculateProfiles(plan, panel, null, 0);
        }

        private List<KadaiProfile3D> CalculateProfiles(KadaiPlan plan, KadaiPanelSource panel,
            KadaiBaseDatum datum, double straightHeightMm, int sectionIntervals = 64)
        {
            CheckThread();
            if (panel.AdditionalFaces.Length > 0 && datum == null)
                throw new InvalidOperationException("Chọn mặt đế để dựng gân từ nhiều mặt panel.");
            var modeler = (Modeler)app.GetModeler();
            double offset = plan.Settings.Tubes?.PanelOffset ?? 0;
            var filledSheets = new Dictionary<KadaiPanelSource, Body2>();
            try
            {
                CreateFilledPreviewSheets(panel, offset, filledSheets);
                return CalculateProfiles(plan, panel, datum, straightHeightMm, modeler, offset, sectionIntervals, filledSheets);
            }
            finally
            {
                foreach (var sheet in filledSheets.Values) ReleaseOwned(sheet);
            }
        }

        private List<KadaiProfile3D> CalculateProfiles(KadaiPlan plan, KadaiPanelSource panel, KadaiBaseDatum datum,
            double straightHeightMm, Modeler modeler, double sectionOffset, int sectionIntervals,
            Dictionary<KadaiPanelSource, Body2> filledSheets)
        {
            var baseFace = datum == null ? null : Resolve(datum.Source);
            var faces = panel.Faces.Select(source =>
            {
                var selected = Resolve(source);
                filledSheets.TryGetValue(source, out Body2 sheet);
                return (Source: source, Face: selected, Sheet: sheet, Bounds: MeasureBounds(selected, source, panel.LayoutFrame ?? panel));
            }).ToArray();
            var settings = plan.Settings;
            int h = settings.HeightAxis, sign = settings.HeightSign, u = UAxis(h), v = VAxis(h);
            var results = new List<KadaiProfile3D>();
            foreach (var rib in plan.LongRibs.Concat(plan.CrossRibs).Where(item => item.BraceOwner == null))
            {
                bool longitudinal = rib.Direction == KadaiRibDirection.Longitudinal;
                int along = longitudinal ? v : u, across = longitudinal ? u : v;
                double start = (longitudinal ? settings.OriginVmm : settings.OriginUmm) * .001;
                double span = (longitudinal ? settings.LengthZmm : settings.LengthXmm) * .001;
                double fixedCoordinate = ((longitudinal ? settings.OriginUmm : settings.OriginVmm) + rib.CoordinateMm) * .001;
                bool followsPanel = datum == null || rib.Direction == settings.PanelRibDirection;
                double thickness = (longitudinal ? settings.LongThicknessMm : settings.CrossThicknessMm) * .001;
                var guide = rib.Guide;
                var sectionFrame = panel.LayoutPlacement;
                var sectionFaces = faces;
                double sectionStation = fixedCoordinate;
                if (guide != null)
                {
                    // Keep the existing section solver in (along, height, across) coordinates.
                    // Rotate only its frame. Heights and the base plane remain unchanged.
                    var axes = new[] { Unit(0), Unit(1), Unit(2) };
                    axes[across] = guide.Normal;
                    axes[along] = guide.Along;
                    sectionFrame = axes.SelectMany(axis => IntoPanelFrame(axis, panel.LayoutPlacement, null, false))
                        .Concat(IntoPanelFrame(new double[3], panel.LayoutPlacement, null, true))
                        .Concat(new[] { 1d, 0, 0, 0 }).ToArray();
                    double[] Local(double[] point) => IntoPanelFrame(point, panel.LayoutPlacement, sectionFrame, true);
                    var origin = Local(guide.Point);
                    fixedCoordinate = origin[across];
                    var limits = GuideLimits(rib, settings, Local, along, across, thickness);
                    start = limits.Left;
                    span = limits.Right - start;
                    sectionFaces = faces.Select(f => (f.Source, f.Face, f.Sheet, Bounds: LocalBounds(f.Bounds, Local))).ToArray();
                    // The native cut lies on the Z=0 stock face, half a thickness away from the center.
                    double side = (along + 1) % 3 == h ? sign : -sign;
                    sectionStation = fixedCoordinate + side * thickness * .5;
                }
                List<double[]> samples;
                bool hasPanelContact = false;
                bool reverseStock = false;
                bool useBothSkins = false;
                int[] faceIndices = null;
                double tolerance = Math.Min(settings.PreviewChordToleranceMm * .001, .000025);
                List<double[]> Contact(double first, double last)
                {
                    var contact = ConnectedPanelSection(sectionFaces, sectionFrame, modeler, rib.Id, h, along,
                        across, sign, sectionStation, first, last, tolerance, out faceIndices, sectionOffset);
                    if (guide != null)
                    {
                        // The guide can be traversed uphill or downhill. Compare the two actual
                        // stock skins including their straight extensions. Reversing the local X
                        // axis puts the native Z=0 sketch on the other skin without moving the web.
                        var back = ConnectedPanelSection(sectionFaces, sectionFrame, modeler, rib.Id, h, along,
                            across, sign, 2 * fixedCoordinate - sectionStation, first, last, tolerance,
                            out int[] backFaces, sectionOffset);
                        double Area(List<double[]> points)
                        {
                            if (points.Count == 0) return double.PositiveInfinity;
                            double area = (points[0][along] - first) * points[0][h] +
                                (last - points.Last()[along]) * points.Last()[h];
                            for (int i = 1; i < points.Count; i++)
                                area += (points[i][along] - points[i-1][along]) * (points[i][h] + points[i-1][h]) / 2;
                            return sign * area;
                        }
                        var mixed = contact.Count == 0 || back.Count == 0 ? null : KadaiPanelContact.SwitchSkins(
                            new List<(int, double[][])> { (0, contact.ToArray()) },
                            new List<(int, double[][])> { (1, back.ToArray()) }, along, h, sign);
                        if (mixed != null)
                        {
                            useBothSkins = true;
                            faceIndices = faceIndices.Union(backFaces).ToArray();
                            contact = mixed.SelectMany((p, i) => p.Points.Skip(i == 0 ? 0 : 1)).ToList();
                        }
                        else if (Area(back) < Area(contact) - 1e-12)
                        {
                            reverseStock = true;
                            contact = back;
                            faceIndices = backFaces;
                        }
                    }
                    foreach (var point in contact)
                    {
                        point[h] -= sign * settings.GapToPanelMm * .001;
                        point[across] = fixedCoordinate;
                    }
                    return contact;
                }
                var vNotches = Array.Empty<KadaiPanelVNotch>();
                if (baseFace == null)
                {
                    samples = Contact(start, start + span);
                    if (samples.Count == 0) throw new InvalidOperationException(rib.Id + " nằm ngoài mặt panel.");
                }
                else
                {
                    Func<double, double[]> baseAt = coordinate =>
                    {
                        var point = new double[3];
                        point[h] = datum.PlaneCoordinateMm * .001;
                        point[along] = coordinate;
                        point[across] = fixedCoordinate;
                        bool Supported(double shift)
                        {
                            point[across] = fixedCoordinate + shift;
                            return IsOnFace(baseFace, IntoPanelFrame(point, sectionFrame, datum.Source.ComponentPlacement, true));
                        }
                        if (!Supported(0) || (guide != null && (!Supported(-thickness/2) || !Supported(thickness/2)))) return null;
                        point[across] = fixedCoordinate;
                        point[h] += sign * straightHeightMm * .001;
                        return point;
                    };
                    var baseSection = guide == null
                        ? TraceSection(baseAt, start, start + span, along, h, 0, sectionIntervals)
                        : TraceGuideBase(baseAt, start, start + span, along,
                            IntoPanelFrame(guide.Point, panel.LayoutPlacement, sectionFrame, true)[along], rib.Id);
                    if (baseSection.Count == 0)
                        throw new InvalidOperationException(rib.Id + " nằm ngoài mặt base. Kiểm tra khoảng chừa.");
                    samples = baseSection;
                    if (followsPanel)
                    {
                        double first = baseSection[0][along], last = baseSection[1][along];
                        var contact = Contact(first, last);
                        if (guide != null && contact.Count == 0)
                            throw new InvalidOperationException(rib.Id + ": đường dẫn không gặp panel trên tấm. Kiểm tra cạnh dẫn và khoảng chừa.");
                        if (contact.Count > 0)
                        {
                            hasPanelContact = true;
                            if (settings.PanelVNotch)
                            {
                                double bottomHeight = settings.BottomMm * .001;
                                vNotches = new[]
                                {
                                    new KadaiPanelVNotch(true, contact[0][along] - first, sign * contact[0][h] - bottomHeight),
                                    new KadaiPanelVNotch(false, contact.Last()[along] - first, sign * contact.Last()[h] - bottomHeight)
                                }.Where(notch => notch.Fits(last - first)).ToArray();
                            }
                            // Carry the nearest contact height horizontally to each edge of the base.
                            ExtendToBaseEdge(contact, baseSection[0][along], along, true);
                            ExtendToBaseEdge(contact, baseSection[1][along], along, false);
                            samples = contact;
                        }
                    }
                }
                double bottom = settings.BottomMm * .001;
                if (samples.Any(p => sign * p[h] <= bottom + .0001))
                    throw new InvalidOperationException(rib.Id + ": mặt đế ở sai phía panel hoặc quá sát. Kiểm tra hướng cao và mặt đế.");
                var heightDirection = Unit(h); heightDirection[h] = sign;
                var alongDirection = guide?.Along ?? Unit(along);
                if (reverseStock)
                {
                    samples.Reverse();
                    alongDirection = alongDirection.Select(value => -value).ToArray();
                    vNotches = vNotches.Reverse().Select(n => new KadaiPanelVNotch(!n.AtStart,
                        samples.First()[along] - samples.Last()[along] - n.X, n.Y)).ToArray();
                }
                var profile = new KadaiProfile3D { RibId = rib.Id, Direction = rib.Direction,
                    HasPanelContact = hasPanelContact,
                    PanelFaceIndices = faceIndices,
                    ConnectedPanelSection = hasPanelContact,
                    PanelVNotches = vNotches,
                    FootWidth = settings.FootWidth(rib.Direction),
                    ReverseFoot = settings.ReverseFoot(rib.Direction),
                    ThicknessMeters = thickness, FollowsGuide = guide != null, UseBothSkins = useBothSkins,
                    ExtrusionDirection = guide?.Normal ?? Unit(across), AlongDirection = alongDirection, HeightDirection = heightDirection,
                    Closed = true, ValidationMessage = "Panel section midpoint tolerance " + settings.PreviewChordToleranceMm + " mm." };
                profile.PointsWorldMeters.AddRange(samples);
                var bottomEnd = (double[])samples.Last().Clone(); bottomEnd[h] = sign * bottom;
                var bottomStart = (double[])samples.First().Clone(); bottomStart[h] = sign * bottom;
                profile.PointsWorldMeters.Add(bottomEnd); profile.PointsWorldMeters.Add(bottomStart);
                if (guide != null)
                    for (int i = 0; i < profile.PointsWorldMeters.Count; i++)
                        profile.PointsWorldMeters[i] = IntoPanelFrame(profile.PointsWorldMeters[i], sectionFrame, panel.LayoutPlacement, true);
                results.Add(profile);
            }
            if (datum != null && results.All(profile => !profile.HasPanelContact))
                throw new InvalidOperationException("Các mặt panel chưa giao với gân nào. Kiểm tra mặt đã chọn và phương bám panel.");
            if (settings.Braces != null)
            {
                var owners = results.ToDictionary(web => web.RibId);
                foreach (var rib in plan.LongRibs.Concat(plan.CrossRibs).Where(item => item.BraceOwner != null))
                    results.Add(BuildBrace(rib, owners[rib.BraceOwner.Id], settings,
                        point => IsOnFace(baseFace, IntoPanelFrame(point, panel.LayoutPlacement, datum.Source.ComponentPlacement, true))));
                KadaiJointGeometry.CheckBraceClearance(results);
            }
            return results;
        }

        private static KadaiProfile3D BuildBrace(KadaiRibPosition rib, KadaiProfile3D web, KadaiRequest settings,
            Func<double[], bool> onBase)
        {
            var config = settings.Braces;
            var guide = rib.BraceOwner.Guide;
            var axis = guide.Along;
            var run = guide.Normal.Select(x => rib.ReverseBrace ? -x : x).ToArray();
            var bottom = web.PointsWorldMeters;
            var a = bottom.Last();
            var b = bottom[bottom.Count - 2];
            double Project(double[] p) => p.Zip(axis, (x, y) => x * y).Sum();
            double width = Math.Abs(Project(a) - Project(b));
            // The stock can be reversed by the panel contact solver. Keep offsets relative
            // to the same guide edge throughout the bend, including the reversed last pair.
            var edge = (Project(a) > Project(b)) != config.FlipEdge ? a : b;
            double offset = rib.BraceOffsetMm * .001;
            double height = rib.BraceHeightMm * .001;
            double length = config.LengthMm * .001;
            double thickness = (rib.Direction == KadaiRibDirection.Longitudinal ?
                settings.LongThicknessMm : settings.CrossThicknessMm) * .001;
            string label = rib.Id + " tại " + web.RibId;
            if (offset < thickness/2 || offset + thickness/2 > width + 1e-8)
                throw new InvalidOperationException(label + ": tâm gân quá gần hoặc vượt mép tấm. Chỉnh khoảng cách tâm.");
            var contour = KadaiJointGeometry.LocalPoints(web, settings.BottomMm);
            double centerX = ReferenceEquals(edge, a) ? offset : width - offset;
            double left = centerX - thickness/2, right = centerX + thickness/2;
            for (int i = 1; i < contour.Length - 2; i++)
            {
                var p = contour[i-1]; var q = contour[i];
                if (Math.Max(p[0], q[0]) < left || Math.Min(p[0], q[0]) > right) continue;
                double Top(double at) => Math.Abs(q[0]-p[0]) < 1e-10 ? Math.Min(p[1], q[1]) :
                    p[1] + (q[1]-p[1])*Math.Max(0, Math.Min(1, (at-p[0])/(q[0]-p[0])));
                if (height > Math.Min(Top(left), Top(right)) + 1e-7)
                    throw new InvalidOperationException(label + ": gân cao hơn biên tấm tại chỗ tỳ. Giảm chiều cao gân.");
            }
            double[] At(double s, double h, double side = 0) => Enumerable.Range(0,3).Select(k => edge[k]
                + axis[k] * ((config.FlipEdge ? offset : -offset) + side)
                + run[k] * (web.ThicknessMeters/2 + s) + web.HeightDirection[k] * h).ToArray();
            for (int i = 0; i <= 8; i++)
                if (!onBase(At(length*i/8, 0, -thickness/2)) || !onBase(At(length*i/8, 0, thickness/2)))
                    throw new InvalidOperationException(label + ": chân gân ra ngoài đế. Giảm chiều dài hoặc đổi mép đo.");
            var brace = new KadaiProfile3D { RibId = rib.Id, Direction = rib.Direction, Closed = true,
                ThicknessMeters = thickness, AlongDirection = run, ExtrusionDirection = axis,
                HeightDirection = web.HeightDirection };
            brace.PointsWorldMeters.AddRange(new[] { At(0,height), At(length,height), At(length,0), At(0,0) });
            return brace;
        }

        private static double[] LocalBounds(double[] box, Func<double[], double[]> local)
        {
            var corners = Enumerable.Range(0, 8).Select(i => local(new[] { box[(i & 1)*3],
                box[1 + ((i >> 1) & 1)*3], box[2 + ((i >> 2) & 1)*3] })).ToArray();
            return Enumerable.Range(0, 6).Select(k => k < 3 ? corners.Min(p => p[k]) : corners.Max(p => p[k-3])).ToArray();
        }

        private static (double Left, double Right) GuideLimits(KadaiRibPosition rib, KadaiRequest settings,
            Func<double[], double[]> local, int along, int across, double thickness)
        {
            var center = local(rib.Guide.Point);
            double reach = (settings.LengthXmm + settings.LengthZmm) * .001;
            double left = -reach, right = reach;
            // Limit converging plates at the bisector of their projected stations. The
            // whole thickness must remain on its own side, even around a tight bend.
            foreach (var other in settings.GuideStations)
            {
                if (ReferenceEquals(rib.Guide, other)) continue;
                var p = local(other.Point);
                double x = p[along] - center[along], z = p[across] - center[across];
                double distance = Math.Sqrt(x*x + z*z);
                if (distance <= thickness + SectionJoinTolerance)
                    throw new InvalidOperationException(rib.Id + ": hai vị trí chiếu xuống đế trùng hoặc quá gần nhau. Chọn một đoạn xoắn ngắn hơn.");
                double limit = .5 * (distance*distance - Math.Abs(z)*thickness) - distance*SectionJoinTolerance;
                if (x > 1e-10) right = Math.Min(right, limit / x);
                if (x < -1e-10) left = Math.Max(left, limit / x);
            }
            return (center[along] + left, center[along] + right);
        }

        private static List<double[]> TraceGuideBase(Func<double, double[]> at, double start, double end, int along,
            double center, string id)
        {
            var anchor = at(center);
            if (anchor == null) throw new InvalidOperationException(id + ": vị trí trên đường dẫn chiếu ra ngoài mặt đế.");
            // Use the connected support interval containing this station on a non-convex base.
            double[] Limit(double stop)
            {
                var last = anchor;
                for (int i = 1; i <= 64; i++)
                {
                    double x = center + (stop - center) * i / 64;
                    var point = at(x);
                    if (point == null) return Boundary(at, x, last, along);
                    last = point;
                }
                return last;
            }
            var a = Limit(start);
            var b = Limit(end);
            if (b[along] - a[along] <= SectionJoinTolerance)
                throw new InvalidOperationException(id + ": không đủ chỗ đặt chân tấm trên đế.");
            return new List<double[]> { a, b };
        }

        internal SlottedLayout BuildBaseLayout(KadaiRequest settings, KadaiPanelSource panel, KadaiBaseDatum datum,
            Action<string> progress = null)
        {
            if (settings.GuideStations != null && settings.Tubes != null)
                throw new InvalidOperationException("Tắt tùy chọn tạo ống khi chia pitch theo đường dẫn 3D.");
            if (panel.AdditionalFaces.Length > 0 && settings.Tubes != null)
                throw new InvalidOperationException("Để tạo gân từ nhiều mặt panel, tắt tùy chọn tạo ống.");
            var request = LayoutOnBase(settings, datum);
            const double depthClearanceMm = .1;
            double straightHeight = request.FixedHeightMm;
            double thickness = Math.Max(request.LongThicknessMm, request.CrossThicknessMm);
            double seamMm = 0;
            if (request.Braces == null)
            {
                if (double.IsNaN(straightHeight) || double.IsInfinity(straightHeight) || straightHeight <= 2 * thickness + depthClearanceMm)
                    throw new InvalidOperationException("Chiều cao thanh cố định quá thấp để tạo rãnh ghép.");
                if (straightHeight >= datum.MinPanelHeightMm - .05)
                    throw new InvalidOperationException("Chiều cao thanh cố định chạm hoặc quá sát panel. Giảm chiều cao.");
                seamMm = request.JointHeightMm ?? (straightHeight >= 100 + thickness ? 100 : (straightHeight + depthClearanceMm) / 2);
                if (double.IsNaN(seamMm) || double.IsInfinity(seamMm) ||
                    seamMm < thickness + depthClearanceMm || seamMm > straightHeight - thickness)
                    throw new InvalidOperationException("Chiều cao rãnh từ mặt đế phải chừa đủ vật liệu ở cả hai phía của thanh đỡ.");
            }
            var plan = KadaiPlanner.Build(request);
            if (request.Tubes != null) progress?.Invoke("Đang bố trí ống và kiểm tra va chạm…");
            var tubes = request.Tubes == null ? null : CalculateTubes(request.Tubes, panel, datum);
            progress?.Invoke("Đang dựng biên dạng và rãnh ghép của gân…");
            var blanks = CalculateProfiles(plan, panel, datum, straightHeight);
            var cuts = KadaiJointGeometry.Build(plan, blanks, seamMm, depthClearanceMm);
            var profiles = KadaiJointGeometry.NotchedProfiles(plan, blanks, cuts);
            if (tubes != null) PlanTubeSeats(tubes, profiles, progress);
            return new SlottedLayout { Plan = plan, Blanks = blanks, Joints = cuts, JoinedCrossings = cuts.Values.Sum(list => list.Count) / 2,
                Profiles = profiles, Tubes = tubes };
        }

        internal (KadaiPlan Plan, List<KadaiProfile3D> Blanks) BuildPlacement(KadaiRequest settings,
            KadaiPanelSource panel, KadaiBaseDatum datum)
        {
            var request = LayoutOnBase(settings, datum);
            request.PreviewChordToleranceMm = .75;
            var plan = KadaiPlanner.Build(request);
            return (plan, CalculateProfiles(plan, panel, datum, request.FixedHeightMm, sectionIntervals: 16));
        }

        private KadaiRequest LayoutOnBase(KadaiRequest settings, KadaiBaseDatum datum)
        {
            if (datum == null || !IsSourceCurrent(datum.Source))
                throw new InvalidOperationException("Chọn mặt phẳng base trước khi Preview.");
            if (!settings.PanelRibDirection.HasValue || !settings.StartClearanceMm.HasValue || !settings.EndClearanceMm.HasValue)
                throw new ArgumentException("Chọn phương bám panel và nhập hai khoảng chừa.");
            var bounds = datum.BoundsInPanelMeters;
            var request = settings.Snapshot();
            request.HeightAxis = datum.HeightAxis;
            request.HeightSign = datum.HeightSign;
            request.BottomMm = datum.PlaneCoordinateMm * datum.HeightSign;
            int u = UAxis(datum.HeightAxis), v = VAxis(datum.HeightAxis);
            request.OriginUmm = bounds[u] * 1000;
            request.OriginVmm = bounds[v] * 1000;
            request.LengthXmm = (bounds[u + 3] - bounds[u]) * 1000;
            request.LengthZmm = (bounds[v + 3] - bounds[v]) * 1000;
            return request;
        }

        internal string ApplyBaseLayout(SlottedLayout layout, KadaiPanelSource panel, KadaiBaseDatum datum,
            string parentDirectory, KadaiApplyOptions options, Action<string> progress, Action<ModelDoc2, View> dimensionView,
            Func<ModelDoc2, View, SketchSegment, View> createSection = null)
        {
            CheckThread();
            if (layout == null || !IsSourceCurrent(panel) || datum == null || !IsSourceCurrent(datum.Source))
                throw new InvalidOperationException("Mô hình đã thay đổi. Hãy tạo lại Preview trước khi Apply.");
            var targetAssembly = panel.DocumentTransient;
            var assembly = targetAssembly as AssemblyDoc;
            if (assembly == null || !IsAssemblyEditingRoot(assembly))
                throw new InvalidOperationException("Apply cần Assembly đang mở ở chế độ chỉnh sửa cấp trên cùng.");
            if (targetAssembly.IsOpenedReadOnly() || targetAssembly.IsOpenedViewOnly())
                throw new InvalidOperationException("Assembly đang mở ở chế độ chỉ đọc. Hãy mở lại với quyền chỉnh sửa để Apply.");
            if (datum.Source.PanelPart.IsOpenedReadOnly() || datum.Source.PanelPart.IsOpenedViewOnly())
                throw new InvalidOperationException("Mở Part đế với quyền chỉnh sửa để tạo sketch vị trí tấm.");
            if (!Directory.Exists(parentDirectory))
                throw new InvalidOperationException("Chọn thư mục để lưu bộ chi tiết Kadai.");

            options.Validate(layout.Blanks);
            if (layout.Tubes != null)
            {
                KadaiApplyOptions.RequireTemplate(options.TubeTemplate, ".prtdot");
                if (string.IsNullOrWhiteSpace(options.TubeMaterialName) || !File.Exists(options.TubeMaterialDatabase))
                    throw new InvalidOperationException("Chọn vật liệu ống từ thư viện SolidWorks có thể truy cập.");
            }
            var openPartPaths = ((app.GetDocuments() as object[]) ?? new object[0]).OfType<ModelDoc2>()
                .Where(doc => doc.GetType() == (int)swDocumentTypes_e.swDocPART)
                .Select(doc => doc.GetPathName());
            var componentPaths = ((assembly.GetComponents(false) as object[]) ?? new object[0]).OfType<Component2>()
                .Select(component => component.GetPathName());
            var occupiedPartNames = openPartPaths.Concat(componentPaths)
                .Where(path => string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(stem => !string.IsNullOrEmpty(stem));
            var conflict = occupiedPartNames.Intersect(layout.Blanks.Select(rib => options.PartName(rib.RibId)),
                StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (conflict != null)
                throw new InvalidOperationException("Tên Part " + conflict + " đã được dùng trong Assembly hoặc tài liệu đang mở.");

            string name = "Kadai-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string target = Path.Combine(parentDirectory, name);
            ClearTemporaryPreview(null);
            try
            {
                var writer = new KadaiNativePrototype(app, options.MaterialDatabase, options.MaterialName, options.BendTablePath,
                    options.PartTemplate, options.DrawingTemplate);
                writer.InsertLayout(layout, targetAssembly, target, panel, datum, progress, options, dimensionView, createSection);
                return target;
            }
            catch (Exception ex)
            {
                if (Directory.Exists(target))
                    throw new InvalidOperationException(ex.Message + " Gói chưa hoàn tất: " + target, ex);
                throw;
            }
            finally
            {
                int error = 0;
                app.ActivateDoc3(panel.DocumentTransient.GetTitle(), false, 1, ref error);
            }
        }

        internal string ResolveMaterialDatabase(string database)
        {
            if (string.IsNullOrWhiteSpace(database)) return null;
            if (Path.IsPathRooted(database) && File.Exists(database)) return database;
            const string companyDatabase = @"C:\sw共有ライブラリ\材料ﾃﾞｰﾀﾍﾞｰｽ\kiku_板材_材料 2019.sldmat";
            string name = Path.GetFileNameWithoutExtension(database);
            var registered = app.GetMaterialDatabases() as object[] ?? new object[0];
            var matches = registered.OfType<string>().Concat(new[] { companyDatabase })
                .Where(path => File.Exists(path) && string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private sealed class InterruptedSectionException : InvalidOperationException
        {
            internal InterruptedSectionException()
                : base("Mặt được chọn tạo đoạn thanh bị ngắt. Kiểm tra biên base và panel.") { }
        }

        private sealed class NarrowSectionException : InvalidOperationException
        {
            internal NarrowSectionException() : base("Vùng tiếp xúc quá hẹp để dựng một thanh.") { }
        }

        private static List<double[]> TraceSection(Func<double, double[]> at, double start, double end,
            int along, int height, double chordTolerance, int intervals, bool allowLineBridges = false)
        {
            var samples = new List<double[]>();
            double step = (end - start) / intervals;
            var grid = new double[intervals + 1][];
            int first = -1, last = -1;
            for (int i = 0; i <= intervals; i++)
            {
                grid[i] = at(i == intervals ? end : start + step * i);
                if (grid[i] != null) { if (first < 0) first = i; last = i; }
            }
            if (first < 0) return samples;
            if (first == last)
                throw new NarrowSectionException();
            if (!allowLineBridges && Array.IndexOf(grid, null, first, last - first) >= 0)
                throw new InterruptedSectionException();
            var left = first == 0 ? grid[first] : Boundary(at, start + step * (first - 1), grid[first], along);
            var right = last == intervals ? grid[last] : Boundary(at, start + step * (last + 1), grid[last], along);
            samples.Add(left);
            if (chordTolerance == 0) samples.Add(right);
            else
            {
                for (int i = first; i <= last; i++)
                {
                    if (grid[i] == null)
                    {
                        int next = Array.FindIndex(grid, i + 1, point => point != null);
                        var before = Boundary(at, start + step * i, grid[i - 1], along);
                        var after = Boundary(at, start + step * (next - 1), grid[next], along);
                        Refine(at, samples, samples.Last(), before, along, height, chordTolerance, 0, allowLineBridges);
                        samples.Add(after);
                        i = next;
                    }
                    Refine(at, samples, samples.Last(), grid[i], along, height, chordTolerance, 0, allowLineBridges);
                }
                Refine(at, samples, samples.Last(), right, along, height, chordTolerance, 0, allowLineBridges);
            }
            return samples;
        }

        private static void ExtendToBaseEdge(List<double[]> top, double coordinate, int along, bool first)
        {
            int index = first ? 0 : top.Count - 1;
            if (Math.Abs(top[index][along] - coordinate) <= 1e-7)
            {
                top[index][along] = coordinate;
                return;
            }
            var end = (double[])top[index].Clone();
            end[along] = coordinate;
            if (first) top.Insert(0, end);
            else top.Add(end);
        }

        private static double[] Boundary(Func<double, double[]> intersect, double outside, double[] inside, int along)
        {
            for (int i = 0; i < 24 && Math.Abs(inside[along] - outside) > .00001; i++) {
                double mid = (inside[along] + outside) * .5;
                var p = intersect(mid); if (p == null) outside = mid; else inside = p;
            }
            return inside;
        }
        private static void Refine(Func<double, double[]> intersect, List<double[]> samples,
            double[] a, double[] b, int along, int height, double tolerance, int depth, bool allowLineBridges)
        {
            if (Math.Abs(a[along] - b[along]) <= 1e-7) return;
            double midpoint = (a[along] + b[along]) * .5;
            var mid = intersect(midpoint);
            if (mid == null)
            {
                if (!allowLineBridges) throw new InterruptedSectionException();
                if (depth >= 12 || samples.Count > 4096)
                    throw new InvalidOperationException("Không xác định được đủ đầu mút giao tuyến trong Preview.");
                var before = Boundary(intersect, midpoint, a, along);
                var after = Boundary(intersect, midpoint, b, along);
                Refine(intersect, samples, a, before, along, height, tolerance, depth + 1, true);
                samples.Add(after);
                Refine(intersect, samples, after, b, along, height, tolerance, depth + 1, true);
                return;
            }
            if (Math.Abs(mid[height] - (a[height] + b[height]) * .5) > tolerance) {
                if (depth >= 12 || samples.Count > 4096) throw new InvalidOperationException("Không đạt tolerance trong preview budget.");
                Refine(intersect, samples, a, mid, along, height, tolerance, depth + 1, allowLineBridges);
                Refine(intersect, samples, mid, b, along, height, tolerance, depth + 1, allowLineBridges);
            } else samples.Add(b);
        }
        private static double[] Intersect(Face2 face, Surface surface, Modeler modeler,
            int height, int along, int across, double coordinate, double fixedCoordinate,
            double low, double high, double gap, double sectionOffset)
        {
            var a = new double[3]; a[height] = low; a[along] = coordinate; a[across] = fixedCoordinate;
            var b = (double[])a.Clone(); b[height] = high;
            var hit = IntersectTrimmedFace(face, surface, modeler, a, b, Unit(height), sectionOffset);
            if (hit != null) hit[height] -= gap;
            return hit;
        }

        internal static double[] IntersectTrimmedFace(Face2 face, Surface surface, Modeler modeler,
            double[] a, double[] b, double[] direction, double sectionOffset)
        {
            Curve line = null, bounded = null;
            try {
                line = (Curve)modeler.CreateLine(a, direction);
                bounded = line.CreateTrimmedCurve2(a[0], a[1], a[2], b[0], b[1], b[2]);
                object points = null, parameters = null, uv = null;
                if (bounded == null || !surface.IntersectCurve2(bounded, a.Concat(b).ToArray(), ref points, ref parameters, ref uv)) return null;
                var xyz = points as double[]; if (xyz == null) return null;
                var hits = new List<double[]>();
                for (int i = 0; i + 2 < xyz.Length; i += 3) {
                    var p = new[] { xyz[i], xyz[i + 1], xyz[i + 2] };
                    bool onFace = sectionOffset == 0 ? IsOnFace(face, p) : IsOnOffsetFace(face, p, sectionOffset);
                    if (onFace
                        && !hits.Any(previous => PointDistanceSquared(previous, p) < 1e-14)) hits.Add(p);
                }
                if (hits.Count > 1) throw new NotSupportedException("Panel không single-valued theo datum đã chọn.");
                return hits.Count == 0 ? null : hits[0];
            } finally { ReleaseOwned(bounded); ReleaseOwned(line); }
        }


        internal const double SectionJoinTolerance = 1e-6;

        private static List<double[]> ConnectedPanelSection(
            (KadaiPanelSource Source, Face2 Face, Body2 Sheet, double[] Bounds)[] faces, double[] layoutPlacement,
            Modeler modeler, string ribId, int height, int along, int across, int heightSign, double station,
            double start, double end, double chordTolerance, out int[] faceIndices, double offset)
        {
            var sections = new List<(int Face, List<double[]> Points)>();
            for (int i = 0; i < faces.Length; i++)
            {
                var item = faces[i];
                if (station < item.Bounds[across] - SectionJoinTolerance - offset ||
                    station > item.Bounds[across + 3] + SectionJoinTolerance + offset) continue;
                var origin = new double[3];
                origin[across] = station;
                origin[height] = (item.Bounds[height] + item.Bounds[height + 3]) / 2;
                origin[along] = (item.Bounds[along] + item.Bounds[along + 3]) / 2;
                double size = Math.Max(item.Bounds[height + 3] - item.Bounds[height],
                    item.Bounds[along + 3] - item.Bounds[along]) + .01 + offset;
                var placement = item.Source.ComponentPlacement;
                var plane = modeler.CreatePlanarSurface2(IntoPanelFrame(origin, layoutPlacement, placement, true),
                    IntoPanelFrame(Unit(across), layoutPlacement, placement, false),
                    IntoPanelFrame(Unit(along), layoutPlacement, placement, false)) as Surface;
                Body2 tool = null, faceSheet = null;
                object[] edges = null;
                try
                {
                    tool = plane == null ? null : modeler.CreateSheetFromSurface(plane, new[] { -size, size, -size, size }) as Body2;
                    faceSheet = item.Sheet?.Copy() as Body2 ?? item.Face.CreateSheetBody() as Body2;
                    if (tool == null || faceSheet == null)
                        throw new InvalidOperationException(ribId + ": không tạo được mặt cắt tạm cho " + item.Source.FaceName + ".");
                    if (offset > 0 && item.Sheet == null)
                    {
                        var shifted = faceSheet.MakeOffset(offset, false) ??
                            throw new InvalidOperationException("Không offset được " + item.Source.FaceName + ".");
                        ReleaseOwned(faceSheet);
                        faceSheet = shifted;
                    }
                    edges = faceSheet.GetIntersectionEdges2(tool, false) as object[];
                    if (edges == null) continue;
                    // The kernel returns an edge on each body for the same intersection.
                    for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex += 2)
                    {
                        var edge = edges[edgeIndex] as Edge;
                        if (edge == null) continue;
                        var points = ReadSectionEdge(edge, chordTolerance).Select(point =>
                        {
                            var projected = IntoPanelFrame(point, placement, layoutPlacement, true);
                            projected[across] = station;
                            return projected;
                        }).ToList();
                        if (points.Count > 1)
                            sections.Add((i, points));
                    }
                }
                finally
                {
                    if (edges != null)
                        foreach (var edge in edges.Distinct()) ReleaseOwned(edge);
                    ReleaseOwned(faceSheet);
                    ReleaseOwned(tool);
                    ReleaseOwned(plane);
                }
            }

            faceIndices = Array.Empty<int>();
            var within = sections.Where(section => section.Points.Min(p => p[along]) <= end + SectionJoinTolerance &&
                section.Points.Max(p => p[along]) >= start - SectionJoinTolerance).ToArray();
            var contour = KadaiPanelContact.Join(within.Select(item => item.Points.ToArray()).ToArray(), along, height, heightSign);
            if (contour.Count == 0) return new List<double[]>();
            var chain = new List<double[]>();
            foreach (var point in contour.SelectMany(piece => piece.Points))
                if (chain.Count == 0 || PointDistanceSquared(chain.Last(), point) > 1e-14) chain.Add(point);
            var result = ClipSectionToBase(chain, along, start, end, ribId);
            if (result.Count < 2 || result.Last()[along] - result[0][along] <= SectionJoinTolerance)
                return new List<double[]>();
            // Closing the profile at the two stock edges must not cross a return wall.
            while (result.Count > 2 && Math.Abs(result[0][along] - start) < SectionJoinTolerance &&
                Math.Abs(result[1][along] - start) < SectionJoinTolerance && heightSign * (result[0][height] - result[1][height]) > 0)
                result.RemoveAt(0);
            while (result.Count > 2 && Math.Abs(result.Last()[along] - end) < SectionJoinTolerance &&
                Math.Abs(result[result.Count - 2][along] - end) < SectionJoinTolerance &&
                heightSign * (result.Last()[height] - result[result.Count - 2][height]) > 0)
                result.RemoveAt(result.Count - 1);
            faceIndices = contour.Select(piece => within[piece.Curve].Face).Distinct().OrderBy(index => index).ToArray();
            return result;
        }

        private void CreateFilledPreviewSheets(KadaiPanelSource panel, double offset, Dictionary<KadaiPanelSource, Body2> sheets)
        {
            var faces = panel.Faces.Select(source => (Source: source, Face: Resolve(source)))
                .Where(item => item.Face.GetLoopCount() > 1).ToArray();
            if (faces.Length == 0) return;
            var active = app.ActiveDoc as ModelDoc2;
            string template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            const int partType = (int)swDocumentTypes_e.swDocPART;
            bool visible = app.GetDocumentVisible(partType);
            try
            {
                foreach (var item in faces)
                {
                    var sheet = item.Face.CreateSheetBody() as Body2;
                    Body2 shifted = null;
                    ModelDoc2 scratch = null;
                    try
                    {
                        if (sheet == null) throw new InvalidOperationException("Không sao chép được " + item.Source.FaceName + ".");
                        if (offset > 0) shifted = sheet.MakeOffset(offset, false) ??
                            throw new InvalidOperationException("Không offset được " + item.Source.FaceName + ".");
                        // A hidden document can select the first imported surface reliably. Use a fresh one
                        // for each face so Untrim never depends on selection state from another surface.
                        try
                        {
                            app.DocumentVisible(false, partType);
                            scratch = app.NewDocument(template, 0, 0, 0) as ModelDoc2;
                        }
                        finally { app.DocumentVisible(visible, partType); }
                        if (!(scratch is PartDoc part)) throw new InvalidOperationException("Không tạo được Part tạm để vá mặt panel.");
                        var copied = part.CreateFeatureFromBody3(shifted ?? sheet, false, 0) as Feature;
                        if (copied == null) throw new InvalidOperationException("Không nạp được mặt tạm của " + item.Source.FaceName + ".");
                        var filled = KadaiNativePrototype.FillReferenceHoles(scratch, copied);
                        var face = ((object[])filled.GetFaces()).OfType<Face2>().Single();
                        var detached = face.CreateSheetBody() as Body2;
                        if (detached == null) throw new InvalidOperationException("Không lấy được mặt đã vá của " + item.Source.FaceName + ".");
                        sheets.Add(item.Source, detached);
                    }
                    finally
                    {
                        if (scratch != null) app.CloseDoc(scratch.GetTitle());
                        ReleaseOwned(shifted);
                        ReleaseOwned(sheet);
                    }
                }
            }
            finally
            {
                if (active != null && app.IsSame(app.ActiveDoc, active) != (int)swObjectEquality.swObjectSame)
                {
                    int error = 0;
                    app.ActivateDoc3(active.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
                }
            }
        }

        private static List<double[]> ReadSectionEdge(Edge edge, double chordTolerance)
        {
            var curve = edge.GetCurve() as Curve;
            var bounds = edge.GetCurveParams3();
            try
            {
                if (curve == null || bounds == null)
                    throw new InvalidOperationException("Không đọc được giao tuyến của mặt panel.");
                var start = (double[])bounds.StartPoint;
                var end = (double[])bounds.EndPoint;
                var points = new List<double[]> { start };
                if (!curve.IsLine())
                {
                    var vertices = curve.GetTessPts(chordTolerance, 0, start, end) as double[];
                    if (vertices == null || vertices.Length < 6)
                        throw new InvalidOperationException("Không chia được điểm trên giao tuyến cong của panel.");
                    var samples = Enumerable.Range(0, vertices.Length / 3).Select(i =>
                        new[] { vertices[i * 3], vertices[i * 3 + 1], vertices[i * 3 + 2] }).ToList();
                    if (PointDistanceSquared(samples[0], end) < PointDistanceSquared(samples[0], start))
                        samples.Reverse();
                    foreach (var point in samples)
                        if (PointDistanceSquared(points.Last(), point) > 1e-14 &&
                            PointDistanceSquared(end, point) > 1e-14) points.Add(point);
                }
                if (PointDistanceSquared(points.Last(), end) > 1e-14) points.Add(end);
                return points;
            }
            finally
            {
                ReleaseOwned(bounds);
                ReleaseOwned(curve);
            }
        }

        private static List<double[]> ClipSectionToBase(List<double[]> chain, int along, double start, double end, string ribId)
        {
            var result = new List<double[]>();
            for (int i = 1; i < chain.Count; i++)
            {
                var a = chain[i - 1];
                var b = chain[i];
                var span = b[along] - a[along];
                double first = 0, last = 1;
                if (Math.Abs(span) < 1e-10)
                {
                    if (a[along] < start - SectionJoinTolerance || a[along] > end + SectionJoinTolerance) continue;
                }
                else
                {
                    double t1 = (start - a[along]) / span, t2 = (end - a[along]) / span;
                    first = Math.Max(0, Math.Min(t1, t2));
                    last = Math.Min(1, Math.Max(t1, t2));
                    if (last <= first) continue;
                }
                var left = InterpolateSectionPoint(a, b, first);
                var right = InterpolateSectionPoint(a, b, last);
                if (PointDistanceSquared(left, right) <= 1e-14) continue;
                if (result.Count == 0) result.Add(left);
                else if (PointDistanceSquared(result.Last(), left) > SectionJoinTolerance * SectionJoinTolerance)
                    throw new InvalidOperationException(ribId + ": giao tuyến bị tách thành nhiều đoạn trong phạm vi mặt đế.");
                result.Add(right);
            }
            return result;
        }

        private static double[] InterpolateSectionPoint(double[] a, double[] b, double fraction) =>
            Enumerable.Range(0, a.Length).Select(i => a[i] + (b[i] - a[i]) * fraction).ToArray();

        private static double PointDistanceSquared(double[] a, double[] b) =>
            a.Zip(b, (left, right) => (left - right) * (left - right)).Sum();

        private static bool IsOnOffsetFace(Face2 face, double[] point, double offset)
        {
            var closest = face.GetClosestPointOn(point[0], point[1], point[2]) as double[];
            if (closest == null) return false;
            double distance = Math.Sqrt(Enumerable.Range(0, 3).Sum(i => Math.Pow(point[i] - closest[i], 2)));
            return Math.Abs(distance - offset) < .000002;
        }

        private static bool IsOnFace(Face2 face, double[] point)
        {
            var closest = face.GetClosestPointOn(point[0], point[1], point[2]) as double[];
            return closest != null && Enumerable.Range(0, 3).Sum(i =>
                (point[i] - closest[i]) * (point[i] - closest[i])) < 1e-14;
        }
        internal Body2 CreatePreviewBody(KadaiProfile3D profile)
        {
            CheckThread();
            var modeler = (Modeler)app.GetModeler();
            var math = (MathUtility)app.GetMathUtility();
            var curves = new List<Curve>();
            var untrimmed = new List<Curve>();
            Surface plane = null; Body2 sheet = null; MathVector normal = null;
            try {
                var points = profile.PointsWorldMeters;
                for (int i = 0; i < points.Count; i++) {
                    var a = (double[])points[i].Clone(); var b = (double[])points[(i + 1) % points.Count].Clone();
                    // The grid coordinate is the rib center plane.
                    for (int k = 0; k < 3; k++) { a[k] -= profile.ExtrusionDirection[k] * profile.ThicknessMeters / 2;
                        b[k] -= profile.ExtrusionDirection[k] * profile.ThicknessMeters / 2; }
                    var direction = Enumerable.Range(0, 3).Select(k => b[k] - a[k]).ToArray();
                    double length = Math.Sqrt(direction.Sum(x => x * x));
                    if (length < 1e-8) throw new InvalidOperationException("Degenerate preview edge.");
                    Curve line = (Curve)modeler.CreateLine(a, direction.Select(x => x / length).ToArray());
                    untrimmed.Add(line);
                    var trim = line.CreateTrimmedCurve2(a[0], a[1], a[2], b[0], b[1], b[2]);
                    if (trim == null) throw new InvalidOperationException("Invalid preview edge."); curves.Add(trim);
                }
                var root = (double[])points[0].Clone();
                for (int k = 0; k < 3; k++) root[k] -= profile.ExtrusionDirection[k] * profile.ThicknessMeters / 2;
                plane = (Surface)modeler.CreatePlanarSurface2(root, profile.ExtrusionDirection, profile.AlongDirection);
                sheet = plane.CreateTrimmedSheet5(curves.ToArray(), true, 1e-7) as Body2;
                if (sheet == null) throw new InvalidOperationException("Cannot close the section profile.");
                normal = (MathVector)math.CreateVector(profile.ExtrusionDirection);
                var solid = modeler.CreateExtrudedBody(sheet, normal, profile.ThicknessMeters);
                if (solid == null || solid.GetType() != 0) { ReleaseOwned(solid); throw new InvalidOperationException("Preview extrusion failed."); }
                if (profile.OrientationHole == null) return solid;
                try { return CutPreviewHole(modeler, solid, profile); }
                finally { ReleaseOwned(solid); }
            } finally { foreach (var c in curves.Concat(untrimmed).Distinct()) ReleaseOwned(c);
                ReleaseOwned(normal); ReleaseOwned(sheet); ReleaseOwned(plane); }
        }

        private static Body2 CutPreviewHole(Modeler modeler, Body2 solid, KadaiProfile3D profile)
        {
            var hole = profile.OrientationHole;
            var origin = profile.PointsWorldMeters[profile.PointsWorldMeters.Count - 1];
            var axis = profile.ExtrusionDirection;
            const double overrun = .001;
            var center = Enumerable.Range(0, 3).Select(i => origin[i] + hole.X * profile.AlongDirection[i]
                + hole.Y * profile.HeightDirection[i] - axis[i] * (profile.ThicknessMeters / 2 + overrun));
            var parameters = center.Concat(axis).Concat(new[] { hole.Diameter / 2, profile.ThicknessMeters + 2 * overrun }).ToArray();
            var punch = modeler.CreateBodyFromCyl(parameters) as Body2;
            if (punch == null) throw new InvalidOperationException("Không dựng được lỗ định hướng Preview.");
            try
            {
                var results = (solid.Operations2((int)swBodyOperationType_e.SWBODYCUT, punch, out int error)
                    as object[] ?? new object[0]).OfType<Body2>().ToArray();
                if (error == 0 && results.Length == 1) return results[0];
                foreach (var body in results) ReleaseOwned(body);
                throw new InvalidOperationException("Không cắt được lỗ định hướng Preview cho " + profile.RibId + ".");
            }
            finally { ReleaseOwned(punch); }
        }
        public void ShowTemporaryPreview(ModelDoc2 document, KadaiPlan plan, List<KadaiProfile3D> ribs)
        {
            if (document?.GetType() != (int)swDocumentTypes_e.swDocPART)
                throw new InvalidOperationException("Preview trong Assembly cần mặt của component đã Capture.");
            ShowTemporaryPreview(document, ribs, null);
        }

        internal void ShowTemporaryPreview(KadaiPanelSource source, List<KadaiProfile3D> ribs)
        {
            if (!IsSourceCurrent(source))
                throw new InvalidOperationException("Nguồn panel đã đổi; Capture lại mặt.");
            ShowTemporaryPreview(source.DocumentTransient, ribs, source.LayoutComponent);
        }

        internal void ShowTemporaryPreview(KadaiPanelSource source, SlottedLayout layout)
        {
            if (!IsSourceCurrent(source))
                throw new InvalidOperationException("Nguồn panel đã đổi; Capture lại mặt.");
            ShowTemporaryPreview(source.DocumentTransient, layout.Profiles, source.LayoutComponent, layout.Tubes);
        }

        internal void ShowPlacementPreview(KadaiPanelSource source, List<KadaiProfile3D> ribs)
        {
            if (!IsSourceCurrent(source)) throw new InvalidOperationException("Nguồn panel đã đổi; chọn lại mặt.");
            ShowTemporaryPreview(source.DocumentTransient, ribs, source.LayoutComponent, placementOnly: true);
        }

        private void ShowTemporaryPreview(ModelDoc2 document, List<KadaiProfile3D> ribs, Component2 component,
            KadaiTubeLayout tubes = null, bool placementOnly = false)
        {
            CheckThread();
            var active = app.ActiveDoc as ModelDoc2;
            if (document == null || active == null || !SameDocument(document, active))
                throw new InvalidOperationException("Kích hoạt lại Assembly hoặc Part chứa panel.");
            bool dirty = document.GetSaveFlag();
            var bodiesToDisplay = new Dictionary<string, (Body2 Body, int Color, double[] Across)>();
            var context = (object)component ?? document;
            try {
                bool bent = ribs.Any(rib => rib.FootWidth > 0);
                var writer = bent && !placementOnly ? new KadaiNativePrototype(app) : null;
                foreach (var rib in ribs) {
                    int color = rib.Direction == KadaiRibDirection.Longitudinal ? 0x70C040 : 0x4090F0;
                    var body = rib.FootWidth > 0 && !placementOnly ? writer.CreateFootPreview(document, rib) : CreatePreviewBody(rib);
                    try
                    {
                        if (rib.PanelVNotches.Length > 0) body = CutPanelVPreview(body, rib);
                        if (tubes != null) body = CutTubePreview(body, rib, tubes, tubes.Seats[rib.RibId]);
                    }
                    catch { ReleaseOwned(body); throw; }
                    bodiesToDisplay.Add(rib.RibId, (body, color, rib.ExtrusionDirection));
                    if (placementOnly && rib.FootWidth > 0)
                    {
                        var foot = CreatePlacementFoot(rib);
                        bodiesToDisplay.Add(rib.RibId + "/foot", (foot, 0xDEC15B, rib.ExtrusionDirection));
                    }
                }
                if ((bent || ribs.Any(r => r.FollowsGuide)) && !placementOnly)
                {
                    var modeler = (Modeler)app.GetModeler();
                    var bodies = ribs.Select(rib => bodiesToDisplay[rib.RibId].Body).ToArray();
                    for (int i = 1; i < bodies.Length; i++)
                    {
                        object first = null, second = null, overlap = null;
                        if (modeler.CheckInterference3(new[] { bodies[i] }, bodies.Take(i).ToArray(), 0, ref first, ref second, ref overlap))
                            throw new InvalidOperationException(bent
                                ? "Cánh L hoặc thân gân giao thể tích ở " + ribs[i].RibId + ". Chỉnh chiều rộng, hướng bẻ hoặc khoảng cách thanh."
                                : ribs[i].RibId + " cấn tấm khác. Kiểm tra khoảng chừa hoặc số tấm.");
                    }
                }
                if (tubes != null)
                {
                    var modeler = (Modeler)app.GetModeler();
                    for (int i = 0; i < tubes.Axes.Length; i++)
                    {
                        const int tubeColor = 0xD0D5DC;
                        var body = CreateTubePreview(modeler, tubes, i);
                        bodiesToDisplay.Add(KadaiTubeLayout.Id(i), (body, tubeColor, tubes.Axes[i].Direction.Array()));
                    }
                }
                if (document.GetSaveFlag() != dirty) throw new InvalidOperationException("Preview unexpectedly changed document save state.");
                // Display3 with a Component2 applies its placement to Part-local geometry.
                foreach (var preview in bodiesToDisplay.Values) DisplayPreviewBody(preview.Body, preview.Color, context);
                ClearPreviewBodies(redraw: previewDocument != null && !SameDocument(previewDocument, document));
                previewDocument = document;
                previewContext = context;
                foreach (var entry in bodiesToDisplay) visibleBodies.Add(entry.Key, entry.Value);
                bodiesToDisplay.Clear();
                document.GraphicsRedraw2();
            }
            finally
            {
                foreach (var preview in bodiesToDisplay.Values)
                {
                    try { preview.Body.Hide(context); } catch (COMException) { }
                    finally { ReleaseOwned(preview.Body); }
                }
            }
        }

        private Body2 CutPanelVPreview(Body2 body, KadaiProfile3D rib)
        {
            var modeler = (Modeler)app.GetModeler();
            var current = body;
            var origin = rib.PointsWorldMeters.Last();
            try
            {
                foreach (var notch in rib.PanelVNotches)
                {
                    var cutter = new KadaiProfile3D
                    {
                        ThicknessMeters = rib.ThicknessMeters + .002,
                        ExtrusionDirection = rib.ExtrusionDirection,
                        AlongDirection = rib.AlongDirection
                    };
                    foreach (var point in notch.Outline())
                        cutter.PointsWorldMeters.Add(Enumerable.Range(0, 3).Select(axis =>
                            origin[axis] + point[0] * rib.AlongDirection[axis] + point[1] * rib.HeightDirection[axis]).ToArray());
                    var tool = CreatePreviewBody(cutter);
                    try
                    {
                        var cut = SubtractBody(current, tool, "Không tạo được rãnh V tại mép panel cho " + rib.RibId + ".");
                        if (!ReferenceEquals(current, body)) ReleaseOwned(current);
                        current = cut;
                    }
                    finally { ReleaseOwned(tool); }
                }
            }
            catch
            {
                if (!ReferenceEquals(current, body)) ReleaseOwned(current);
                throw;
            }
            ReleaseOwned(body);
            return current;
        }

        private Body2 CreatePlacementFoot(KadaiProfile3D rib)
        {
            var along = CircleFaceTubeLayout.Point3.Read(rib.AlongDirection);
            var height = CircleFaceTubeLayout.Point3.Read(rib.HeightDirection);
            var lateral = along.Cross(height) * (rib.ReverseFoot ? -1 : 1);
            var offset = lateral * ((rib.ThicknessMeters + rib.FootWidth) / 2);
            var left = CircleFaceTubeLayout.Point3.Read(rib.PointsWorldMeters.Last()) + offset;
            var right = CircleFaceTubeLayout.Point3.Read(rib.PointsWorldMeters[rib.PointsWorldMeters.Count - 2]) + offset;
            var rise = height * rib.ThicknessMeters;
            var foot = new KadaiProfile3D { RibId = rib.RibId, ThicknessMeters = rib.FootWidth,
                ExtrusionDirection = lateral.Array(), AlongDirection = rib.AlongDirection, HeightDirection = rib.HeightDirection };
            foot.PointsWorldMeters.AddRange(new[] { left, right, right + rise, left + rise }.Select(point => point.Array()));
            return CreatePreviewBody(foot);
        }

        internal void SetHighlightedRib(string ribId, KadaiUraSide side)
        {
            CheckThread();
            if (ribId == highlightedRibId && side == highlightedSide) return;
            var active = app.ActiveDoc as ModelDoc2;
            if (previewDocument == null || active == null || !SameDocument(previewDocument, active))
                throw new InvalidOperationException("Kích hoạt lại tài liệu chứa Preview 3D.");
            if (ribId != null && !visibleBodies.ContainsKey(ribId))
                throw new InvalidOperationException("Không tìm thấy thanh trong Preview 3D: " + ribId);

            try
            {
                RemoveUraPreview();
                if (highlightedRibId != null)
                {
                    var previous = visibleBodies[highlightedRibId];
                    previous.Body.Hide(previewContext);
                    if (isolatedRibId == null || isolatedRibId == highlightedRibId)
                        DisplayPreviewBody(previous.Body, previous.Color);
                }
                if (ribId != null)
                {
                    var current = visibleBodies[ribId];
                    current.Body.Hide(previewContext);
                    DisplayPreviewBody(current.Body, HighlightColor);
                    if (side != KadaiUraSide.Unset)
                    {
                        var face = (current.Body.GetFaces() as object[] ?? new object[0]).OfType<Face2>().Where(candidate =>
                            candidate.Normal is double[] normal &&
                            normal.Zip(current.Across, (x, y) => x * y).Sum() * (int)side > .999999)
                            .OrderByDescending(candidate => candidate.GetArea()).First();
                        uraPreview = face.CreateSheetBody() as Body2;
                        if (uraPreview == null) throw new InvalidOperationException("Không dựng được Preview mặt ウラ.");
                        var shift = new[] { 1d, 0, 0, 0, 1d, 0, 0, 0, 1d }
                            .Concat(current.Across.Select(axis => axis * (int)side * .00005))
                            .Concat(new[] { 1d, 0, 0, 0 }).ToArray();
                        var transform = ((MathUtility)app.GetMathUtility()).CreateTransform(shift) as MathTransform;
                        if (!uraPreview.ApplyTransform(transform))
                            throw new InvalidOperationException("Không hiển thị được mặt ウラ đã chọn.");
                        DisplayPreviewBody(uraPreview, KadaiUraAppearance.ColorRef);
                    }
                }
                highlightedRibId = ribId;
                highlightedSide = side;
                previewDocument.GraphicsRedraw2();
            }
            catch { ClearTemporaryPreview(null); throw; }
        }

        internal void SetInspectionIsolation(string ribId)
        {
            CheckThread();
            if (isolatedRibId == ribId) return;
            if (previewDocument == null || (ribId != null && !visibleBodies.ContainsKey(ribId)))
                throw new InvalidOperationException("Không tìm được thanh trong Preview.");
            try
            {
                foreach (var entry in visibleBodies)
                {
                    var body = entry.Value;
                    body.Body.Hide(previewContext);
                    if (ribId == null || ribId == entry.Key)
                        DisplayPreviewBody(body.Body, entry.Key == highlightedRibId ? HighlightColor : body.Color);
                }
                isolatedRibId = ribId;
                previewDocument.GraphicsRedraw2();
            }
            catch { ClearTemporaryPreview(null); throw; }
        }

        internal InspectionView BeginInspection(KadaiPanelSource source)
        {
            CheckThread();
            if (!IsSourceCurrent(source) || !(source.DocumentTransient.ActiveView is ModelView view))
                throw new InvalidOperationException("Mở lại Assembly để xem mặt ウラ.");
            return new InspectionView(this, source, view);
        }

        internal sealed class InspectionView : IDisposable
        {
            private readonly KadaiPreviewBackend backend;
            private readonly KadaiPanelSource source;
            private readonly ModelView view;
            private readonly MathUtility math;
            private readonly double[] orientation, translation;
            private readonly double scale;
            private bool adjusted;

            internal InspectionView(KadaiPreviewBackend backend, KadaiPanelSource source, ModelView view)
            {
                this.backend = backend;
                this.source = source;
                this.view = view;
                math = (MathUtility)backend.app.GetMathUtility();
                orientation = (double[])view.Orientation3.ArrayData;
                translation = (double[])view.Translation3.ArrayData;
                scale = view.Scale2;
            }

            internal KadaiUraSide VisibleSide(KadaiProfile3D rib)
            {
                var worldNormal = IntoPanelFrame(rib.ExtrusionDirection, source.LayoutPlacement, null, false);
                var vector = (MathVector)math.CreateVector(worldNormal);
                var relative = (MathVector)vector.MultiplyTransform(view.Orientation3);
                var direction = (double[])relative.ArrayData;
                if (Math.Abs(direction[2]) < .25 * Math.Sqrt(direction.Sum(value => value * value)))
                    return KadaiUraSide.Unset;
                return direction[2] < 0 ? KadaiUraSide.First : KadaiUraSide.Second;
            }

            internal void LookAt(KadaiProfile3D rib, KadaiUraSide side)
            {
                if (!backend.IsSourceCurrent(source) || !backend.visibleBodies.TryGetValue(rib.RibId, out var displayed))
                    throw new InvalidOperationException("Quay lại Assembly đã Preview để xem thanh.");
                var normal = IntoPanelFrame(rib.ExtrusionDirection, source.LayoutPlacement, null, false)
                    .Select(value => value * (int)side).ToArray();
                var up = IntoPanelFrame(rib.HeightDirection, source.LayoutPlacement, null, false);
                var right = new[] { up[1] * normal[2] - up[2] * normal[1], up[2] * normal[0] - up[0] * normal[2],
                    up[0] * normal[1] - up[1] * normal[0] };
                var worldToView = new[] { right[0], up[0], normal[0], right[1], up[1], normal[1],
                    right[2], up[2], normal[2], 0d, 0, 0, 1, 0, 0, 0 };
                adjusted = true;
                view.Orientation3 = (MathTransform)math.CreateTransform(worldToView);
                var box = (double[])displayed.Body.GetBodyBox();
                var corners = (from x in new[] { box[0], box[3] }
                               from y in new[] { box[1], box[4] }
                               from z in new[] { box[2], box[5] }
                               select IntoPanelFrame(new[] { x, y, z }, source.ComponentPlacement, null, true)).ToArray();
                const double padding = .02;
                source.DocumentTransient.ViewZoomTo2(corners.Min(point => point[0]) - padding,
                    corners.Min(point => point[1]) - padding, corners.Min(point => point[2]) - padding,
                    corners.Max(point => point[0]) + padding, corners.Max(point => point[1]) + padding,
                    corners.Max(point => point[2]) + padding);
                source.DocumentTransient.GraphicsRedraw2();
            }

            public void Dispose()
            {
                try
                {
                    if (!adjusted || !backend.IsSourceCurrent(source)) return;
                    view.Orientation3 = (MathTransform)math.CreateTransform(orientation);
                    view.Translation3 = (MathVector)math.CreateVector(translation);
                    view.Scale2 = scale;
                    source.DocumentTransient.GraphicsRedraw2();
                }
                catch (COMException) { }
            }
        }

        private void DisplayPreviewBody(Body2 body, int color)
        {
            DisplayPreviewBody(body, color, previewContext);
        }

        private static void DisplayPreviewBody(Body2 body, int color, object context)
        {
            int result = body.Display3(context, color, 0);
            if (result != 0) throw new InvalidOperationException("Display3 failed: " + result);
        }

        public void ClearTemporaryPreview(ModelDoc2 ignored)
        {
            ClearPreviewBodies(redraw: true);
        }

        private void ClearPreviewBodies(bool redraw)
        {
            CheckThread();
            RemoveUraPreview();
            foreach (var preview in visibleBodies.Values) {
                var body = preview.Body;
                try { if (previewContext != null) body.Hide(previewContext); } catch (COMException) { }
                finally { ReleaseOwned(body); }
            }
            visibleBodies.Clear();
            highlightedRibId = null;
            isolatedRibId = null;
            highlightedSide = KadaiUraSide.Unset;
            try { if (redraw && previewDocument != null) previewDocument.GraphicsRedraw2(); } catch (COMException) { }
            previewDocument = null;
            previewContext = null;
        }

        private void RemoveUraPreview()
        {
            if (uraPreview == null) return;
            try { if (previewContext != null) uraPreview.Hide(previewContext); }
            catch (COMException) { }
            finally { ReleaseOwned(uraPreview); uraPreview = null; }
        }
        private static void ReleaseOwned(object value)
        {
            // Only locally created Modeler objects; never final-release app/doc/face.
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        public List<KadaiPartResult> ApplyToNewWorkingCopy(ModelDoc2 d, KadaiPlan p, List<KadaiProfile3D> r)
        { throw new NotSupportedException("Apply locked: exact contour, assembly fit and regeneration have not passed production validation."); }
        public void GenerateManufacturingFiles(List<KadaiPartResult> parts)
        { throw new NotSupportedException("Manufacturing locked until full package validation."); }
        public void Dispose() { ClearTemporaryPreview(null); }
    }
}
