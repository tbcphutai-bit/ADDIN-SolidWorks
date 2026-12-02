using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;

namespace ADDIN.Commands
{
    // Presentation data in assembly-world metres. Entry and Exit are BREP hit
    // points, while ReportPoint is the value in the table and CSV.
    internal sealed class CheckHoleDirectMark
    {
        internal int Number;
        internal CheckHoleUiVerdict Verdict;
        internal string Source, Target, Evidence, Label;
        internal string EntryLocation, ExitLocation;
        internal double[] ReportPoint, Entry, Exit, EntryNormal, ExitNormal;
        internal double[] ConnectionStart;
        internal string ConnectionStartLocation;
        internal int? SketchColor;
        internal double DiameterM;
        internal bool Selected;

        internal Color Color => Verdict == CheckHoleUiVerdict.Ng ? Color.FromArgb(255, 64, 73)
            : Verdict == CheckHoleUiVerdict.Review ? Color.FromArgb(255, 168, 35)
            : Verdict == CheckHoleUiVerdict.OneSidedOk ? Color.FromArgb(83, 227, 122)
            : Color.FromArgb(176, 191, 211);

        internal string Glyph => Verdict == CheckHoleUiVerdict.Ng ? "×"
            : Verdict == CheckHoleUiVerdict.Review ? "?"
            : Verdict == CheckHoleUiVerdict.OneSidedOk ? "✓" : "!";

        internal string Caption => Label + (DiameterM > 0 && EntryNormal != null
            ? " Ø" + (DiameterM * 1000).ToString("0.##", CultureInfo.InvariantCulture) : "");
    }

    internal sealed class CheckHolePerspective
    {
        internal readonly double[] EyeScreen, EyeWorld;
        internal readonly double PlaneDistance;

        internal CheckHolePerspective(double[] eye, double distance, double[] transform)
        {
            EyeScreen = eye;
            PlaneDistance = distance;
            EyeWorld = new double[3];
            for (int i = 0; i < EyeWorld.Length; i++)
            {
                int row = i * 3;
                EyeWorld[i] = ((eye[0] - transform[9]) * transform[row]
                    + (eye[1] - transform[10]) * transform[row + 1]
                    + (eye[2] - transform[11]) * transform[row + 2]) / transform[12];
            }
        }

        internal double[] DirectionAt(double[] point)
        {
            var ray = new[] { EyeWorld[0] - point[0], EyeWorld[1] - point[1], EyeWorld[2] - point[2] };
            double length = Math.Sqrt(ray[0] * ray[0] + ray[1] * ray[1] + ray[2] * ray[2]);
            if (length > 0)
                for (int i = 0; i < ray.Length; i++) ray[i] /= length;
            return ray;
        }
    }

    internal static class CheckHoleMarkPainter
    {
        private static readonly Color Outline = Color.FromArgb(248, 21, 26, 36);
        private static readonly Color LabelText = Color.FromArgb(255, 246, 249, 253);
        private static readonly PointF[] UnitCircle = Enumerable.Range(0, 49)
            .Select(i => new PointF((float)Math.Cos(i * Math.PI / 24), (float)Math.Sin(i * Math.PI / 24))).ToArray();

        internal static void FacingSurface(CheckHoleDirectMark mark, double[] camera, CheckHolePerspective perspective,
            out double[] point, out double[] normal, out double[] direction)
        {
            point = mark.Entry;
            normal = mark.EntryNormal;
            direction = perspective?.DirectionAt(point) ?? camera;
            if (normal == null || Dot(normal, direction) >= 0.04 || mark.ExitNormal == null) return;
            double[] exitDirection = perspective?.DirectionAt(mark.Exit) ?? camera;
            if (Dot(mark.ExitNormal, exitDirection) <= 0.04) return;
            point = mark.Exit;
            normal = mark.ExitNormal;
            direction = exitDirection;
        }

