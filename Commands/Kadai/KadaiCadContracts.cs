// Kadai CAD contracts. All lengths crossing the CAD boundary are in meters.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands.Kadai
{
    internal static class KadaiPanelContact
    {
        // Distances are measured along the actual section, so a return wall can run backwards in X.
        private const double Tolerance = 1e-6;

        internal static List<(int Curve, double[][] Points)> Join(IReadOnlyList<double[][]> input, int along, int height, int sign)
        {
            var curves = input.Select((points, i) => (Points: points, Index: i))
                .Where(item => item.Points.Length > 1).ToArray();
            var selected = curves.Where(item => !curves.Any(other => other.Index != item.Index &&
                CoversOnBaseSide(other.Points, item.Points, along, height, sign))).ToArray();
            if (selected.Length == 0) selected = curves.Take(1).ToArray();
            var chains = selected.Select(item => new List<(int Curve, double[][] Points)> { (item.Index, item.Points) }).ToList();
            while (chains.Count > 1)
            {
                int first = -1, second = -1;
                bool flipFirst = false, flipSecond = false;
                double firstCut = 0, secondCut = 0, best = double.PositiveInfinity;
                for (int a = 0; a < chains.Count; a++)
                for (int b = a + 1; b < chains.Count; b++)
                for (int direction = 0; direction < 4; direction++)
                {
                    bool reverseA = (direction & 1) != 0, reverseB = (direction & 2) != 0;
                    var left = reverseA ? Reverse(chains[a][0].Points) : chains[a].Last().Points;
                    var right = reverseB ? Reverse(chains[b].Last().Points) : chains[b][0].Points;
                    var join = BestJoin(left, right, along, height);
                    if (join.Cost >= best) continue;
                    best = join.Cost;
                    first = a;
                    second = b;
                    firstCut = join.Left;
                    secondCut = join.Right;
                    flipFirst = reverseA;
                    flipSecond = reverseB;
                }
                var before = flipFirst ? Reverse(chains[first]) : chains[first];
                var after = flipSecond ? Reverse(chains[second]) : chains[second];
                var tail = before.Last();
                var head = after[0];
                before[before.Count - 1] = (tail.Curve, Slice(tail.Points, 0, firstCut));
                after[0] = (head.Curve, Slice(head.Points, secondCut, head.Points.Length - 1));
                before.AddRange(after);
                chains[first] = before;
                chains.RemoveAt(second);
            }
            if (chains.Count == 0) return new List<(int Curve, double[][] Points)>();
            var result = chains[0];
            return result[0].Points[0][along] <= result.Last().Points.Last()[along] ? result : Reverse(result);
        }

        private static List<(int Curve, double[][] Points)> Reverse(List<(int Curve, double[][] Points)> chain) =>
            chain.AsEnumerable().Reverse().Select(piece => (piece.Curve, Reverse(piece.Points))).ToList();

        private static double[][] Reverse(double[][] points) => points.Reverse().ToArray();

        private static double Distance(double[] a, double[] b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

        private static double[] At(double[][] points, double position)
        {
            int i = Math.Min(points.Length - 2, (int)position);
            return points[i].Zip(points[i + 1], (a, b) => a + (b - a) * (position - i)).ToArray();
        }

        private static double[][] Slice(double[][] points, double start, double end) => new[] { At(points, start) }
            .Concat(points.Where((_, i) => i > start + 1e-9 && i < end - 1e-9)).Concat(new[] { At(points, end) }).ToArray();

        // For a twisted contact the governing stock face may switch inside a rib.
        // Return intervals of the original curves, so the native sketch can trim the
        // actual intersections. Do not collapse vertical walls or re-entrant contours.
        internal static List<(int Curve, double[][] Points)> SwitchSkins(
            List<(int Curve, double[][] Points)> front, List<(int Curve, double[][] Points)> back,
            int x, int y, int sign)
        {
            bool Increasing(List<(int Curve, double[][] Points)> chain)
            {
                if (chain.Count == 0) return false;
                for (int i = 0; i < chain.Count; i++)
                {
                    var points = chain[i].Points;
                    if (i > 0 && Distance(chain[i-1].Points.Last(), points[0]) > Tolerance) return false;
                    for (int j = 1; j < points.Length; j++)
                        if (points[j][x] <= points[j-1][x] + 1e-12) return false;
                }
                return true;
            }
            if (!Increasing(front) || !Increasing(back)) return null;
            double Position(double[][] p, double at)
            {
                if (at <= p[0][x]) return 0;
                if (at >= p.Last()[x]) return p.Length - 1;
                int lo = 0, hi = p.Length - 1;
                while (hi - lo > 1)
                {
                    int mid = (lo + hi)/2;
                    if (p[mid][x] < at) lo = mid; else hi = mid;
                }
                return lo + (at - p[lo][x]) / (p[hi][x] - p[lo][x]);
            }
            double Height(List<(int Curve, double[][] Points)> chain, double at)
            {
                var p = chain.First(c => c.Points.Last()[x] >= at).Points;
                return At(p, Position(p, at))[y];
            }
            var result = new List<(int Curve, double[][] Points)>();
            double from = double.NegativeInfinity;
            void Retain(List<(int Curve, double[][] Points)> chain, double until)
            {
                foreach (var part in chain)
                {
                    var p = part.Points;
                    if (Math.Min(until, p.Last()[x]) - Math.Max(from, p[0][x]) <= 1e-7) continue;
                    result.Add((part.Curve, Slice(p, Position(p, from), Position(p, until))));
                }
                from = until;
            }
            double low = Math.Max(front[0].Points[0][x], back[0].Points[0][x]);
            double high = Math.Min(front.Last().Points.Last()[x], back.Last().Points.Last()[x]);
            double lastX = 0, lastDiff = 0;
            foreach (double position in front.Concat(back).SelectMany(c => c.Points).Select(p => p[x])
                .Where(value => value >= low && value <= high).Distinct().OrderBy(value => value))
            {
                double diff = sign * (Height(front, position) - Height(back, position));
                if (Math.Abs(diff) < 1e-10) continue;
                if (diff * lastDiff < 0)
                {
                    double cut = lastX - lastDiff * (position - lastX)/(diff - lastDiff);
                    Retain(lastDiff < 0 ? front : back, cut);
                }
                lastX = position;
                lastDiff = diff;
            }
            if (result.Count == 0) return null;
            Retain(lastDiff < 0 ? front : back, double.PositiveInfinity);
            return result;
        }

        private static (double Left, double Right, double Cost) BestJoin(double[][] before, double[][] after, int x, int y)
        {
            int end = before.Length - 1;
            var best = (Left: (double)end, Right: 0d, Cost: Distance(before[end], after[0]));
            double[] removedLeft = new double[before.Length], removedRight = new double[after.Length];
            for (int i = end - 1; i >= 0; i--) removedLeft[i] = removedLeft[i + 1] + Distance(before[i], before[i + 1]);
            for (int i = 1; i < after.Length; i++) removedRight[i] = removedRight[i - 1] + Distance(after[i - 1], after[i]);

            double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;
            void Consider(double left, double right, double gap)
            {
                if (left <= 1e-9 || right >= after.Length - 1 - 1e-9) return;
                var l = At(before, left);
                var r = At(after, right);
                double cost = gap + .3 * (removedLeft[(int)Math.Ceiling(left)] + Distance(l, before[(int)Math.Ceiling(left)]) +
                    removedRight[(int)right] + Distance(r, after[(int)right]));
                if (cost < best.Cost) best = (left, right, cost);
            }
            double Project(double[] point, double[] a, double[] b)
            {
                double dx = b[x] - a[x], dy = b[y] - a[y];
                double width = dx * dx + dy * dy;
                return width < Tolerance * Tolerance ? 0 : Math.Max(0, Math.Min(1,
                    ((point[x] - a[x]) * dx + (point[y] - a[y]) * dy) / width));
            }
            for (int i = 0; i < end; i++)
            {
                double projected = i + Project(after[0], before[i], before[i + 1]);
                Consider(projected, 0, Distance(At(before, projected), after[0]));
                for (int j = 0; j < after.Length - 1; j++)
                {
                    double px = before[i + 1][x] - before[i][x], py = before[i + 1][y] - before[i][y];
                    double qx = after[j + 1][x] - after[j][x], qy = after[j + 1][y] - after[j][y];
                    double dx = after[j][x] - before[i][x], dy = after[j][y] - before[i][y];
                    double determinant = Cross(px, py, qx, qy);
                    if (Math.Abs(determinant) < 1e-16) continue;
                    double t = Cross(dx, dy, qx, qy) / determinant, u = Cross(dx, dy, px, py) / determinant;
                    if (t >= 0 && t <= 1 && u >= 0 && u <= 1) Consider(i + t, j + u, 0);
                }
            }
            for (int j = 0; j < after.Length - 1; j++)
            {
                double projected = j + Project(before[end], after[j], after[j + 1]);
                Consider(end, projected, Distance(before[end], At(after, projected)));
            }
            return best;
        }

        private static bool CoversOnBaseSide(double[][] near, double[][] far, int along, int height, int sign)
        {
            double nearLow = near.Min(p => p[along]), nearHigh = near.Max(p => p[along]);
            double farLow = far.Min(p => p[along]), farHigh = far.Max(p => p[along]);
            double span = farHigh - farLow;
            if (span <= Tolerance || Math.Abs(nearLow - farLow) > span * .03 || Math.Abs(nearHigh - farHigh) > span * .03)
                return false;
            if (Math.Abs(near.Last()[along] - near[0][along]) < (nearHigh - nearLow) * .97 ||
                Math.Abs(far.Last()[along] - far[0][along]) < span * .97) return false;
            double Height(double[][] source, double x)
            {
                for (int i = 1; i < source.Length; i++)
                {
                    var a = source[i - 1];
                    var b = source[i];
                    if (x <= Math.Min(a[along], b[along]) || x >= Math.Max(a[along], b[along])) continue;
                    return sign * (a[height] + (x - a[along]) * (b[height] - a[height]) / (b[along] - a[along]));
                }
                return double.NaN;
            }
            double start = Math.Max(nearLow, farLow), end = Math.Min(nearHigh, farHigh);
            var gaps = Enumerable.Range(0, 4).Select(i => start + (end - start) * (.13 + i * .23))
                .Select(x => Height(far, x) - Height(near, x)).ToArray();
            return gaps.All(gap => gap > Tolerance) && gaps.Max() - gaps.Min() < gaps.Average() * .25;
        }
    }

    internal sealed class KadaiPanelSource
    {
        public string DocumentPath;
        public string Configuration;
        public object SelectedFaceTransient; // do not persist COM RCW across sessions
        public string PersistentReferenceEncoded;
        internal string FaceName;
        public ModelDoc2 DocumentTransient;
        public ModelDoc2 PanelPart;
        public string PanelConfiguration;
        public Component2 PanelComponent;
        public double[] ComponentPlacement;
        internal KadaiPanelSource[] AdditionalFaces = Array.Empty<KadaiPanelSource>();
        internal KadaiPanelSource LayoutFrame;
        internal double[] LayoutPlacement => LayoutFrame?.ComponentPlacement ?? ComponentPlacement;
        internal Component2 LayoutComponent => LayoutFrame?.PanelComponent ?? PanelComponent;
        internal IEnumerable<KadaiPanelSource> Faces => new[] { this }.Concat(AdditionalFaces);
        public int DocumentStamp, PanelStamp;
    }

    // Detached trimmed curves survive selection changes in the PropertyManager.
    // Each part of a guide uses its own native parameter interval.
    internal sealed class KadaiGuidePath
    {
        private sealed class Span
        {
            internal Curve Curve;
            internal double Min, Max, Length;
            internal bool Reverse;
            internal double[] Placement, Frame;

            internal (double[] Point, double[] Tangent) Evaluate(double distance)
            {
                double target = Reverse ? Length - distance : distance;
                double low = Min, high = Max;
                double u = Min + (Max - Min) * Math.Max(0, Math.Min(1, target / Length));
                // Curve parameters, especially those of splines, are not distances.
                for (int i = 0; i < 48 && target > 0 && target < Length; i++)
                {
                    double s = Curve.GetLength3(Min, u);
                    if (!(s >= 0) || double.IsInfinity(s) || i == 47)
                        throw new InvalidOperationException("Không xác định được chiều dài cung tại vị trí tấm.");
                    if (Math.Abs(s - target) < 1e-9) break;
                    if (s < target) low = u; else high = u;
                    u = (low + high) / 2;
                }
                var values = Curve.Evaluate2(u, 1) as double[];
                if (values == null || values.Length < 6 || values.Take(6).Any(x => double.IsInfinity(x) || double.IsNaN(x)))
                    throw new InvalidOperationException("Không đọc được tiếp tuyến đường dẫn.");
                var p = KadaiPreviewBackend.IntoPanelFrame(values.Take(3).ToArray(), Placement, Frame, true);
                var t = KadaiPreviewBackend.IntoPanelFrame(values.Skip(3).Take(3).Select(x => Reverse ? -x : x).ToArray(), Placement, Frame, false);
                return (p, t);
            }
        }

        private readonly List<Span> spans = new List<Span>();
        internal double LengthMm => spans.Sum(s => s.Length) * 1000;
        private double[][] displayPoints;
        internal double[][] DisplayPoints
        {
            get
            {
                if (displayPoints != null) return displayPoints;
                var result = new List<double[]>();
                foreach (var span in spans)
                {
                    // These points are only used by the 2D map. Divide uses arc length.
                    int steps = span.Curve.IsLine() ? 1 : 96;
                    for (int i = result.Count == 0 ? 0 : 1; i <= steps; i++)
                    {
                        double fraction = (span.Reverse ? steps - i : i) / (double)steps;
                        var p = (double[])span.Curve.Evaluate2(span.Min + (span.Max - span.Min)*fraction, 0);
                        result.Add(KadaiPreviewBackend.IntoPanelFrame(p.Take(3).ToArray(), span.Placement, span.Frame, true));
                    }
                }
                return displayPoints = result.ToArray();
            }
        }
        private static bool Same(double[] a, double[] b) => a.Zip(b, (x,y) => (x-y)*(x-y)).Sum() <= 1e-12;

        internal void Append(Curve curve, double min, double max, double[] placement, double[] frame)
        {
            var span = new Span { Curve = curve?.Copy() as Curve, Min = min, Max = max, Placement = placement, Frame = frame };
            if (span.Curve == null || !(max > min) ||
                !((span.Length = span.Curve.GetLength3(min, max)) > 1e-6) || double.IsInfinity(span.Length))
                throw new InvalidOperationException("Không đọc được chiều dài đường dẫn.");
            var a = span.Evaluate(0).Point;
            var b = span.Evaluate(span.Length).Point;
            if (Same(a, b)) throw new InvalidOperationException("Chọn đường dẫn hở có hai đầu riêng biệt.");
            if (spans.Count > 0)
            {
                var previous = spans.Last();
                var end = previous.Evaluate(previous.Length).Point;
                if (spans.Count == 1 && !Same(end, a) && !Same(end, b))
                {
                    previous.Reverse = true;
                    end = previous.Evaluate(previous.Length).Point;
                }
                if (!Same(end, a) && !Same(end, b))
                    throw new InvalidOperationException("Chọn các cạnh liên tiếp theo thứ tự từ đầu đến cuối.");
                span.Reverse = Same(end, b);
                var next = span.Reverse ? a : b;
                if (spans.Any(s => Same(s.Evaluate(0).Point, next)))
                    throw new InvalidOperationException("Đường dẫn bị lặp hoặc khép kín. Chọn một chuỗi hở.");
            }
            spans.Add(span);
            displayPoints = null;
        }

        internal KadaiPathStation[] Divide(int count, double firstMm, double lastMm, double thicknessMm,
            int height, KadaiRibDirection direction)
        {
            // Keep the stock inside the two open ends, including a steep rise along the guide.
            double Inset(Span span, double s, double margin)
            {
                var t = span.Evaluate(s).Tangent;
                double flat = Math.Sqrt(t.Where((_, i) => i != height).Sum(x => x*x));
                if (flat < 1e-10 && margin > 0) return margin;
                if (flat < 1e-10) throw new InvalidOperationException("Đầu đường dẫn thẳng đứng. Tăng khoảng chừa.");
                return Math.Max(margin, thicknessMm * .5 * Math.Sqrt(t.Sum(x => x*x)) / flat);
            }
            if (count < 1 || count > 100 || spans.Count == 0)
                throw new InvalidOperationException("Chọn đường dẫn và số tấm từ 1 đến 100.");
            double start = Inset(spans[0], 0, firstMm);
            double end = Inset(spans.Last(), spans.Last().Length, lastMm);
            double total = LengthMm;
            if (start + end >= total || count > 1 && (total - start - end) / (count - 1) <= thicknessMm)
                throw new InvalidOperationException("Đường dẫn quá ngắn. Giảm khoảng chừa hoặc số tấm.");
            var stations = new List<KadaiPathStation>();
            int index = 0;
            double before = 0;
            foreach (double mm in KadaiPlanner.EvenPositions(total, start, end, count))
            {
                double distance = mm * .001;
                while (index + 1 < spans.Count && distance > before + spans[index].Length + 1e-10)
                    before += spans[index++].Length;
                var span = spans[index];
                var sample = span.Evaluate(distance - before);
                var station = new KadaiPathStation(mm, sample.Point, sample.Tangent, height, direction);
                if (index + 1 < spans.Count && Math.Abs(distance - before - span.Length) < 1e-9)
                {
                    var next = new KadaiPathStation(mm, sample.Point, spans[index+1].Evaluate(0).Tangent, height, direction);
                    if (station.Normal.Zip(next.Normal, (a,b) => a*b).Sum() < 1 - 1e-6)
                        throw new InvalidOperationException($"Tấm tại {mm:0.###} mm nằm ngay góc gãy. Đổi vị trí chia.");
                }
                stations.Add(station);
            }
            return stations.ToArray();
        }
    }

    internal sealed class KadaiStationPoint
    {
        internal readonly double[] DocumentPointMeters;
        internal readonly byte[] SelectionReference;

        internal KadaiStationPoint(double[] documentPointMeters, byte[] selectionReference)
        {
            DocumentPointMeters = documentPointMeters;
            SelectionReference = selectionReference;
        }
    }

    internal sealed class KadaiStationPoints
    {
        internal readonly KadaiStationPoint First, Last;

        internal KadaiStationPoints(KadaiStationPoint first, KadaiStationPoint last)
        {
            First = first;
            Last = last;
        }
    }

    internal sealed class KadaiBaseDatum
    {
        public KadaiPanelSource Source;
        public int HeightAxis, HeightSign;
        public double PlaneCoordinateMm;
        public double[] BoundsInPanelMeters;
        public double MinPanelHeightMm;
        public string MaterialName, MaterialDatabase;
    }

    internal enum KadaiUraSide { Unset = 0, First = -1, Second = 1 }

    internal static class KadaiUraAppearance
    {
        // Face appearance from the native 4315 KDA1 t7 and d1 parts.
        private const int Red = 255;
        private const int Green = 192;
        private const int Blue = 192;
        internal const int ColorRef = Red | (Green << 8) | (Blue << 16);

        internal static double[] MaterialValues()
        {
            return new[] { Red / 255d, Green / 255d, Blue / 255d, 1d, 1d, .5, .3125, 0, 0 };
        }
    }

    internal sealed class KadaiApplyOptions
    {
        internal const string CompanyBendTable = @"C:\sw共有ライブラリ\テーブル\菊川ベンドテーブル_170905\BD_Kiku_ST_2020.xlsx";
        internal readonly string PartTemplate, DrawingTemplate, MaterialName, MaterialDatabase;
        internal readonly string TubeTemplate, TubeMaterialName, TubeMaterialDatabase;
        internal readonly string BendTablePath;
        private readonly Dictionary<string, string> partNames;
        private readonly Dictionary<string, KadaiUraSide> uraSides;

        internal KadaiApplyOptions(string partTemplate, string drawingTemplate, string materialName,
            string materialDatabase, Dictionary<string, string> partNames, Dictionary<string, KadaiUraSide> uraSides)
            : this(partTemplate, drawingTemplate, materialName, materialDatabase, partNames, uraSides, null, null, null)
        {
        }

        internal KadaiApplyOptions(string partTemplate, string drawingTemplate, string materialName,
            string materialDatabase, Dictionary<string, string> partNames, Dictionary<string, KadaiUraSide> uraSides,
            string tubeTemplate, string tubeMaterialName, string tubeMaterialDatabase)
            : this(partTemplate, drawingTemplate, materialName, materialDatabase, partNames, uraSides,
                tubeTemplate, tubeMaterialName, tubeMaterialDatabase, CompanyBendTable)
        {
        }

        internal KadaiApplyOptions(string partTemplate, string drawingTemplate, string materialName,
            string materialDatabase, Dictionary<string, string> partNames, Dictionary<string, KadaiUraSide> uraSides,
            string tubeTemplate, string tubeMaterialName, string tubeMaterialDatabase, string bendTablePath)
        {
            PartTemplate = partTemplate;
            DrawingTemplate = drawingTemplate;
            MaterialName = materialName;
            MaterialDatabase = materialDatabase;
            TubeTemplate = tubeTemplate;
            TubeMaterialName = tubeMaterialName;
            TubeMaterialDatabase = tubeMaterialDatabase;
            BendTablePath = bendTablePath;
            this.partNames = new Dictionary<string, string>(partNames, StringComparer.Ordinal);
            this.uraSides = new Dictionary<string, KadaiUraSide>(uraSides, StringComparer.Ordinal);
        }

        internal string PartName(string ribId) { return partNames[ribId]; }
        internal KadaiUraSide UraSide(string ribId) { return uraSides[ribId]; }

        internal void Validate(IEnumerable<KadaiProfile3D> ribs)
        {
            RequireTemplate(PartTemplate, ".prtdot");
            RequireTemplate(DrawingTemplate, ".drwdot");
            if (!File.Exists(BendTablePath))
                throw new InvalidOperationException("Chọn Bend Table Excel có thể truy cập.");
            if (string.IsNullOrWhiteSpace(MaterialName) || !File.Exists(MaterialDatabase))
                throw new InvalidOperationException("Chọn vật liệu từ thư viện SolidWorks có thể truy cập.");
            var ids = ribs.Select(rib => rib.RibId).ToArray();
            if (ids.Length != partNames.Count || ids.Any(id => !partNames.ContainsKey(id)))
                throw new InvalidOperationException("Danh sách tên Part không khớp với Preview.");
            ValidateNames(ids.Select(PartName));
            if (ids.Length != uraSides.Count || ids.Any(id => !uraSides.TryGetValue(id, out var side) ||
                (side != KadaiUraSide.First && side != KadaiUraSide.Second)))
                throw new InvalidOperationException("Chọn mặt ウラ cho tất cả các thanh trong Preview.");
        }

        internal static void RequireTemplate(string path, string extension)
        {
            if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không tìm thấy template " + extension + " đã chọn.");
        }

        internal static void ValidateNames(IEnumerable<string> names)
        {
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
            {
                if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal) ||
                    Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])\s*(\.|$)", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(name, @"\.(sldprt|slddrw|sldasm|dxf)$", RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("Tên Part không hợp lệ: " + name);
                if (!unique.Add(name))
                    throw new InvalidOperationException("Tên Part bị trùng: " + name);
            }
        }

        internal static string[] NumberedNames(string seed, int count)
        {
            seed = seed.Trim();
            Match number = Regex.Match(seed, @"[0-9]+$");
            long first;
            if (!number.Success || !long.TryParse(number.Value, NumberStyles.None, CultureInfo.InvariantCulture, out first)
                || first > long.MaxValue - (count - 1))
                throw new InvalidOperationException("Nhập tên bắt đầu có số ở cuối, ví dụ KDA-t01.");
            string prefix = seed.Substring(0, number.Index);
            return Enumerable.Range(0, count).Select(i =>
                prefix + (first + i).ToString(CultureInfo.InvariantCulture).PadLeft(number.Length, '0')).ToArray();
        }
    }

    internal sealed class KadaiProfile3D
    {
        public string RibId;
        public KadaiRibDirection Direction;
        // Model coordinates of the source Part. Assembly placement is applied by the renderer.
        public readonly List<double[]> PointsWorldMeters = new List<double[]>();
        public bool Closed;
        public string ValidationMessage;
        public double ThicknessMeters;
        public double[] ExtrusionDirection;
        public double[] AlongDirection;
        public double[] HeightDirection;
        internal double FootWidth;
        internal bool ReverseFoot;
        internal bool HasPanelContact;
        internal int[] PanelFaceIndices;
        internal bool ConnectedPanelSection;
        internal bool FollowsGuide;
        internal bool UseBothSkins;
        internal KadaiPanelVNotch[] PanelVNotches = Array.Empty<KadaiPanelVNotch>();
        internal KadaiOrientationHole OrientationHole;
    }

    internal readonly struct KadaiPanelVNotch
    {
        internal const double Width = .003, Depth = .005;
        internal readonly bool AtStart;
        internal readonly double X, Y;

        internal KadaiPanelVNotch(bool atStart, double x, double y)
        {
            AtStart = atStart;
            X = x;
            Y = y;
        }

        internal bool Fits(double length) =>
            (AtStart ? X : length - X) > Width + .00001 && Y > Depth + .0001;

        internal double[][] Outline() => new[]
        {
            new[] { X, Y },
            new[] { X, Y - Depth },
            new[] { X + (AtStart ? -Width : Width), Y }
        };
    }

    internal sealed class KadaiOrientationHole
    {
        internal readonly double X, Y, Diameter, EndX;

        internal KadaiOrientationHole(double x, double y, double diameter, double endX)
        {
            X = x;
            Y = y;
            Diameter = diameter;
            EndX = endX;
        }
    }

    internal sealed class KadaiPartResult
    {
        public string RibId;
        public string PartFile;
        public string DrawingFile;
        public string DxfFile;
        public string Status; // OK, WARN, FAIL
        public string Details;
    }

    internal interface IKadaiCadBackend
    {
        KadaiPanelSource CaptureSource(ISldWorks app, ModelDoc2 document);
        List<KadaiProfile3D> CalculateProfiles(KadaiPlan plan, KadaiPanelSource panel);
        void ShowTemporaryPreview(ModelDoc2 document, KadaiPlan plan, List<KadaiProfile3D> ribs);
        void ClearTemporaryPreview(ModelDoc2 document);
        List<KadaiPartResult> ApplyToNewWorkingCopy(ModelDoc2 document, KadaiPlan plan, List<KadaiProfile3D> ribs);
        void GenerateManufacturingFiles(List<KadaiPartResult> parts);
    }

    internal sealed class KadaiUnimplementedBackend : IKadaiCadBackend
    {
        private static NotSupportedException NotReady()
        {
            return new NotSupportedException("Kadai 3D engine has not been validated on native SolidWorks 2024 parts.");
        }
        public KadaiPanelSource CaptureSource(ISldWorks a, ModelDoc2 d) { throw NotReady(); }
        public List<KadaiProfile3D> CalculateProfiles(KadaiPlan p, KadaiPanelSource s) { throw NotReady(); }
        public void ShowTemporaryPreview(ModelDoc2 d, KadaiPlan p, List<KadaiProfile3D> r) { throw NotReady(); }
        public void ClearTemporaryPreview(ModelDoc2 d) { }
        public List<KadaiPartResult> ApplyToNewWorkingCopy(ModelDoc2 d, KadaiPlan p, List<KadaiProfile3D> r) { throw NotReady(); }
        public void GenerateManufacturingFiles(List<KadaiPartResult> p) { throw NotReady(); }
    }
}
