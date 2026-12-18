using System;
using System.Collections.Generic;
using System.Linq;
using ADDIN.Commands.CircleFaceTubeLayout;

namespace ADDIN.Commands.Kadai
{
    // Cut rectangles in the rib sketch frame, in meters.
    internal sealed class KadaiJointCut
    {
        internal string SlotId, MatingRibId;
        internal double Left, Right, Bottom, Top, FootReliefLeft, FootReliefRight, FootReliefHeight;
    }

    internal static class KadaiJointGeometry
    {
        private const double SketchOverrun = .001;
        private const double GeometryTolerance = .0000001;

        internal static Dictionary<string, List<KadaiJointCut>> Build(
            KadaiPlan plan, IList<KadaiProfile3D> profiles, double seamMm, double depthClearanceMm)
        {
            if (plan.Settings.Braces == null && (!Finite(seamMm) || seamMm <= 0 || !Finite(depthClearanceMm) || depthClearanceMm <= 0))
                throw new ArgumentException("Cao độ ghép tính từ đáy và độ hở theo chiều cao phải lớn hơn 0.");
            var ribs = plan.LongRibs.Concat(plan.CrossRibs).ToDictionary(rib => rib.Id);
            var byId = profiles.ToDictionary(profile => profile.RibId);
            if (byId.Count != ribs.Count || ribs.Keys.Any(id => !byId.ContainsKey(id)))
                throw new InvalidOperationException("Bộ contour thiếu hoặc thừa thanh.");

            if (plan.Settings.Braces != null)
            {
                CheckBraceClearance(profiles);
                return profiles.ToDictionary(p => p.RibId, p => new List<KadaiJointCut>());
            }
            double seam = seamMm * .001;
            double clearance = depthClearanceMm * .001;
            bool guided = plan.Settings.GuideStations != null;
            if (guided)
            {
                var slots = GuideSlots(plan, byId);
                plan.CandidateSlots.Clear();
                plan.CandidateSlots.AddRange(slots);
            }
            var specifications = plan.CandidateSlots.Where(slot => guided || !plan.Settings.PanelRibDirection.HasValue ||
                HasCrossing(byId[slot.OwnerRibId], byId[slot.CrossingRibId])).ToLookup(slot => slot.OwnerRibId);
            var result = new Dictionary<string, List<KadaiJointCut>>();
            foreach (var profile in profiles)
            {
                var rib = ribs[profile.RibId];
                bool isLong = rib.Direction == KadaiRibDirection.Longitudinal;
                var settings = plan.Settings;
                bool opensAtBottom = settings.OpensAtBottom(rib.Direction);
                double expected = (isLong ? settings.LongThicknessMm : settings.CrossThicknessMm) * .001;
                if (profile.Direction != rib.Direction || !Finite(profile.ThicknessMeters)
                    || Math.Abs(profile.ThicknessMeters - expected) > GeometryTolerance)
                    throw new InvalidOperationException(rib.Id + ": sai phương hoặc chiều dày contour.");

                var points = LocalPoints(profile, settings.BottomMm);
                int h = settings.HeightAxis;
                int u = h == 0 ? 1 : 0, v = h == 2 ? 1 : 2;
                int across = isLong ? u : v;
                double station = ((isLong ? settings.OriginUmm : settings.OriginVmm) + rib.CoordinateMm) * .001;
                bool onPlane = rib.Guide == null
                    ? IsUnit(profile.AlongDirection, isLong ? v : u) && IsUnit(profile.ExtrusionDirection, across) &&
                        profile.PointsWorldMeters.All(p => Math.Abs(p[across] - station) <= GeometryTolerance)
                    : profile.FollowsGuide && Math.Abs(Dot(profile.AlongDirection, rib.Guide.Along)) > 1 - 1e-9 &&
                        Dot(profile.ExtrusionDirection, rib.Guide.Normal) > 1 - 1e-9 &&
                        profile.PointsWorldMeters.All(p => Math.Abs(Dot(p, rib.Guide.Normal) -
                            Dot(rib.Guide.Point, rib.Guide.Normal)) <= GeometryTolerance);
                if (!IsUnit(profile.HeightDirection, h, settings.HeightSign) || !onPlane)
                    throw new InvalidOperationException(rib.Id + ": contour lệch mặt phẳng định vị thanh.");
                int contourCount = points.Length - 2;
                double end = points[contourCount - 1][0];
                if (profile.ConnectedPanelSection && !opensAtBottom)
                    throw new InvalidOperationException(rib.Id + ": biên ghép nhiều mặt cần dùng rãnh mở từ đáy.");
                for (int i = 0; i < contourCount; i++)
                    if (points[i][1] <= 0 || (!profile.ConnectedPanelSection &&
                        i > 0 && points[i][0] <= points[i - 1][0] + GeometryTolerance))
                        throw new InvalidOperationException(rib.Id + ": biên gân bị lỗi hoặc chạm mặt đế.");
                if (Math.Abs(points[contourCount][0] - end) > GeometryTolerance
                    || Math.Abs(points[contourCount + 1][0]) > GeometryTolerance
                    || Math.Abs(points[contourCount][1]) > GeometryTolerance
                    || Math.Abs(points[contourCount + 1][1]) > GeometryTolerance)
                    throw new InvalidOperationException(rib.Id + ": đáy contour lệch datum.");

                double origin = Dot(profile.PointsWorldMeters[0], profile.AlongDirection);
                double alongDatum = (isLong ? settings.OriginVmm : settings.OriginUmm) * .001;
                double minWeb = expected; // Screening bound, independent of manufacturing approval.
                double previousRight = 0;
                var cuts = new List<KadaiJointCut>();
                foreach (var slot in specifications[rib.Id].OrderBy(slot => slot.CenterAlongRibMm))
                {
                    var mate = byId[slot.CrossingRibId];
                    if (mate.Direction == profile.Direction || !Finite(slot.WidthMm) || !Finite(slot.CenterAlongRibMm)
                        || slot.WidthMm * .001 <= mate.ThicknessMeters + GeometryTolerance)
                        throw new InvalidOperationException(slot.Id + ": rãnh cần độ hở dương với thanh đối ứng.");
                    double center = slot.LocalCenterMeters ?? (alongDatum + slot.CenterAlongRibMm * .001 - origin);
                    double halfWidth = slot.WidthMm * .0005;
                    double left = center - halfWidth, right = center + halfWidth;
                    if (left - previousRight < minWeb || end - right < minWeb)
                        throw new InvalidOperationException("Rãnh " + rib.Id + " / " + mate.RibId
                            + " quá sát đầu thanh hoặc rãnh kế bên. Đổi khoảng chừa hoặc số thanh.");

                    var heights = profile.ConnectedPanelSection
                        ? SectionHeights(points, contourCount, left, right).ToArray()
                        : points.Take(contourCount).Where(p => p[0] > left && p[0] < right)
                            .Select(p => p[1]).Concat(new[] { HeightAt(points, contourCount, left),
                                HeightAt(points, contourCount, right) }).ToArray();
                    if (heights.Length == 0 || seam - clearance < minWeb || heights.Min() - seam < minWeb)
                        throw new InvalidOperationException(slot.Id + ": thiếu vật liệu quanh mặt ghép hoặc độ hở sâu quá lớn.");

                    var cut = new KadaiJointCut { SlotId = slot.Id, MatingRibId = slot.CrossingRibId,
                        Left = left, Right = right, Bottom = opensAtBottom ? -SketchOverrun : seam - clearance,
                        Top = opensAtBottom ? seam : heights.Max() + SketchOverrun,
                        FootReliefLeft = left, FootReliefRight = right };
                    if (opensAtBottom && mate.FootWidth > 0)
                    {
                        var footDirection = Point3.Read(mate.AlongDirection).Cross(Point3.Read(mate.HeightDirection));
                        double sign = footDirection.Dot(Point3.Read(profile.AlongDirection)) * (mate.ReverseFoot ? -1 : 1);
                        double relief = mate.FootWidth / Math.Abs(sign);
                        if (sign > 0) cut.FootReliefRight = right + relief;
                        else cut.FootReliefLeft = left - relief;
                        if (cut.FootReliefLeft - previousRight < minWeb || end - cut.FootReliefRight < minWeb)
                            throw new InvalidOperationException("Cánh L tại " + slot.Id + " sát đầu hoặc rãnh kế bên. Giảm rộng cánh hoặc đổi khoảng chừa.");
                        cut.FootReliefHeight = mate.ThicknessMeters + .0001;
                    }
                    cuts.Add(cut);
                    previousRight = cut.FootReliefRight;
                }
                int expectedCuts = settings.PanelRibDirection.HasValue ? specifications[rib.Id].Count()
                    : (isLong ? plan.CrossRibs.Count : plan.LongRibs.Count);
                if (cuts.Count != expectedCuts || cuts.Select(cut => cut.MatingRibId).Distinct().Count() != expectedCuts)
                    throw new InvalidOperationException(rib.Id + ": thiếu hoặc trùng rãnh ghép.");
                result.Add(rib.Id, cuts);
            }
            return result;
        }

