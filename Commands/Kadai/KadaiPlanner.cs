// KADAI P0 - geometry-independent layout planner; units: millimeters.
// This planner DOES NOT read SolidWorks geometry or manufacture any cuts.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ADDIN.Commands.Kadai
{
    internal enum KadaiRibDirection { Longitudinal, Transverse }

    // Distance is measured along the 3D guide. The normal lies in the base plane.
    internal sealed class KadaiPathStation
    {
        internal readonly double DistanceMm;
        internal readonly double[] Point, Normal, Along;

        internal KadaiPathStation(double distanceMm, double[] point, double[] tangent, int height, KadaiRibDirection direction)
        {
            DistanceMm = distanceMm;
            Point = point;
            int u = height == 0 ? 1 : 0, v = height == 2 ? 1 : 2;
            int across = direction == KadaiRibDirection.Longitudinal ? u : v;
            int along = across == u ? v : u;
            double length = Math.Sqrt(tangent[u] * tangent[u] + tangent[v] * tangent[v]);
            if (!(length > 1e-8 * Math.Sqrt(tangent.Sum(x => x * x))))
                throw new InvalidOperationException($"Đường dẫn thẳng đứng tại {distanceMm:0.###} mm. Đổi đoạn dẫn hoặc khoảng chừa.");
            Normal = new double[3];
            Normal[u] = tangent[u] / length;
            Normal[v] = tangent[v] / length;
            Along = new double[3];
            Along[along] = Normal[across];
            Along[across] = -Normal[along];
        }
    }

    internal sealed class KadaiOrientationHoleSettings
    {
        internal readonly double DiameterMm, FromEndMm, FromBaseMm;
        internal readonly bool LongitudinalAtFinish, TransverseAtFinish;

        internal KadaiOrientationHoleSettings(double diameterMm, double fromEndMm, double fromBaseMm,
            bool longitudinalAtFinish, bool transverseAtFinish)
        {
            DiameterMm = diameterMm;
            FromEndMm = fromEndMm;
            FromBaseMm = fromBaseMm;
            LongitudinalAtFinish = longitudinalAtFinish;
            TransverseAtFinish = transverseAtFinish;
        }
    }

    // Offsets locate the centre of each short stiffener from the chosen end of its web.
    internal sealed class KadaiBraceSettings
    {
        internal double LengthMm, OffsetMm, HeightMm, LastHeightMm;
        internal double SecondOffsetMm, SecondHeightMm, LastSecondHeightMm;
        internal bool Second, FlipEdge;

        internal void Validate(double thickness)
        {
            void Check(double value, string label)
            {
                if (!(value > 0) || double.IsInfinity(value))
                    throw new ArgumentException(label + " phải lớn hơn 0.");
            }
            Check(LengthMm, "Chiều dài gân");
            Check(OffsetMm, "Khoảng cách tâm gân 1");
            Check(HeightMm, "Chiều cao gân 1");
            Check(LastHeightMm, "Chiều cao gân 1 ở cuối");
            if (!Second) return;
            Check(SecondOffsetMm, "Khoảng cách tâm gân 2");
            Check(SecondHeightMm, "Chiều cao gân 2");
            Check(LastSecondHeightMm, "Chiều cao gân 2 ở cuối");
            if (Math.Abs(OffsetMm - SecondOffsetMm) <= thickness)
                throw new ArgumentException("Hai gân chồng hoặc chạm nhau. Tăng khoảng cách giữa hai tâm gân.");
        }
    }

    internal sealed class KadaiRequest
    {
        public string Preset = "KDA1";
        public double LengthXmm = 2250;
        public double LengthZmm = 1450;
        public int LongRibCount = 7;
        public int CrossRibCount = 4;
        public double LongEndMarginMm = 50;
        public double CrossEndMarginMm = 150.9;
        public double? StartClearanceMm;
        public double? EndClearanceMm;
        public KadaiRibDirection? PanelRibDirection;
        internal (double First, double Last)? PanelStationRangeMm; // absolute stations in the layout frame
        internal KadaiPathStation[] GuideStations;
        internal KadaiBraceSettings Braces;
        public double FixedHeightMm = 170;
        public double? JointHeightMm;
        internal KadaiOrientationHoleSettings OrientationHole;
        internal bool PanelVNotch;
        internal KadaiTubeSettings Tubes;
        internal double LongFootWidthMm, CrossFootWidthMm;
        internal bool ReverseLongFoot, ReverseCrossFoot;
        internal double FootWidth(KadaiRibDirection direction) =>
            .001 * (direction == KadaiRibDirection.Longitudinal ? LongFootWidthMm : CrossFootWidthMm);
        internal bool ReverseFoot(KadaiRibDirection direction) =>
            direction == KadaiRibDirection.Longitudinal ? ReverseLongFoot : ReverseCrossFoot;
        public bool OpensAtBottom(KadaiRibDirection direction)
        {
            return direction == (PanelRibDirection ?? KadaiRibDirection.Longitudinal);
        }
        public double LongThicknessMm = 1.6;
        public double CrossThicknessMm = 1.6;
        public double LongSlotExtraMm = 0.2; // TOTAL extra width in notch on long rib
        public double CrossSlotExtraMm = 0.2; // TOTAL extra width in notch on cross rib
        public double GapToPanelMm = 0;
        public int HeightAxis = 1; // 0=X, 1=Y, 2=Z; U/V are the other two axes
        public int HeightSign = 1;
        public double OriginUmm = 0;
        public double OriginVmm = 0;
        public double BottomMm = 0; // coordinate projected onto the signed height axis
        public double PreviewChordToleranceMm = 0.05;
        internal KadaiRequest Snapshot() { return (KadaiRequest)MemberwiseClone(); }

        public static KadaiRequest ForPreset(string name)
        {
            if (string.Equals(name, "KF3", StringComparison.OrdinalIgnoreCase))
                return new KadaiRequest
                {
                    Preset = "KF3", LengthXmm = 780, LengthZmm = 200,
                    LongRibCount = 5, CrossRibCount = 2,
                    LongEndMarginMm = 0, CrossEndMarginMm = 25.8,
                    LongThicknessMm = 1.6, CrossThicknessMm = 1.6,
                    LongSlotExtraMm = 0.2, CrossSlotExtraMm = 0,
                    GapToPanelMm = 0
                };
            return new KadaiRequest();
        }
    }

    internal sealed class KadaiRibPosition
    {
        public string Id;
        public string StationKey;
        public KadaiRibDirection Direction;
        public double CoordinateMm;
        public double NormalizedPosition;
        internal KadaiPathStation Guide;
        internal KadaiRibPosition BraceOwner;
        internal double BraceOffsetMm, BraceHeightMm;
        internal bool ReverseBrace;
    }

    internal sealed class KadaiSlotPlan
    {
        public string Id;
        public string OwnerRibId;
        public string CrossingRibId;
        public double CenterAlongRibMm;
        public double WidthMm;
        public double MatingThicknessMm;
        public double TotalClearanceMm;
        internal double? LocalCenterMeters;
        // Shape, depth and entry direction MUST be resolved from real 3D joint.
    }

    internal sealed class KadaiPlan
    {
        public KadaiRequest Settings;
        public readonly List<KadaiRibPosition> LongRibs = new List<KadaiRibPosition>();
        public readonly List<KadaiRibPosition> CrossRibs = new List<KadaiRibPosition>();
        public readonly List<KadaiSlotPlan> CandidateSlots = new List<KadaiSlotPlan>();
        public readonly List<string> Warnings = new List<string>();
        public int CrossingCount { get { return Settings.Braces == null ? checked(LongRibs.Count * CrossRibs.Count) : 0; } }
    }

    internal static class KadaiPlanner
    {
        public static KadaiPlan Build(KadaiRequest settings)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            settings = settings.Snapshot();
            Positive(settings.LengthXmm, "LengthXmm");
            Positive(settings.LengthZmm, "LengthZmm");
            Positive(settings.LongThicknessMm, "LongThicknessMm");
            Positive(settings.CrossThicknessMm, "CrossThicknessMm");
            Nonnegative(settings.LongEndMarginMm, "LongEndMarginMm");
            Nonnegative(settings.CrossEndMarginMm, "CrossEndMarginMm");
            Nonnegative(settings.LongSlotExtraMm, "LongSlotExtraMm");
            Nonnegative(settings.CrossSlotExtraMm, "CrossSlotExtraMm");
            Nonnegative(settings.GapToPanelMm, "GapToPanelMm");
            Positive(settings.PreviewChordToleranceMm, "PreviewChordToleranceMm");
            if (settings.HeightAxis < 0 || settings.HeightAxis > 2)
                throw new ArgumentOutOfRangeException("HeightAxis");
            if (settings.HeightSign != 1 && settings.HeightSign != -1)
                throw new ArgumentOutOfRangeException("HeightSign");
            foreach (double coordinate in new[] { settings.OriginUmm, settings.OriginVmm, settings.BottomMm })
                if (double.IsNaN(coordinate) || double.IsInfinity(coordinate))
                    throw new ArgumentException("Datum coordinates must be finite.");
            if (settings.LongRibCount < 1 || settings.CrossRibCount < 1
                || settings.LongRibCount > 100 || settings.CrossRibCount > 100)
                throw new ArgumentOutOfRangeException("count", "Count must be 1..100.");
            if (settings.Braces == null && (long)settings.LongRibCount * settings.CrossRibCount > 2000)
                throw new InvalidOperationException("Maximum preview budget is 2000 crossings.");
            if (settings.StartClearanceMm.HasValue != settings.EndClearanceMm.HasValue)
                throw new ArgumentException("Nhập cả khoảng chừa đầu và khoảng chừa cuối.");
            double uStart = settings.StartClearanceMm ?? settings.LongEndMarginMm;
            double uEnd = settings.EndClearanceMm ?? settings.LongEndMarginMm;
            double vStart = settings.StartClearanceMm ?? settings.CrossEndMarginMm;
            double vEnd = settings.EndClearanceMm ?? settings.CrossEndMarginMm;
            var guide = settings.GuideStations;
            bool pathL = guide != null && settings.PanelRibDirection == KadaiRibDirection.Longitudinal;
            bool pathC = guide != null && settings.PanelRibDirection == KadaiRibDirection.Transverse;
            if (guide != null)
            {
                if (!settings.PanelRibDirection.HasValue || settings.PanelStationRangeMm.HasValue ||
                    guide.Length != (pathL ? settings.LongRibCount : settings.CrossRibCount))
                    throw new InvalidOperationException("Chọn lại đường dẫn và số tấm bám panel.");
                for (int i = 1; i < guide.Length; i++)
                    if (guide[i].DistanceMm <= guide[i - 1].DistanceMm)
                        throw new InvalidOperationException("Các vị trí trên đường dẫn phải cách nhau.");
            }
            if (settings.PanelStationRangeMm.HasValue)
            {
                if (!settings.PanelRibDirection.HasValue)
                    throw new InvalidOperationException("Chọn phương bám panel để chia theo 2 điểm.");
                var range = settings.PanelStationRangeMm.Value;
                if (settings.PanelRibDirection == KadaiRibDirection.Longitudinal)
                {
                    if (settings.LongRibCount < 2)
                        throw new InvalidOperationException("Cần ít nhất 2 tấm dọc để đặt mặt ngoài theo hai điểm.");
                    (uStart, uEnd) = PointClearances(settings.LengthXmm, settings.OriginUmm, range.First, range.Last, settings.LongThicknessMm);
                }
                else
                {
                    if (settings.CrossRibCount < 2)
                        throw new InvalidOperationException("Cần ít nhất 2 tấm ngang để đặt mặt ngoài theo hai điểm.");
                    (vStart, vEnd) = PointClearances(settings.LengthZmm, settings.OriginVmm, range.First, range.Last, settings.CrossThicknessMm);
                }
            }
            Nonnegative(uStart, "Khoảng chừa đầu");
            Nonnegative(uEnd, "Khoảng chừa cuối");
            Nonnegative(vStart, "Khoảng chừa đầu");
            Nonnegative(vEnd, "Khoảng chừa cuối");
            var braces = settings.Braces;
            if (braces != null)
            {
                if (guide == null || guide.Length < 2)
                    throw new ArgumentException("Gân độc lập cần ít nhất 2 tấm trên đường dẫn 3D.");
                if (settings.Tubes != null || settings.LongFootWidthMm > 0 || settings.CrossFootWidthMm > 0)
                    throw new ArgumentException("Tắt ống và cánh L để đặt gân độc lập sát mặt tấm.");
                braces.Validate(pathL ? settings.CrossThicknessMm : settings.LongThicknessMm);
            }
            if (braces == null && ((!pathL && uStart + uEnd >= settings.LengthXmm) || (!pathC && vStart + vEnd >= settings.LengthZmm)))
                throw new ArgumentException("Hai khoảng chừa chiếm hết chiều dài base. Giảm khoảng chừa đầu hoặc cuối.");

            var plan = new KadaiPlan { Settings = settings };
            var xs = pathL ? guide.Select(s => s.DistanceMm).ToList() : braces != null ? new List<double>() : EvenPositions(settings.LengthXmm, uStart, uEnd, settings.LongRibCount);
            var zs = pathC ? guide.Select(s => s.DistanceMm).ToList() : braces != null ? new List<double>() : EvenPositions(settings.LengthZmm, vStart, vEnd, settings.CrossRibCount);
            for (int i = 0; i < xs.Count; i++)
                plan.LongRibs.Add(new KadaiRibPosition
                {
                    Id = "L-" + (i + 1).ToString("D3", CultureInfo.InvariantCulture),
                    StationKey = pathL ? GuideKey(guide[i]) : StationKey("L", settings.HeightAxis, settings.OriginUmm + xs[i]),
                    Guide = pathL ? guide[i] : null,
                    Direction = KadaiRibDirection.Longitudinal, CoordinateMm = xs[i],
                    NormalizedPosition = pathL ? Fraction(i, guide.Length) : xs[i] / settings.LengthXmm
                });
            for (int i = 0; i < zs.Count; i++)
                plan.CrossRibs.Add(new KadaiRibPosition
                {
                    Id = "C-" + (i + 1).ToString("D3", CultureInfo.InvariantCulture),
                    StationKey = pathC ? GuideKey(guide[i]) : StationKey("C", settings.HeightAxis, settings.OriginVmm + zs[i]),
                    Guide = pathC ? guide[i] : null,
                    Direction = KadaiRibDirection.Transverse, CoordinateMm = zs[i],
                    NormalizedPosition = pathC ? Fraction(i, guide.Length) : zs[i] / settings.LengthZmm
                });

            if (braces != null)
            {
                var webs = pathL ? plan.LongRibs : plan.CrossRibs;
                var shortRibs = pathL ? plan.CrossRibs : plan.LongRibs;
                foreach (var owner in webs)
                {
                    bool last = owner == webs.Last();
                    void AddBrace(double offset, double height)
                    {
                        shortRibs.Add(new KadaiRibPosition {
                            Id = (pathL ? "C-" : "L-") + (shortRibs.Count + 1).ToString("D3", CultureInfo.InvariantCulture),
                            Direction = pathL ? KadaiRibDirection.Transverse : KadaiRibDirection.Longitudinal,
                            StationKey = owner.StationKey + "/Brace/" + offset.ToString("R", CultureInfo.InvariantCulture),
                            CoordinateMm = owner.CoordinateMm, NormalizedPosition = owner.NormalizedPosition,
                            BraceOwner = owner, BraceOffsetMm = offset, BraceHeightMm = height, ReverseBrace = last
                        });
                    }
                    AddBrace(braces.OffsetMm, last ? braces.LastHeightMm : braces.HeightMm);
                    if (braces.Second) AddBrace(braces.SecondOffsetMm, last ? braces.LastSecondHeightMm : braces.SecondHeightMm);
                }
                if (pathL) settings.CrossRibCount = shortRibs.Count;
                else settings.LongRibCount = shortRibs.Count;
            }

            // Guided rows need the finite bottom edges before we can locate any joint.
            if (guide != null) return plan;
            foreach (var l in plan.LongRibs)
                foreach (var c in plan.CrossRibs)
                {
                    string joint = l.Id + "_" + c.Id;
                    plan.CandidateSlots.Add(new KadaiSlotPlan
                    {
                        Id = "LONG_" + joint, OwnerRibId = l.Id, CrossingRibId = c.Id,
                        CenterAlongRibMm = c.CoordinateMm,
                        MatingThicknessMm = settings.CrossThicknessMm,
                        TotalClearanceMm = settings.LongSlotExtraMm,
                        WidthMm = settings.CrossThicknessMm + settings.LongSlotExtraMm
                    });
                    plan.CandidateSlots.Add(new KadaiSlotPlan
                    {
                        Id = "CROSS_" + joint, OwnerRibId = c.Id, CrossingRibId = l.Id,
                        CenterAlongRibMm = l.CoordinateMm,
                        MatingThicknessMm = settings.LongThicknessMm,
                        TotalClearanceMm = settings.CrossSlotExtraMm,
                        WidthMm = settings.LongThicknessMm + settings.CrossSlotExtraMm
                    });
                }

            if (settings.LongSlotExtraMm == 0) plan.Warnings.Add("Long notch has zero nominal width clearance.");
            if (settings.CrossSlotExtraMm == 0) plan.Warnings.Add("Cross notch has zero nominal width clearance.");
            if (settings.LongRibCount == 1 || settings.CrossRibCount == 1)
                plan.Warnings.Add("One-rib configuration is centered; review the mating arrangement.");
            if (settings.LongRibCount > 1
                && (settings.LengthXmm - uStart - uEnd) / (settings.LongRibCount - 1)
                   <= settings.LongThicknessMm)
                plan.Warnings.Add("Long rib pitch is not greater than thickness.");
            if (settings.CrossRibCount > 1
                && (settings.LengthZmm - vStart - vEnd) / (settings.CrossRibCount - 1)
                   <= settings.CrossThicknessMm)
                plan.Warnings.Add("Cross rib pitch is not greater than thickness.");
            plan.Warnings.Add("Widths are orthogonal nominal PREVIEW formulas, not verified cuts at oblique joints.");
            plan.Warnings.Add("Sample dimensions are observations, NOT a validated company material specification.");
            return plan;
        }

        internal static (double Start, double End) PointClearances(double extent, double origin, double first, double last, double thicknessMm)
        {
            const double toleranceMm = .001;
            double low = Math.Min(first, last) - origin;
            double high = Math.Max(first, last) - origin;
            if (double.IsNaN(low) || double.IsInfinity(low) || double.IsNaN(high) || double.IsInfinity(high))
                throw new InvalidOperationException("Không đọc được tọa độ hai điểm bố trí.");
            if (low < -toleranceMm || high > extent + toleranceMm)
                throw new InvalidOperationException("Hai điểm phải chiếu vào phạm vi mặt đế theo phương chia pitch.");
            low = Math.Max(0, low);
            high = Math.Min(extent, high);
            if (high - low <= toleranceMm)
                throw new InvalidOperationException("Hai điểm trùng vị trí theo phương chia pitch. Chọn hai vị trí khác nhau.");
            if (high - low - thicknessMm <= toleranceMm)
                throw new InvalidOperationException("Khoảng giữa hai điểm quá ngắn so với bề dày tấm.");
            // The picked stations locate the outer faces; the planner places the plate center planes.
            double halfThickness = thicknessMm / 2;
            return (low + halfThickness, extent - high + halfThickness);
        }

        internal static List<double> EvenPositions(double extent, double margin, int count)
        {
            return EvenPositions(extent, margin, margin, count);
        }

        internal static List<double> EvenPositions(double extent, double start, double end, int count)
        {
            var result = new List<double>();
            double span = extent - start - end;
            if (count == 1) { result.Add((extent + (start - end)) / 2); return result; }
            result.Add(start);
            for (int i = 1; i < count - 1; i++) result.Add(start + span * i / (count - 1));
            result.Add(extent - end);
            return result;
        }
        private static double Fraction(int index, int count) => count == 1 ? .5 : (double)index / (count - 1);
        private static string GuideKey(KadaiPathStation station) => "Path@" + string.Join("|",
            station.Point.Concat(station.Normal).Select(x => x.ToString("F7", CultureInfo.InvariantCulture)));

        private static string StationKey(string direction, int heightAxis, double worldCoordinateMm)
        {
            return direction + heightAxis.ToString(CultureInfo.InvariantCulture) + "@" +
                Math.Round(worldCoordinateMm * 1000, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        }

        // Compare center planes on the same captured face. Ordinal file labels
        // may change; this diff alone does not authorize updating saved Parts.
        internal static string DescribeStationChanges(KadaiPlan before, KadaiPlan after)
        {
            var oldKeys = before.LongRibs.Concat(before.CrossRibs).Select(rib => rib.StationKey).ToList();
            var newKeys = after.LongRibs.Concat(after.CrossRibs).Select(rib => rib.StationKey).ToList();
            if (oldKeys.Distinct().Count() != oldKeys.Count || newKeys.Distinct().Count() != newKeys.Count)
                return "Không thể đối chiếu vị trí: hai thanh cùng khóa tọa độ 0.001 mm.";
            return "So với Preview trước: giữ " + oldKeys.Intersect(newKeys).Count()
                + " mặt phẳng thanh, thêm " + newKeys.Except(oldKeys).Count()
                + ", bỏ " + oldKeys.Except(newKeys).Count() + ". Part đã lưu chưa được cập nhật.";
        }
        private static void Positive(double x, string label)
        {
            if (double.IsNaN(x) || double.IsInfinity(x) || x <= 0)
                throw new ArgumentOutOfRangeException(label, "Must be positive and finite.");
        }
        private static void Nonnegative(double x, string label)
        {
            if (double.IsNaN(x) || double.IsInfinity(x) || x < 0)
                throw new ArgumentOutOfRangeException(label, "Must be nonnegative and finite.");
        }
    }
}
