using System;
using System.Collections.Generic;

namespace ADDIN.Commands
{
    // Display-only geometry in assembly-world metres. This object owns managed
    // arrays, so camera updates never need a live SOLIDWORKS body or face.
    internal sealed class CheckHoleVisibilityMesh
    {
        private readonly double[] vertices;
        private readonly int[] triangleOrder;
        private readonly Node[] nodes;
        internal int TriangleCount => triangleOrder.Length;

        internal CheckHoleVisibilityMesh(double[] triangles)
        {
            if (triangles == null || triangles.Length == 0 || triangles.Length % 9 != 0)
                throw new ArgumentException("A visibility mesh needs complete triangles.", nameof(triangles));
            vertices = triangles;
            triangleOrder = new int[triangles.Length / 9];
            for (int i = 0; i < triangleOrder.Length; i++) triangleOrder[i] = i;
            var tree = new List<Node>();
            BuildNode(tree, 0, triangleOrder.Length);
            nodes = tree.ToArray();
        }

        internal bool Blocks(double[] origin, double[] direction, double limit)
        {
            return BlocksNode(0, origin, direction, limit);
        }

        internal static bool RayCrossesBox(double[] origin, double[] direction, double[] bounds, double limit)
        {
            double near = 0, far = limit;
            return ClipAxis(origin[0], direction[0], bounds[0], bounds[3], ref near, ref far)
                && ClipAxis(origin[1], direction[1], bounds[1], bounds[4], ref near, ref far)
                && ClipAxis(origin[2], direction[2], bounds[2], bounds[5], ref near, ref far);
        }

        private int BuildNode(List<Node> tree, int first, int count)
        {
            var node = new Node { First = first, Count = count,
                MinX = double.PositiveInfinity, MinY = double.PositiveInfinity, MinZ = double.PositiveInfinity,
                MaxX = double.NegativeInfinity, MaxY = double.NegativeInfinity, MaxZ = double.NegativeInfinity };
            for (int i = first; i < first + count; i++)
            {
                int offset = triangleOrder[i] * 9;
                for (int vertex = offset; vertex < offset + 9; vertex += 3)
                {
                    node.MinX = Math.Min(node.MinX, vertices[vertex]);
                    node.MinY = Math.Min(node.MinY, vertices[vertex + 1]);
                    node.MinZ = Math.Min(node.MinZ, vertices[vertex + 2]);
                    node.MaxX = Math.Max(node.MaxX, vertices[vertex]);
                    node.MaxY = Math.Max(node.MaxY, vertices[vertex + 1]);
                    node.MaxZ = Math.Max(node.MaxZ, vertices[vertex + 2]);
                }
            }
            int index = tree.Count;
            tree.Add(node);
            if (count <= 24) return index;
            int axis = 0;
            double extent = node.MaxX - node.MinX;
            if (node.MaxY - node.MinY > extent) { axis = 1; extent = node.MaxY - node.MinY; }
            if (node.MaxZ - node.MinZ > extent) axis = 2;
            Array.Sort(triangleOrder, first, count, new TriangleComparer(vertices, axis));
            int leftCount = count / 2;
            node.Left = BuildNode(tree, first, leftCount);
            node.Right = BuildNode(tree, first + leftCount, count - leftCount);
            node.Count = 0;
            tree[index] = node;
            return index;
        }

        private bool BlocksNode(int index, double[] origin, double[] direction, double limit)
        {
            Node node = nodes[index];
            double near = 0, far = limit;
            if (!ClipAxis(origin[0], direction[0], node.MinX, node.MaxX, ref near, ref far)
                || !ClipAxis(origin[1], direction[1], node.MinY, node.MaxY, ref near, ref far)
                || !ClipAxis(origin[2], direction[2], node.MinZ, node.MaxZ, ref near, ref far)) return false;
            if (node.Count == 0)
                return BlocksNode(node.Left, origin, direction, limit) || BlocksNode(node.Right, origin, direction, limit);
            for (int i = node.First; i < node.First + node.Count; i++)
                if (HitsTriangle(triangleOrder[i] * 9, origin, direction, limit)) return true;
            return false;
        }

        private static bool ClipAxis(double origin, double direction, double min, double max, ref double near, ref double far)
        {
            const double tolerance = 0.0000001;
            if (Math.Abs(direction) < 1e-12) return origin >= min - tolerance && origin <= max + tolerance;
            double a = (min - tolerance - origin) / direction;
            double b = (max + tolerance - origin) / direction;
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            return near <= far;
        }

        private bool HitsTriangle(int i, double[] origin, double[] direction, double limit)
        {
            double ax = vertices[i], ay = vertices[i + 1], az = vertices[i + 2];
            double ux = vertices[i + 3] - ax, uy = vertices[i + 4] - ay, uz = vertices[i + 5] - az;
            double vx = vertices[i + 6] - ax, vy = vertices[i + 7] - ay, vz = vertices[i + 8] - az;
            double px = direction[1] * vz - direction[2] * vy;
            double py = direction[2] * vx - direction[0] * vz;
            double pz = direction[0] * vy - direction[1] * vx;
            double determinant = ux * px + uy * py + uz * pz;
            if (Math.Abs(determinant) < 1e-18) return false;
            double tx = origin[0] - ax, ty = origin[1] - ay, tz = origin[2] - az;
            double u = (tx * px + ty * py + tz * pz) / determinant;
            if (u < -1e-9 || u > 1 + 1e-9) return false;
            double qx = ty * uz - tz * uy, qy = tz * ux - tx * uz, qz = tx * uy - ty * ux;
            double v = (direction[0] * qx + direction[1] * qy + direction[2] * qz) / determinant;
            if (v < -1e-9 || u + v > 1 + 1e-9) return false;
            double distance = (vx * qx + vy * qy + vz * qz) / determinant;
            return distance > 0.00002 && distance < limit;
        }

        private struct Node
        {
            internal double MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
            internal int First, Count, Left, Right;
        }

        private sealed class TriangleComparer : IComparer<int>
        {
            private readonly double[] vertices;
            private readonly int axis;
            internal TriangleComparer(double[] vertices, int axis) { this.vertices = vertices; this.axis = axis; }
            public int Compare(int left, int right)
            {
                int a = left * 9 + axis, b = right * 9 + axis;
                double first = vertices[a] + vertices[a + 3] + vertices[a + 6];
                double second = vertices[b] + vertices[b + 3] + vertices[b + 6];
                return first.CompareTo(second);
            }
        }
    }

    internal sealed class CheckHoleOccluder
    {
        internal readonly string Occurrence;
        internal readonly double[] Bounds;
        internal readonly CheckHoleVisibilityMesh Mesh;
        internal CheckHoleOccluder(string occurrence, double[] bounds, CheckHoleVisibilityMesh mesh)
        {
            Occurrence = occurrence;
            Bounds = bounds;
            Mesh = mesh;
        }
    }
}