        // Test finite rectangles on the base. Intersections of infinite centerlines
        // outside either sheet are not joints, including the near-parallel case.
        private static bool Separated(KadaiProfile3D a, KadaiProfile3D b, double[] axis)
        {
            double a0 = Dot(a.PointsWorldMeters.Last(), axis);
            double a1 = Dot(a.PointsWorldMeters[a.PointsWorldMeters.Count - 2], axis);
            double b0 = Dot(b.PointsWorldMeters.Last(), axis);
            double b1 = Dot(b.PointsWorldMeters[b.PointsWorldMeters.Count - 2], axis);
            double pad = (a.ThicknessMeters * Math.Abs(Dot(a.ExtrusionDirection, axis)) +
                b.ThicknessMeters * Math.Abs(Dot(b.ExtrusionDirection, axis))) / 2;
            return Math.Max(a0, a1) + pad <= Math.Min(b0, b1) + GeometryTolerance ||
                Math.Max(b0, b1) + pad <= Math.Min(a0, a1) + GeometryTolerance;
        }

        internal static void CheckBraceClearance(IList<KadaiProfile3D> profiles)
        {
            for (int i = 0; i < profiles.Count; i++)
            for (int j = 0; j < i; j++)
            {
                var a = profiles[i]; var b = profiles[j];
                if (!Separated(a,b,a.AlongDirection) && !Separated(a,b,a.ExtrusionDirection) &&
                    !Separated(a,b,b.AlongDirection) && !Separated(a,b,b.ExtrusionDirection))
                    throw new InvalidOperationException(a.RibId + " cấn " + b.RibId +
                        ". Giảm chiều dài gân hoặc tăng pitch.");
            }
        }

