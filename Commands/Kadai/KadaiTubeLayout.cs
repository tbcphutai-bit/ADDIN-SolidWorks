using System;
using System.Collections.Generic;
using System.Linq;
using ADDIN.Commands.CircleFaceTubeLayout;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ADDIN.Commands.Kadai
{
    internal sealed class KadaiTubeSettings
    {
        internal readonly int? Count;
        internal readonly int ShortCount;
        internal readonly SmallEndSpacingMode Spacing;
        internal readonly double Diameter, Wall, Margin, SeatClearance, SeatDepth;

        internal KadaiTubeSettings(int? count, SmallEndSpacingMode spacing, double diameterMm, double wallMm,
            double marginMm, double seatClearanceMm)
            : this(count, spacing, diameterMm, wallMm, marginMm, seatClearanceMm, 0)
        {
        }

        internal KadaiTubeSettings(int? count, SmallEndSpacingMode spacing, double diameterMm, double wallMm,
            double marginMm, double seatClearanceMm, int shortCount)
            : this(count, spacing, diameterMm, wallMm, marginMm, seatClearanceMm, shortCount, 2)
        {
        }

        internal KadaiTubeSettings(int? count, SmallEndSpacingMode spacing, double diameterMm, double wallMm,
            double marginMm, double seatClearanceMm, int shortCount, double seatDepthMm)
        {
            if (count < 2 || count > 150 || !(diameterMm > 2) || !(wallMm > 0 && wallMm * 2 < diameterMm)
                || marginMm < 0 || seatClearanceMm < 0 || seatClearanceMm > diameterMm / 4
                || (!count.HasValue && spacing != SmallEndSpacingMode.TangentContact))
                throw new ArgumentException("Kiểm tra số ống, đường kính, chiều dày và khe hở.");
            if (shortCount < 0 || (shortCount > 0 && (!count.HasValue || shortCount >= count.Value || spacing != SmallEndSpacingMode.EqualPitch)))
                throw new ArgumentException("Nhập số lượng cho cả hai loại ống, tổng cộng tối đa 150 ống.");
            if (!(seatDepthMm > 0 && seatDepthMm < diameterMm))
                throw new ArgumentException("Độ sâu rãnh đặt ống phải lớn hơn 0 và nhỏ hơn đường kính ngoài ống.");
            Count = count;
            ShortCount = shortCount;
            Spacing = spacing;
            Diameter = diameterMm * .001;
            Wall = wallMm * .001;
            Margin = marginMm * .001;
            SeatClearance = seatClearanceMm * .001;
            SeatDepth = seatDepthMm * .001;
        }

        // Move the top of the web while preserving the tube axes and radial clearance.
        internal double PanelOffset => Diameter - SeatDepth;
        internal double Radius => Diameter / 2;
        internal bool AlignToBase => ShortCount > 0;
    }

    internal sealed class KadaiTubeLayout
    {
        internal readonly KadaiTubeSettings Settings;
        internal readonly TubeAxis[] Axes;
        internal readonly Dictionary<string, List<TubeSeat>> Seats = new Dictionary<string, List<TubeSeat>>();

        internal KadaiTubeLayout(KadaiTubeSettings settings, TubeAxis[] axes)
        {
            Settings = settings;
            Axes = axes;
        }

        internal static string Id(int index) => "T-" + (index + 1).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);

        internal sealed class TubeSeat
        {
            internal readonly int TubeIndex;
            internal readonly double OutwardOffset, Radius;
            internal readonly Point3 Center, Normal, MajorDirection;

            internal TubeSeat(int tubeIndex, double outwardOffset, double radius, Point3 center, Point3 normal, Point3 majorDirection)
            {
                TubeIndex = tubeIndex;
                OutwardOffset = outwardOffset;
                Radius = radius;
                Center = center;
                Normal = normal;
                MajorDirection = majorDirection;
            }
        }
    }

    internal sealed partial class KadaiPreviewBackend
    {
        private KadaiTubeLayout CalculateTubes(KadaiTubeSettings settings, KadaiPanelSource panel, KadaiBaseDatum datum)
        {
            var face = Resolve(panel);
            var modeler = (Modeler)app.GetModeler();
            // The shared solver logs each pair synchronously. Keep Debug Output out of the preview loop.
            Action<string> log = _ => { };
            using (var existing = ExternalBodyContext.Create(app, panel.DocumentTransient, panel.PanelComponent, face, modeler, log))
            {
                Point3 ToAssembly(Point3 point) => Point3.Read(IntoPanelFrame(point.Array(), panel.ComponentPlacement, null, true));
                var solver = new SwFaceLayout(face, modeler, log, existing, ToAssembly);
                var result = solver.Analyze(settings.Count, settings.Diameter, settings.Margin, false, settings.Spacing);
                if (result.Issue != null) throw new InvalidOperationException(result.Issue);
                if (result.Axes.Length == 0 || result.Axes.Length > 150)
                    throw new InvalidOperationException("Số ống vượt giới hạn 150. Hãy nhập số ống.");
                foreach (var axis in result.Axes)
                {
                    foreach (var point in new[] { axis.A, (axis.A + axis.B) * .5, axis.B })
                    {
                        var nearest = face.GetClosestPointOn(point.X, point.Y, point.Z) as double[];
                        if (nearest == null || (point.Array()[datum.HeightAxis] - nearest[datum.HeightAxis]) * datum.HeightSign >= 0)
                            throw new InvalidOperationException("Chọn mặt dưới panel hướng về mặt đế để đặt ống.");
                    }
                }
                var axes = result.Axes;
                if (settings.AlignToBase)
                {
                    axes = AlignTubesToBase(axes, settings.ShortCount, panel, datum);
                    VerifyAlignedTubes(modeler, panel, existing, ToAssembly, axes, settings.Radius, log);
                }
                return new KadaiTubeLayout(settings, axes);
            }
        }

        private TubeAxis[] AlignTubesToBase(TubeAxis[] axes, int shortCount, KadaiPanelSource panel, KadaiBaseDatum datum)
        {
            const double projectionTolerance = 1e-6;
            const double commonEndOverhang = .005;
            var height = Point3.Read(Unit(datum.HeightAxis));
            var baseFace = Resolve(datum.Source);
            var outer = (baseFace.GetLoops() as object[] ?? new object[0]).OfType<Loop2>().Single(loop => loop.IsOuter());
            double[] shared = null, opposite = null;
            double sharedScore = double.PositiveInfinity, oppositeScore = double.PositiveInfinity;
            Point3 IntoPanel(Vertex vertex) => Point3.Read(IntoPanelFrame((double[])vertex.GetPoint(),
                datum.Source.ComponentPlacement, panel.ComponentPlacement, true));

            foreach (var edge in (outer.GetEdges() as object[] ?? new object[0]).OfType<Edge>())
            {
                if (!(edge.GetCurve() is Curve curve) || !curve.IsLine() ||
                    !(edge.GetStartVertex() is Vertex start) || !(edge.GetEndVertex() is Vertex end)) continue;
                var anchor = IntoPanel(start);
                var side = IntoPanel(end) - anchor;
                if (side.Length <= projectionTolerance) continue;
                var along = side.Unit();
                var normal = height.Cross(along).Unit();
                var crossings = new double[axes.Length];
                var slopes = new double[axes.Length];
                bool coversAll = true;
                for (int i = 0; i < axes.Length; i++)
                {
                    var axis = axes[i];
                    double slope = normal.Dot(axis.Direction);
                    if (Math.Abs(slope) < 1e-6) { coversAll = false; break; }
                    double distance = normal.Dot(anchor - axis.A) / slope;
                    double onEdge = along.Dot(axis.A + axis.Direction * distance - anchor);
                    if (onEdge < -projectionTolerance || onEdge > side.Length + projectionTolerance)
                    { coversAll = false; break; }
                    crossings[i] = distance;
                    slopes[i] = Math.Abs(slope);
                }
                if (!coversAll) continue;

                if (crossings.Where((distance, index) => distance > axes[index].Length / 2).Count() == axes.Length)
                {
                    double score = crossings.Select((distance, index) => Math.Abs(distance - axes[index].Length)).Sum();
                    if (score < sharedScore)
                    {
                        sharedScore = score;
                        shared = crossings.Select((distance, index) => distance + commonEndOverhang / slopes[index]).ToArray();
                    }
                }
                else if (crossings.Where((distance, index) => distance < axes[index].Length / 2).Count() == axes.Length)
                {
                    double score = crossings.Sum(distance => Math.Abs(distance));
                    if (score < oppositeScore) { oppositeScore = score; opposite = crossings; }
                }
            }
            if (shared == null || opposite == null)
                throw new InvalidOperationException("Hai mép thẳng đối diện của mặt base phải cắt qua trục của cả hai nhóm ống.");

            var required = shared.Select((distance, index) => distance - opposite[index]).ToArray();
            var byLength = Enumerable.Range(0, axes.Length).OrderBy(index => required[index]).ToArray();
            // Use the longest span in each group so each member reaches the opposite base edge.
            return byLength.Take(shortCount).OrderBy(index => index).Select(index => Place(index, required[byLength[shortCount - 1]]))
                .Concat(byLength.Skip(shortCount).OrderBy(index => index).Select(index => Place(index, required[byLength[byLength.Length - 1]]))).ToArray();

            TubeAxis Place(int index, double length)
            {
                var axis = axes[index];
                var cap = axis.A + axis.Direction * shared[index];
                return new TubeAxis(cap, cap - axis.Direction * length);
            }
        }

        private static void VerifyAlignedTubes(Modeler modeler, KadaiPanelSource panel, ExternalBodyContext existing,
            Func<Point3, Point3> toAssembly, TubeAxis[] axes, double radius, Action<string> log)
        {
            var context = existing.Check(axes, radius, toAssembly, true, log, out _);
            if (context.CollidingAxisCount > 0 || context.InconclusiveCount > 0)
                throw new InvalidOperationException("Không xác nhận được khoảng hở giữa ống căn theo base và các chi tiết Assembly. " + context.Summary);

            var panelBodies = (((PartDoc)panel.PanelPart).GetBodies2((int)swBodyType_e.swSolidBody, false) as object[]
                ?? new object[0]).OfType<Body2>().ToArray();
            var envelopes = new List<Body2>();
            try
            {
                foreach (var axis in axes)
                {
                    var body = CreateTubeCylinder(modeler, axis, radius);
                    int index = envelopes.Count;
                    envelopes.Add(body);
                    object first = null, second = null, overlap = null;
                    if (panelBodies.Length > 0 && modeler.CheckInterference3(new[] { body }, panelBodies, 0, ref first, ref second, ref overlap))
                        throw new InvalidOperationException("Ống " + KadaiTubeLayout.Id(index) + " giao với panel sau khi căn theo base.");
                    if (index > 0 && modeler.CheckInterference3(new[] { body }, envelopes.Take(index).ToArray(), 0, ref first, ref second, ref overlap))
                        throw new InvalidOperationException("Ống " + KadaiTubeLayout.Id(index) + " giao với ống khác sau khi căn theo base. Giảm số ống hoặc đường kính.");
                }
            }
            finally { foreach (var body in envelopes) ReleaseOwned(body); }
        }

        private void PlanTubeSeats(KadaiTubeLayout tubes, List<KadaiProfile3D> ribs, Action<string> progress)
        {
            var modeler = (Modeler)app.GetModeler();
            var envelopes = new List<Body2>();
            var supported = new bool[tubes.Axes.Length];
            try
            {
                foreach (var axis in tubes.Axes)
                    envelopes.Add(CreateTubeCylinder(modeler, axis, tubes.Settings.Radius));
                for (int ribIndex = 0; ribIndex < ribs.Count; ribIndex++)
                {
                    var profile = ribs[ribIndex];
                    progress?.Invoke($"Đang kiểm tra rãnh đặt ống · gân {profile.RibId} ({ribIndex + 1}/{ribs.Count})…");
                    var seats = new List<KadaiTubeLayout.TubeSeat>();
                    tubes.Seats.Add(profile.RibId, seats);
                    var rib = CreatePreviewBody(profile);
                    try
                    {
                        for (int i = 0; i < tubes.Axes.Length; i++)
                        {
                            if (!Interferes(modeler, rib, envelopes[i])) continue;
                            if (!profile.HasPanelContact)
                                throw new InvalidOperationException("Ống chạm gân cố định " + profile.RibId + ". Hạ chiều cao gân cố định hoặc đổi phương đỡ.");
                            var seat = MakeTubeSeat(tubes, profile, i);
                            seats.Add(seat);
                            supported[i] = true;
                        }
                        if (seats.Count > 0)
                        {
                            var cut = CutTubePreview(rib, profile, tubes, seats);
                            rib = cut;
                        }
                        // Cutting only removes material. Retest the tubes that hit the original blank.
                        foreach (var seat in seats)
                            if (Interferes(modeler, rib, envelopes[seat.TubeIndex]))
                                throw new InvalidOperationException("Preview còn giao thể tích giữa ống và gân " + profile.RibId + ".");
                    }
                    finally { ReleaseOwned(rib); }
                }
                int unsupported = Array.IndexOf(supported, false);
                if (unsupported >= 0)
                    throw new InvalidOperationException("Ống " + KadaiTubeLayout.Id(unsupported) + " chưa gặp gân đỡ. Kiểm tra phương, số gân và khoảng chừa.");
            }
            finally { foreach (var envelope in envelopes) ReleaseOwned(envelope); }
        }

        private static KadaiTubeLayout.TubeSeat MakeTubeSeat(KadaiTubeLayout tubes, KadaiProfile3D profile, int index)
        {
            var axis = tubes.Axes[index];
            var along = Point3.Read(profile.AlongDirection);
            var normal = along.Cross(Point3.Read(profile.HeightDirection));
            // The native front plane is the +normal face. Base Flange extrudes toward -normal.
            var faceOrigin = Point3.Read(profile.PointsWorldMeters[0]) + normal * (profile.ThicknessMeters / 2);
            double alignment = normal.Dot(axis.Direction);
            if (Math.Abs(alignment) < .1)
                throw new InvalidOperationException("Ống gần song song với " + profile.RibId + ". Chọn phương gân đỡ cắt ngang ống.");
            double distance = (faceOrigin - axis.A).Dot(normal) / alignment;
            double inPlane = Math.Sqrt(Math.Max(0, 1 - alignment * alignment));
            // Cover the oblique section through the whole thickness of a Normal Cut.
            double radialOffset = tubes.Settings.SeatClearance + profile.ThicknessMeters * inPlane + .00001;
            double radius = tubes.Settings.Radius + radialOffset;
            double extent = radius * inPlane / Math.Abs(alignment) + .00001;
            if (distance < extent || distance > axis.Length - extent)
                throw new InvalidOperationException("Mép gân " + profile.RibId + " quá gần đầu " + KadaiTubeLayout.Id(index) + ". Chỉnh khoảng chừa.");
            var projected = axis.Direction - normal * alignment;
            return new KadaiTubeLayout.TubeSeat(index, radialOffset, radius, axis.A + axis.Direction * distance,
                normal, projected.Length > 1e-8 ? projected.Unit() : along);
        }

        private static Body2 CreateTubeCylinder(Modeler modeler, TubeAxis axis, double radius)
        {
            return modeler.CreateBodyFromCyl(axis.A.Array().Concat(axis.Direction.Array())
                .Concat(new[] { radius, axis.Length }).ToArray()) as Body2
                ?? throw new InvalidOperationException("Không dựng được body trụ ống.");
        }

        private static bool Interferes(Modeler modeler, Body2 first, Body2 second)
        {
            object a = null, b = null, common = null;
            return modeler.CheckInterference3(new[] { first }, new[] { second }, 0, ref a, ref b, ref common);
        }

        private Body2 CutTubePreview(Body2 rib, KadaiProfile3D profile, KadaiTubeLayout tubes,
            List<KadaiTubeLayout.TubeSeat> seats)
        {
            var modeler = (Modeler)app.GetModeler();
            var math = (MathUtility)app.GetMathUtility();
            // Keep the input valid on failure. The caller owns the final result.
            var current = rib;
            try
            {
                foreach (var seat in seats)
                {
                    Curve ellipse = null;
                    Surface plane = null;
                    Body2 sheet = null, punch = null;
                    MathVector direction = null;
                    try
                    {
                        const double overrun = .00005;
                        var n = seat.Normal;
                        var major = seat.MajorDirection;
                        var minor = n.Cross(major);
                        var center = (seat.Center + n * overrun).Array();
                        double cosine = Math.Abs(tubes.Axes[seat.TubeIndex].Direction.Dot(n));
                        ellipse = modeler.CreateEllipse(center, seat.Radius / cosine, seat.Radius, major.Array(), minor.Array()) as Curve;
                        plane = modeler.CreatePlanarSurface2(center, n.Array(), major.Array()) as Surface;
                        if (ellipse == null || plane == null) throw new InvalidOperationException("Không dựng được tiết diện ống.");
                        sheet = plane.CreateTrimmedSheet5(new[] { ellipse }, true, 1e-7) as Body2;
                        direction = math.CreateVector((n * -1).Array()) as MathVector;
                        punch = sheet == null ? null : modeler.CreateExtrudedBody(sheet, direction, profile.ThicknessMeters + 2 * overrun);
                        if (punch == null) throw new InvalidOperationException("Không dựng được body cắt gân.");
                        var cut = SubtractBody(current, punch, "Không tạo được vết cắt Preview trên " + profile.RibId + ".");
                        if (!ReferenceEquals(current, rib)) ReleaseOwned(current);
                        current = cut;
                    }
                    finally
                    {
                        ReleaseOwned(punch);
                        ReleaseOwned(direction);
                        ReleaseOwned(sheet);
                        ReleaseOwned(plane);
                        ReleaseOwned(ellipse);
                    }
                }
            }
            catch
            {
                if (!ReferenceEquals(current, rib)) ReleaseOwned(current);
                throw;
            }
            if (!ReferenceEquals(current, rib)) ReleaseOwned(rib);
            return current;
        }

        private static Body2 SubtractBody(Body2 body, Body2 tool, string errorMessage)
        {
            var result = (body.Operations2((int)swBodyOperationType_e.SWBODYCUT, tool, out int error)
                as object[] ?? new object[0]).OfType<Body2>().ToArray();
            if (error == 0 && result.Length == 1) return result[0];
            foreach (var item in result) ReleaseOwned(item);
            throw new InvalidOperationException(errorMessage);
        }

        private Body2 CreateTubePreview(Modeler modeler, KadaiTubeLayout tubes, int index)
        {
            var axis = tubes.Axes[index];
            var outer = CreateTubeCylinder(modeler, axis, tubes.Settings.Radius);
            Body2 inner = null;
            try
            {
                const double overrun = .001;
                var bore = new TubeAxis(axis.A - axis.Direction * overrun, axis.B + axis.Direction * overrun);
                inner = CreateTubeCylinder(modeler, bore, tubes.Settings.Radius - tubes.Settings.Wall);
                return SubtractBody(outer, inner, "Không dựng được ống rỗng Preview " + KadaiTubeLayout.Id(index) + ".");
            }
            finally
            {
                ReleaseOwned(inner);
                ReleaseOwned(outer);
            }
        }
    }
}