        internal static Bitmap Paint(CheckHoleDirectMark[] marks, double[] transform, double[] camera,
            Rectangle clip, Func<CheckHoleDirectMark, double[], double[], bool> visible, out int rendered, out int labels,
            CheckHolePerspective perspective = null)
        {
            rendered = labels = 0;
            var placed = new List<Projected>();
            var byLocation = new Dictionary<string, Projected>(StringComparer.OrdinalIgnoreCase);
            foreach (var mark in marks)
            {
                FacingSurface(mark, camera, perspective, out double[] point, out double[] normal, out double[] direction);
                string location = ReferenceEquals(point, mark.Exit) ? mark.ExitLocation : mark.EntryLocation;
                if (normal != null && Dot(normal, direction) <= 0.04 && !mark.Selected) continue;
                PointF center = Project(point, transform, clip.Location, perspective);
                if (!clip.Size.Contains(center)) continue;
                // Keep each row in the plan. The selected or higher-priority
                // row labels a shared physical anchor in the current view.
                if (location != null && byLocation.TryGetValue(location, out Projected shared))
                {
                    shared.More++;
                    continue;
                }
                if (!visible(mark, point, direction)) continue;
                PointF[] ring = mark.DiameterM > 0 && normal != null
                    ? ProjectRing(point, normal, mark.DiameterM / 2, transform, clip.Location, perspective) : null;
                var item = new Projected { Mark = mark, Center = center, Ring = ring };
                placed.Add(item);
                if (location != null) byLocation.Add(location, item);
            }
            if (placed.Count == 0) return null;

            var bitmap = new Bitmap(clip.Width, clip.Height, PixelFormat.Format32bppPArgb);
            try
            {
                using (var graphics = Graphics.FromImage(bitmap))
                using (var font = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var glyph = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var outline = new SolidBrush(Outline))
                using (var white = new SolidBrush(LabelText))
                using (var centerText = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    foreach (var item in placed.Where(p => !p.Mark.Selected)) PaintAnchor(graphics, item, glyph, outline, centerText);
                    foreach (var item in placed.Where(p => p.Mark.Selected)) PaintAnchor(graphics, item, glyph, outline, centerText);

                    var occupied = new List<RectangleF>();
                    var groups = new Dictionary<string, Projected>();
                    foreach (var item in placed)
                    {
                        string key = placed.Count <= 18 || item.Mark.Selected ? "#" + item.Mark.Number
                            : (int)(item.Center.X / 46) + ":" + (int)(item.Center.Y / 36) + ":" + item.Mark.Verdict;
                        if (placed.Count > 18 && !item.Mark.Selected && groups.TryGetValue(key, out Projected group))
                        {
                            group.More += item.More + 1;
                            continue;
                        }
                        groups[key] = item;
                    }
                    var bounds = new RectangleF(5, 5, clip.Width - 10, clip.Height - 10);
                    foreach (var item in groups.Values.OrderByDescending(p => p.Mark.Selected).ThenBy(p => p.Mark.Verdict))
                    {
                        string id = item.Mark.Number.ToString(CultureInfo.InvariantCulture);
                        if (item.More != 0) id += " +" + item.More.ToString(CultureInfo.InvariantCulture);
                        string label = labels < 36 ? id + "   " + item.Mark.Caption : id;
                        if (!PlaceLabel(graphics, font, item, label, bounds, occupied, placed, out RectangleF box))
                        {
                            label = id;
                            if (!PlaceLabel(graphics, font, item, label, bounds, occupied, placed, out box)) continue;
                        }
                        PaintLabel(graphics, font, item, box, label, outline, white);
                        occupied.Add(RectangleF.Inflate(box, 4, 4));
                        labels++;
                    }
                }
                rendered = placed.Count;
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private static void PaintAnchor(Graphics g, Projected p, Font glyph, Brush outline, StringFormat centerText)
        {
            var mark = p.Mark;
            using (var dark = new Pen(Outline, mark.Selected ? 6.3f : 4.3f) { LineJoin = LineJoin.Round })
            using (var accent = new Pen(mark.Color, mark.Selected ? 3.3f : 2.1f) { LineJoin = LineJoin.Round })
            using (var ink = new SolidBrush(mark.Color))
            {
                if (p.Ring != null && mark.Verdict != CheckHoleUiVerdict.Unverified)
                {
                    g.DrawLines(dark, p.Ring);
                    if (mark.Verdict == CheckHoleUiVerdict.Review) accent.DashStyle = DashStyle.Dash;
                    g.DrawLines(accent, p.Ring);
                }
                float x = p.Center.X, y = p.Center.Y;
                float radius = mark.Selected ? 12 : 9;
                if (mark.Verdict == CheckHoleUiVerdict.Unverified)
                {
                    var diamond = new[] { new PointF(x, y - radius), new PointF(x + radius, y), new PointF(x, y + radius), new PointF(x - radius, y) };
                    g.FillPolygon(outline, diamond);
                    g.DrawPolygon(accent, diamond);
                }
                else
                {
                    g.FillEllipse(outline, x - radius, y - radius, radius * 2, radius * 2);
                    accent.DashStyle = DashStyle.Solid;
                    if (mark.Selected) g.DrawEllipse(accent, x - radius, y - radius, radius * 2, radius * 2);
                }
                g.DrawString(mark.Glyph, glyph, ink, new RectangleF(x - radius, y - radius - 1, radius * 2, radius * 2), centerText);
            }
        }

        private static bool PlaceLabel(Graphics g, Font font, Projected p, string text, RectangleF clip,
            List<RectangleF> occupied, List<Projected> anchors, out RectangleF result)
        {
            float width = (float)Math.Ceiling(g.MeasureString(text, font).Width) + 12;
            const int height = 23;
            float ringOffset = p.Ring == null ? 22 : Math.Max(22, Math.Min(140, p.Ring.Max(v =>
                Math.Max(Math.Abs(v.X - p.Center.X), Math.Abs(v.Y - p.Center.Y))) + 6));
            for (int step = 0; step < 5; ++step)
            {
                float x = p.Center.X, y = p.Center.Y, gap = ringOffset + step * 13;
                foreach (RectangleF box in new[] { new RectangleF(x + gap, y - gap - height, width, height),
                    new RectangleF(x - gap - width, y - gap - height, width, height),
                    new RectangleF(x + gap, y + gap, width, height),
                    new RectangleF(x - gap - width, y + gap, width, height) })
                {
                    RectangleF halo = RectangleF.Inflate(box, 8, 8);
                    if (clip.Contains(box) && !occupied.Any(r => r.IntersectsWith(box))
                        && !anchors.Any(other => halo.Contains(other.Center)))
                    { result = box; return true; }
                }
            }
            result = RectangleF.Empty;
            return false;
        }

        private static void PaintLabel(Graphics g, Font font, Projected p, RectangleF box, string text, Brush outline, Brush white)
        {
            Color color = p.Mark.Color;
            var end = new PointF(box.Left > p.Center.X ? box.Left : box.Right, box.Top + box.Height / 2);
            var elbow = new PointF((end.X + p.Center.X) / 2, end.Y);
            float dx = elbow.X - p.Center.X, dy = elbow.Y - p.Center.Y;
            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            float step = Math.Min(1, (p.Mark.Selected ? 13 : 10) / Math.Max(1, length));
            var start = new PointF(p.Center.X + dx * step, p.Center.Y + dy * step);
            using (var dark = new Pen(Outline, 3.6f))
            using (var accent = new Pen(color, p.Mark.Selected ? 2.2f : 1.4f))
            using (var ink = new SolidBrush(color))
            {
                g.DrawLines(dark, new[] { start, elbow, end });
                g.DrawLines(accent, new[] { start, elbow, end });
                g.FillRectangle(outline, box);
                g.DrawRectangle(accent, box.X, box.Y, box.Width, box.Height);
                g.FillRectangle(ink, box.Left, box.Top, 3, box.Height);
                g.DrawString(text, font, white, box.Left + 6, box.Top + 4);
            }
        }

        private static PointF[] ProjectRing(double[] p, double[] n, double radius, double[] transform, Point offset,
            CheckHolePerspective perspective)
        {
            double[] u = Cross(n, Math.Abs(n[2]) < 0.9 ? new[] { 0.0, 0.0, 1.0 } : new[] { 0.0, 1.0, 0.0 });
            double length = Math.Sqrt(Dot(u, u));
            u = u.Select(x => x / length).ToArray();
            double[] v = Cross(n, u);
            var ring = UnitCircle.Select(sample => Project(new[] { p[0] + radius * (u[0] * sample.X + v[0] * sample.Y),
                p[1] + radius * (u[1] * sample.X + v[1] * sample.Y), p[2] + radius * (u[2] * sample.X + v[2] * sample.Y) },
                transform, offset, perspective)).ToArray();
            return perspective == null || ring.All(pt => !float.IsNaN(pt.X)) ? ring : null;
        }

        internal static PointF Project(double[] p, double[] m, Point origin, CheckHolePerspective perspective)
        {
            double x = ViewCoordinate(p, m, 0), y = ViewCoordinate(p, m, 1);
            if (perspective != null)
            {
                // Transform.ArrayData exposes the affine portion. The CAD eye
                // and iso-plane distance supply the remaining perspective divide.
                double[] eye = perspective.EyeScreen;
                double depth = ViewCoordinate(p, m, 2) - eye[2];
                if (depth <= 1e-6) return new PointF(float.NaN, float.NaN);
                double scale = perspective.PlaneDistance / depth;
                x = eye[0] + (x - eye[0]) * scale;
                y = eye[1] + (y - eye[1]) * scale;
                if (Math.Abs(x) > 1e6 || Math.Abs(y) > 1e6) return new PointF(float.NaN, float.NaN);
            }
            return new PointF((float)(x - origin.X), (float)(y - origin.Y));
        }

        private static double ViewCoordinate(double[] p, double[] m, int i) =>
            m[12] * (p[0] * m[i] + p[1] * m[3 + i] + p[2] * m[6 + i]) + m[9 + i];

        private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        private static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1],
            a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };

        private sealed class Projected
        {
            public CheckHoleDirectMark Mark;
            public PointF Center;
            public PointF[] Ring;
            public int More;
        }

        private static bool Contains(this Size size, PointF p) => p.X >= 0 && p.Y >= 0 && p.X < size.Width && p.Y < size.Height;
    }
}