        private static List<KadaiSlotPlan> GuideSlots(KadaiPlan plan, Dictionary<string, KadaiProfile3D> profiles)
        {
            var slots = new List<KadaiSlotPlan>();
            var settings = plan.Settings;
            foreach (var l in plan.LongRibs)
            foreach (var c in plan.CrossRibs)
            {
                var a = profiles[l.Id];
                var b = profiles[c.Id];
                if (Separated(a,b,a.AlongDirection) || Separated(a,b,a.ExtrusionDirection) ||
                    Separated(a,b,b.AlongDirection) || Separated(a,b,b.ExtrusionDirection)) continue;
                double cosine = Math.Abs(Dot(a.AlongDirection, b.AlongDirection));
                string id = l.Id + "_" + c.Id;
                KadaiSlotPlan Make(KadaiProfile3D owner, KadaiProfile3D mate, double extra, string prefix)
                {
                    var n = mate.ExtrusionDirection;
                    double divisor = Dot(owner.AlongDirection, n);
                    if (Math.Abs(divisor) < 1e-8)
                        throw new InvalidOperationException(id + ": hai tấm song song chồng lên nhau. Đổi khoảng chừa hoặc hướng tấm.");
                    double center = (Dot(mate.PointsWorldMeters.Last(), n) - Dot(owner.PointsWorldMeters.Last(), n)) / divisor;
                    // Union over both faces of the owner for one normal-through cut.
                    double width = (mate.ThicknessMeters + owner.ThicknessMeters * cosine) / Math.Abs(divisor);
                    return new KadaiSlotPlan { Id = prefix + id, OwnerRibId = owner.RibId, CrossingRibId = mate.RibId,
                        CenterAlongRibMm = center * 1000, LocalCenterMeters = center, WidthMm = width * 1000 + extra,
                        MatingThicknessMm = mate.ThicknessMeters * 1000, TotalClearanceMm = extra };
                }
                slots.Add(Make(a, b, settings.LongSlotExtraMm, "LONG_"));
                slots.Add(Make(b, a, settings.CrossSlotExtraMm, "CROSS_"));
            }
            return slots;
        }

