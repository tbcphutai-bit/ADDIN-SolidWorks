using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace ADDIN.Commands
{
    public sealed partial class CheckAssemblyHole
    {
        private CheckHoleReport productionGeometryReport;
        private bool productionPreparingGeometry;
        private int productionGeometryBuilds;

        // Called by an explicit report refresh, never by the viewport timer.
        // Native references are confined to this preparation step.
        private void EnsureProductionGeometry()
        {
            if (ReferenceEquals(productionGeometryReport, lastReport)) return;
            var watch = Stopwatch.StartNew();
            var occluders = new List<CheckHoleOccluder>();
            int triangles = 0, unavailable = 0;
            productionPreparingGeometry = true;
            try
            {
                if (lastReport.PartRelations != null)
                    foreach (var entry in lastReport.PartRelations.OverlayBounds)
                    {
                        if (reportInvalidated || reportDestroyed)
                            throw new InvalidOperationException("Assembly đã đổi khi chuẩn bị dấu 3D.");
                        if (!reportComponents.TryGetValue(entry.Key, out Component2 component) || component.IsHidden(true)) continue;
                        CheckHoleVisibilityMesh mesh = ReadProductionMesh(component, 2000000 - triangles);
                        if (mesh == null) unavailable++;
                        else triangles += mesh.TriangleCount;
                        occluders.Add(new CheckHoleOccluder(entry.Key, (double[])entry.Value.Clone(), mesh));
                    }
                if (reportInvalidated || reportDestroyed)
                    throw new InvalidOperationException("Assembly đã đổi khi chuẩn bị dấu 3D.");
                productionOccluders = occluders.ToArray();
                productionGeometryReport = lastReport;
                productionGeometryBuilds++;
                Debug.WriteLine("[CH_MARK] geometry mode=ManagedTriangles occurrences=" + occluders.Count
                    + " triangles=" + triangles + " unavailable=" + unavailable + " builds=" + productionGeometryBuilds
                    + " elapsedMs=" + watch.ElapsedMilliseconds);
            }
            finally { productionPreparingGeometry = false; }
        }

        private CheckHoleVisibilityMesh ReadProductionMesh(Component2 component, int remainingTriangles)
        {
            if (remainingTriangles <= 0) return null;
            Cg2TargetBodyContext context = null;
            try
            {
                context = Cg2LoadTargetBodyContext(component);
                if (context.Bodies == null || context.Bodies.Length == 0) return null;
                double[] placement = ToDoubleArray(component.Transform2?.ArrayData);
                if (placement.Length < 13 || placement.Take(13).Any(x => !MissingHolePoint.Finite(x))) return null;
                var triangles = new List<double>();
                foreach (Body2 body in context.Bodies)
                {
                    if (reportInvalidated || reportDestroyed) return null;
                    Face2[] faces = ToObjectArray(body.GetFaces()).OfType<Face2>().ToArray();
                    if (faces.Length == 0) return null;
                    foreach (Face2 face in faces)
                    {
                        if (reportInvalidated || reportDestroyed) return null;
                        double[] local = ToDoubleArray(face.GetTessTriangles(true));
                        if (local.Length == 0 || local.Length % 9 != 0
                            || local.Length / 9 > remainingTriangles - triangles.Count / 9
                            || !AppendProductionTriangles(triangles, local, placement)) return null;
                    }
                }
                return triangles.Count == 0 ? null : new CheckHoleVisibilityMesh(triangles.ToArray());
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CH_MARK] geometry occurrence=" + SafeComponentName(component) + " result=UNAVAILABLE " + ex.Message);
                return null;
            }
            finally
            {
                if (context != null)
                {
                    context.Bodies = null;
                    context.Component = null;
                    context.PartModel = null;
                    context.FromWorldToPart = null;
                }
            }
        }

        private static bool AppendProductionTriangles(List<double> triangles, double[] local, double[] transform)
        {
            for (int i = 0; i < local.Length; i += 3)
            {
                double x = local[i], y = local[i + 1], z = local[i + 2];
                double worldX = transform[12] * (x * transform[0] + y * transform[3] + z * transform[6]) + transform[9];
                double worldY = transform[12] * (x * transform[1] + y * transform[4] + z * transform[7]) + transform[10];
                double worldZ = transform[12] * (x * transform[2] + y * transform[5] + z * transform[8]) + transform[11];
                if (!MissingHolePoint.Finite(worldX) || !MissingHolePoint.Finite(worldY) || !MissingHolePoint.Finite(worldZ)) return false;
                triangles.Add(worldX);
                triangles.Add(worldY);
                triangles.Add(worldZ);
            }
            return true;
        }
    }
}