        private static bool HasCrossing(KadaiProfile3D a, KadaiProfile3D b)
        {
            double aStart = Dot(a.PointsWorldMeters[0], a.AlongDirection);
            double aEnd = Dot(a.PointsWorldMeters[a.PointsWorldMeters.Count - 2], a.AlongDirection);
            double atB = Dot(b.PointsWorldMeters[0], a.AlongDirection);
            double bStart = Dot(b.PointsWorldMeters[0], b.AlongDirection);
            double bEnd = Dot(b.PointsWorldMeters[b.PointsWorldMeters.Count - 2], b.AlongDirection);
            double atA = Dot(a.PointsWorldMeters[0], b.AlongDirection);
            if (atB >= aStart && atB <= aEnd && atA >= bStart && atA <= bEnd) return true;
            if (atB + b.ThicknessMeters / 2 > aStart + GeometryTolerance && atB - b.ThicknessMeters / 2 < aEnd - GeometryTolerance
                && atA + a.ThicknessMeters / 2 > bStart + GeometryTolerance && atA - a.ThicknessMeters / 2 < bEnd - GeometryTolerance)
                throw new InvalidOperationException(a.RibId + " / " + b.RibId
                    + " chạm sát đầu thanh, không đủ chỗ tạo rãnh. Đổi khoảng chừa.");
            return false;
        }

        internal static double[][] LocalPoints(KadaiProfile3D profile, double bottomMm)
        {
            if (!profile.Closed || profile.AlongDirection == null || profile.AlongDirection.Length != 3
                || profile.HeightDirection == null || profile.HeightDirection.Length != 3 || profile.PointsWorldMeters.Count < 4
                || profile.PointsWorldMeters.Any(p => p == null || p.Length != 3 || p.Any(v => !Finite(v))))
                throw new InvalidOperationException(profile.RibId + ": contour chưa khép kín hoặc tọa độ không hợp lệ.");
            double origin = Dot(profile.PointsWorldMeters[0], profile.AlongDirection);
            return profile.PointsWorldMeters.Select(p => new[] {
                Dot(p, profile.AlongDirection) - origin, Dot(p, profile.HeightDirection) - bottomMm * .001 }).ToArray();
        }

        internal static Dictionary<string, string> SharedParts(IList<KadaiProfile3D> profiles,
            Dictionary<string, List<KadaiJointCut>> cuts, double bottomMm, Func<string, KadaiUraSide> uraSide)
        {
            var groups = new Dictionary<string, string>(StringComparer.Ordinal);
            var candidates = new List<(KadaiProfile3D Rib, double[][] Points, int Ura)>();
            bool Equal(double a, double b) => Math.Abs(a - b) <= GeometryTolerance;
            double[] Slot(KadaiJointCut c) => new[] { c.Left, c.Right, c.Bottom, c.Top,
                c.FootReliefLeft, c.FootReliefRight, c.FootReliefHeight };
            bool SameHole(KadaiOrientationHole a, KadaiOrientationHole b) => a == null || b == null ? a == b
                : Equal(a.X, b.X) && Equal(a.Y, b.Y) && Equal(a.Diameter, b.Diameter);

            foreach (var rib in profiles.OrderBy(p => p.RibId, StringComparer.Ordinal))
            {
                groups[rib.RibId] = rib.RibId;
                // Only dimension-driven contours have an exact manufacturing profile independent of the panel instance.
                if (rib.HasPanelContact || rib.PointsWorldMeters.Count != 4 || uraSide(rib.RibId) == KadaiUraSide.Unset) continue;
                int normal = (int)uraSide(rib.RibId) * Math.Sign(Point3.Read(rib.AlongDirection)
                    .Cross(Point3.Read(rib.HeightDirection)).Dot(Point3.Read(rib.ExtrusionDirection)));
                var points = LocalPoints(rib, bottomMm);
                var slots = cuts[rib.RibId];
                var match = candidates.FirstOrDefault(candidate =>
                    candidate.Ura == normal && Equal(candidate.Rib.ThicknessMeters, rib.ThicknessMeters) &&
                    Equal(candidate.Rib.FootWidth, rib.FootWidth) && (rib.FootWidth == 0 || rib.ReverseFoot == candidate.Rib.ReverseFoot) &&
                    SameHole(candidate.Rib.OrientationHole, rib.OrientationHole) &&
                    candidate.Points.Zip(points, (a, b) => a.Zip(b, Equal).All(ok => ok)).All(ok => ok) &&
                    cuts[candidate.Rib.RibId].Count == slots.Count && cuts[candidate.Rib.RibId].Zip(slots,
                        (a, b) => Slot(a).Zip(Slot(b), Equal).All(ok => ok)).All(ok => ok));
                if (match.Rib == null) candidates.Add((rib, points, normal));
                else groups[rib.RibId] = match.Rib.RibId;
            }
            return groups;
        }

        internal static List<KadaiProfile3D> NotchedProfiles(KadaiPlan plan, IList<KadaiProfile3D> blanks,
            Dictionary<string, List<KadaiJointCut>> joints)
        {
            double bottom = plan.Settings.BottomMm;
            var result = new List<KadaiProfile3D>(blanks.Count);
            foreach (var blank in blanks)
            {
                var points = LocalPoints(blank, bottom);
                int contourCount = points.Length - 2;
                var perimeter = new List<double[]>();
                if (plan.Settings.OpensAtBottom(blank.Direction))
                {
                    perimeter.AddRange(points.Take(contourCount + 1));
                    foreach (var cut in joints[blank.RibId].AsEnumerable().Reverse())
                    {
                        perimeter.Add(new[] { cut.FootReliefRight, 0d });
                        if (cut.FootReliefRight > cut.Right)
                        {
                            perimeter.Add(new[] { cut.FootReliefRight, cut.FootReliefHeight });
                            perimeter.Add(new[] { cut.Right, cut.FootReliefHeight });
                        }
                        perimeter.Add(new[] { cut.Right, cut.Top });
                        perimeter.Add(new[] { cut.Left, cut.Top });
                        if (cut.FootReliefLeft < cut.Left)
                        {
                            perimeter.Add(new[] { cut.Left, cut.FootReliefHeight });
                            perimeter.Add(new[] { cut.FootReliefLeft, cut.FootReliefHeight });
                        }
                        perimeter.Add(new[] { cut.FootReliefLeft, 0d });
                    }
                    perimeter.Add(points[contourCount + 1]);
                }
                else
                {
                    int next = 0;
                    foreach (var cut in joints[blank.RibId])
                    {
                        // Ignore a sample coincident with a shoulder to avoid short kernel edges.
                        while (next < contourCount && points[next][0] < cut.Left - GeometryTolerance)
                            perimeter.Add(points[next++]);
                        perimeter.Add(new[] { cut.Left, HeightAt(points, contourCount, cut.Left) });
                        perimeter.Add(new[] { cut.Left, cut.Bottom });
                        perimeter.Add(new[] { cut.Right, cut.Bottom });
                        perimeter.Add(new[] { cut.Right, HeightAt(points, contourCount, cut.Right) });
                        while (next < contourCount && points[next][0] <= cut.Right + GeometryTolerance)
                            next++;
                    }
                    perimeter.AddRange(points.Skip(next));
                }

                var notched = new KadaiProfile3D { RibId = blank.RibId, Direction = blank.Direction,
                    Closed = true, ThicknessMeters = blank.ThicknessMeters, AlongDirection = blank.AlongDirection,
                    HeightDirection = blank.HeightDirection, ExtrusionDirection = blank.ExtrusionDirection,
                    HasPanelContact = blank.HasPanelContact, FollowsGuide = blank.FollowsGuide, ValidationMessage = blank.ValidationMessage,
                    FootWidth = blank.FootWidth, ReverseFoot = blank.ReverseFoot, PanelVNotches = blank.PanelVNotches };
                if (plan.Settings.OrientationHole != null && (plan.Settings.Braces == null || blank.Direction == plan.Settings.PanelRibDirection))
                {
                    blank.OrientationHole = PlaceOrientationHole(plan.Settings.OrientationHole, blank, perimeter,
                        points[contourCount][0]);
                    notched.OrientationHole = blank.OrientationHole;
                }
                var origin = blank.PointsWorldMeters[blank.PointsWorldMeters.Count - 1];
                foreach (var point in perimeter)
                    notched.PointsWorldMeters.Add(Enumerable.Range(0, 3).Select(axis => origin[axis]
                        + point[0] * blank.AlongDirection[axis] + point[1] * blank.HeightDirection[axis]).ToArray());
                result.Add(notched);
            }
            return result;
        }

        private static KadaiOrientationHole PlaceOrientationHole(KadaiOrientationHoleSettings options,
            KadaiProfile3D rib, List<double[]> perimeter, double length)
        {
            double diameter = options.DiameterMm * .001;
            double endDistance = options.FromEndMm * .001;
            double y = options.FromBaseMm * .001;
            if (!Finite(diameter) || !Finite(endDistance) || !Finite(y) || diameter <= 0 || endDistance <= 0 || y <= 0)
                throw new InvalidOperationException("Nhập đường kính và hai khoảng cách tâm lỗ lớn hơn 0.");
            bool atFinish = rib.Direction == KadaiRibDirection.Longitudinal
                ? options.LongitudinalAtFinish : options.TransverseAtFinish;
            double x = atFinish ? length - endDistance : endDistance;
            bool inside = false;
            double limit = diameter * .5 + rib.ThicknessMeters;
            for (int i = 0; i < perimeter.Count; i++)
            {
                var a = perimeter[i];
                var b = perimeter[(i + 1) % perimeter.Count];
                double dx = b[0] - a[0], dy = b[1] - a[1];
                double norm = dx * dx + dy * dy;
                if (norm < 1e-16) continue;
                if ((a[1] > y) != (b[1] > y) && x < a[0] + dx * (y - a[1]) / dy) inside = !inside;
                double t = Math.Max(0, Math.Min(1, ((x - a[0]) * dx + (y - a[1]) * dy) / norm));
                double ex = x - a[0] - t * dx, ey = y - a[1] - t * dy;
                if (ex * ex + ey * ey < limit * limit)
                    throw OrientationHoleOutside(rib.RibId);
            }
            if (!inside) throw OrientationHoleOutside(rib.RibId);
            return new KadaiOrientationHole(x, y, diameter, atFinish ? length : 0);
        }

        private static InvalidOperationException OrientationHoleOutside(string ribId) =>
            new InvalidOperationException(ribId + ": lỗ định hướng quá sát mép hoặc rãnh. Chỉnh đường kính hoặc vị trí lỗ.");

        private static IEnumerable<double> SectionHeights(double[][] points, int count, double left, double right)
        {
            // A bottom-opening slot must remain below every branch of a folded profile across its full width.
            for (int i = 1; i < count; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                double from = Math.Max(left, Math.Min(a[0], b[0]));
                double to = Math.Min(right, Math.Max(a[0], b[0]));
                if (to < from) continue;
                double width = b[0] - a[0];
                if (Math.Abs(width) <= GeometryTolerance)
                {
                    yield return a[1];
                    yield return b[1];
                }
                else
                {
                    double slope = (b[1] - a[1]) / width;
                    yield return a[1] + (from - a[0]) * slope;
                    yield return a[1] + (to - a[0]) * slope;
                }
            }
        }

        private static double HeightAt(double[][] points, int count, double coordinate)
        {
            for (int i = 1; i < count; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                if (coordinate > b[0]) continue;
                return a[1] + (b[1] - a[1]) * (coordinate - a[0]) / (b[0] - a[0]);
            }
            throw new InvalidOperationException("Vị trí rãnh nằm ngoài contour.");
        }

        private static double Dot(double[] a, double[] b)
        {
            return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        }

        private static bool IsUnit(double[] direction, int axis, int sign = 1)
        {
            return direction != null && direction.Length == 3
                && direction.Where((value, index) => value != (index == axis ? sign : 0d)).Count() == 0;
        }

        private static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }
    }
}
